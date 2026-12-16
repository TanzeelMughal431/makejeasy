using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class AgentConfig
{
    public string DeviceId;
    public string DeviceToken;
    public string ApiUrl;
}

internal static class MakeJEasyIPAgent
{
    private const string TaskName = "MakeJEasyIPAgent";
    private const string ConfigName = "MakeJEasyIPAgent.config.json";
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MakeJEasyIPAgent");
    private static readonly string InstalledExecutable = Path.Combine(InstallDirectory, "MakeJEasyIPAgent.exe");
    private static readonly string InstalledConfig = Path.Combine(InstallDirectory, ConfigName);
    private static readonly string LogPath = Path.Combine(InstallDirectory, "agent.log");
    private static readonly object LogLock = new object();
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static string LastRefreshPollError;

    [STAThread]
    private static void Main(string[] args)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        var command = args.Length == 0 ? "" : args[0];

        if (String.Equals(command, "Uninstall", StringComparison.OrdinalIgnoreCase))
        {
            Uninstall();
            return;
        }

        if (String.Equals(command, "--run", StringComparison.OrdinalIgnoreCase))
        {
            RunLoop();
            return;
        }

        if (String.Equals(command, "--once", StringComparison.OrdinalIgnoreCase))
        {
            RunOnce();
            return;
        }

        var executablePath = Path.GetFullPath(Process.GetCurrentProcess().MainModule.FileName);
        if (String.Equals(executablePath, Path.GetFullPath(InstalledExecutable), StringComparison.OrdinalIgnoreCase))
        {
            RunOnce();
            return;
        }

        Install();
    }

    private static void Install()
    {
        try
        {
            var sourceExecutable = Process.GetCurrentProcess().MainModule.FileName;
            var sourceConfig = Path.Combine(Path.GetDirectoryName(sourceExecutable), ConfigName);
            if (!File.Exists(sourceConfig))
            {
                throw new InvalidOperationException(
                    "The matching setup configuration is missing. Use the dashboard Setup button and keep both downloads together.");
            }

            var config = ReadConfig(sourceConfig);
            var confirmation = String.Format(
                CultureInfo.InvariantCulture,
                "Install the MakeJEasy IP Agent for Windows user '{0}'?\n\n" +
                "It will send this PC name, Windows user name, and public IPv4 to your configured fleet backend immediately, at each sign-in, and every 30 minutes while you are signed in. It checks for dashboard refresh requests every 60 seconds.\n\n" +
                "The scheduled task is visible as '{1}'. Run MakeJEasyIPAgent.exe Uninstall to remove it.",
                Environment.UserName,
                TaskName);
            if (MessageBox.Show(confirmation, "MakeJEasy IP Agent setup",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            Directory.CreateDirectory(InstallDirectory);
            var sourceFullPath = Path.GetFullPath(sourceExecutable);
            var destinationFullPath = Path.GetFullPath(InstalledExecutable);
            if (!String.Equals(sourceFullPath, destinationFullPath, StringComparison.OrdinalIgnoreCase))
            {
                StopInstalledAgentInstances();
                File.Copy(sourceFullPath, destinationFullPath, true);
            }

            WriteProtectedConfig(config);
            var createResult = RunSchtasks(CreateTaskArguments(), true);
            WriteLog("Setup complete. Visible per-user sign-in task registered.");

            var startInfo = new ProcessStartInfo
            {
                FileName = InstalledExecutable,
                Arguments = "--run",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(startInfo);

            MessageBox.Show(
                "Setup completed. The agent is running for this Windows sign-in and will start again at the next sign-in.\n\n" +
                "Log: " + LogPath + "\nTask Scheduler: " + TaskName,
                "MakeJEasy IP Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            ShowFailure("Setup failed", ex);
        }
    }

    private static void StopInstalledAgentInstances()
    {
        var currentProcessId = Process.GetCurrentProcess().Id;
        var installedPath = Path.GetFullPath(InstalledExecutable);
        foreach (var process in Process.GetProcessesByName("MakeJEasyIPAgent"))
        {
            using (process)
            {
                if (process.Id == currentProcessId) continue;

                string processPath;
                try
                {
                    processPath = process.MainModule.FileName;
                }
                catch (Exception ex)
                {
                    if (process.HasExited) continue;
                    throw new InvalidOperationException(
                        "Could not verify a running MakeJEasyIPAgent process before updating the executable.",
                        ex);
                }

                if (!String.Equals(Path.GetFullPath(processPath), installedPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                process.Kill();
                if (!process.WaitForExit(5000))
                {
                    throw new InvalidOperationException("The previous MakeJEasyIPAgent process did not stop in time.");
                }
                WriteLog("Stopped the previous agent process before updating the executable.");
            }
        }

        Thread.Sleep(250);
    }

    private static string CreateTaskArguments()
    {
        return "/Create /SC ONLOGON /TN \"" + TaskName + "\" /TR \"\\\"" +
               InstalledExecutable + "\\\" --run\" /F /IT /RL LIMITED";
    }

    private static void RunLoop()
    {
        try
        {
            Directory.CreateDirectory(InstallDirectory);
            var config = ReadConfig(InstalledConfig);
            bool ownsMutex;
            using (var mutex = new Mutex(false, @"Local\MakeJEasyIPAgent-" + config.DeviceId))
            {
                try
                {
                    ownsMutex = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                }

                if (!ownsMutex)
                {
                    WriteLog("Another agent instance is already running for this user; this instance is exiting.");
                    return;
                }

                WriteLog("Background loop started for " + Environment.MachineName + ".");
                RunHeartbeat(config);
                var nextHeartbeatUtc = DateTime.UtcNow.AddMinutes(30);
                while (true)
                {
                    Thread.Sleep(TimeSpan.FromMinutes(1));
                    if (CheckRefreshRequested(config) || DateTime.UtcNow >= nextHeartbeatUtc)
                    {
                        RunHeartbeat(config);
                        nextHeartbeatUtc = DateTime.UtcNow.AddMinutes(30);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            try
            {
                WriteLog("FATAL agent error: " + ex);
            }
            catch
            {
                EventLog.WriteEntry("Application", "MakeJEasyIPAgent failed: " + ex, EventLogEntryType.Error);
            }
        }
    }

    private static bool CheckRefreshRequested(AgentConfig config)
    {
        var request = new Dictionary<string, object>
        {
            { "action", "check-refresh" },
            { "deviceId", config.DeviceId }
        };

        try
        {
            var response = PostJson(config.ApiUrl, config.DeviceToken, Json.Serialize(request), 15000);
            var result = Json.Deserialize<Dictionary<string, object>>(response);
            if (result == null || !result.ContainsKey("refresh"))
            {
                throw new InvalidDataException("Fleet backend returned an invalid refresh response.");
            }

            var refresh = Convert.ToBoolean(result["refresh"], CultureInfo.InvariantCulture);
            if (LastRefreshPollError != null)
            {
                WriteLog("Refresh request polling recovered.");
                LastRefreshPollError = null;
            }
            return refresh;
        }
        catch (Exception ex)
        {
            if (!String.Equals(LastRefreshPollError, ex.Message, StringComparison.Ordinal))
            {
                WriteLog("Refresh request poll failed: " + ex.Message);
                LastRefreshPollError = ex.Message;
            }
            return false;
        }
    }

    private static void RunOnce()
    {
        try
        {
            Directory.CreateDirectory(InstallDirectory);
            RunHeartbeat(ReadConfig(InstalledConfig));
        }
        catch (Exception ex)
        {
            ShowFailure("Heartbeat failed", ex);
        }
    }

    private static void RunHeartbeat(AgentConfig config)
    {
        string publicIp = null;
        var errors = new List<string>();
        var warnings = new List<string>();

        foreach (var endpoint in new[]
        {
            new KeyValuePair<string, bool>("https://api4.ipify.org?format=json", true),
            new KeyValuePair<string, bool>("https://ipv4.icanhazip.com", false),
            new KeyValuePair<string, bool>("https://ipinfo.io/ip", false)
        })
        {
            try
            {
                var responseText = ReadText(endpoint.Key, 10000);
                if (endpoint.Value)
                {
                    var response = Json.Deserialize<Dictionary<string, object>>(responseText);
                    responseText = response != null && response.ContainsKey("ip")
                        ? Convert.ToString(response["ip"], CultureInfo.InvariantCulture)
                        : "";
                }

                if (!IsIPv4(responseText))
                {
                    throw new InvalidDataException("The service returned an invalid IPv4 address.");
                }

                publicIp = responseText.Trim();
                break;
            }
            catch (Exception ex)
            {
                warnings.Add(endpoint.Key + ": " + ex.Message);
            }
        }

        if (publicIp == null)
        {
            errors.Add("All public IPv4 lookup services failed. " + String.Join(" | ", warnings));
        }
        else if (warnings.Count > 0)
        {
            WriteLog("Public IPv4 fallback used. " + String.Join(" | ", warnings));
        }

        var errorMessage = String.Join(" | ", errors);
        if (errorMessage.Length > 1900)
        {
            errorMessage = errorMessage.Substring(0, 1900);
        }

        var payload = new Dictionary<string, object>
        {
            { "action", "heartbeat" },
            { "deviceId", config.DeviceId },
            { "pcName", Environment.MachineName },
            { "userName", Environment.UserName },
            { "localIp", null },
            { "publicIp", publicIp },
            { "status", errors.Count == 0 ? "OK" : "ERROR" },
            { "errorMsg", errorMessage },
            { "collectedAt", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture) }
        };

        try
        {
            PostJson(config.ApiUrl, config.DeviceToken, Json.Serialize(payload), 15000);
            WriteLog(String.Format(
                CultureInfo.InvariantCulture,
                "Heartbeat accepted. PC={0}; User={1}; PublicIPv4={2}; Status={3}",
                Environment.MachineName,
                Environment.UserName,
                publicIp ?? "unavailable",
                errors.Count == 0 ? "OK" : "ERROR"));
        }
        catch (Exception ex)
        {
            WriteLog("Backend heartbeat failed: " + ex);
        }

        if (errors.Count > 0)
        {
            WriteLog("Client diagnostic: " + String.Join(" | ", errors));
        }
    }

    private static AgentConfig ReadConfig(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Agent configuration file was not found.", path);
        }

        var values = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
        if (values == null)
        {
            throw new InvalidDataException("Agent configuration is empty or invalid JSON.");
        }

        var config = new AgentConfig
        {
            DeviceId = GetString(values, "deviceId"),
            ApiUrl = GetString(values, "apiUrl")
        };

        if (values.ContainsKey("protectedToken"))
        {
            var encrypted = Convert.FromBase64String(GetString(values, "protectedToken"));
            config.DeviceToken = Encoding.UTF8.GetString(
                ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser));
        }
        else
        {
            config.DeviceToken = GetString(values, "deviceToken");
        }

        Guid parsedId;
        if (!Guid.TryParse(config.DeviceId, out parsedId))
        {
            throw new InvalidDataException("Configuration contains an invalid device ID.");
        }
        Uri apiUri;
        if (!Uri.TryCreate(config.ApiUrl, UriKind.Absolute, out apiUri) ||
            !String.Equals(apiUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(apiUri.Host, "makejeasypro.netlify.app", StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(apiUri.AbsolutePath, "/.netlify/functions/fleet", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Configuration must use the official HTTPS fleet endpoint.");
        }
        if (String.IsNullOrWhiteSpace(config.DeviceToken) || config.DeviceToken.Length != 64)
        {
            throw new InvalidDataException("Configuration contains an invalid device credential.");
        }
        foreach (var character in config.DeviceToken)
        {
            if (!Uri.IsHexDigit(character))
            {
                throw new InvalidDataException("Configuration contains an invalid device credential.");
            }
        }

        return config;
    }

    private static string GetString(IDictionary<string, object> values, string key)
    {
        object value;
        return values.TryGetValue(key, out value)
            ? Convert.ToString(value, CultureInfo.InvariantCulture)
            : "";
    }

    private static void WriteProtectedConfig(AgentConfig config)
    {
        var encrypted = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(config.DeviceToken),
            null,
            DataProtectionScope.CurrentUser);
        var saved = new Dictionary<string, object>
        {
            { "deviceId", config.DeviceId },
            { "apiUrl", config.ApiUrl },
            { "protectedToken", Convert.ToBase64String(encrypted) }
        };
        File.WriteAllText(InstalledConfig, Json.Serialize(saved), new UTF8Encoding(false));
    }

    private static string ReadText(string url, int timeoutMilliseconds)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = "GET";
        request.Timeout = timeoutMilliseconds;
        request.ReadWriteTimeout = timeoutMilliseconds;
        request.UserAgent = "MakeJEasyIPAgent/1.0";
        request.Accept = "application/json, text/plain";
        using (var response = (HttpWebResponse)request.GetResponse())
        using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
        {
            return reader.ReadToEnd().Trim();
        }
    }

    private static string PostJson(string url, string token, string json, int timeoutMilliseconds)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = "POST";
        request.Timeout = timeoutMilliseconds;
        request.ReadWriteTimeout = timeoutMilliseconds;
        request.UserAgent = "MakeJEasyIPAgent/1.0";
        request.ContentType = "application/json; charset=utf-8";
        request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
        var bytes = Encoding.UTF8.GetBytes(json);
        request.ContentLength = bytes.Length;

        using (var requestStream = request.GetRequestStream())
        {
            requestStream.Write(bytes, 0, bytes.Length);
        }

        try
        {
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }
        catch (WebException ex)
        {
            var response = ex.Response as HttpWebResponse;
            if (response == null)
            {
                throw new InvalidOperationException("Could not reach the fleet backend: " + ex.Message, ex);
            }

            using (response)
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                var body = reader.ReadToEnd();
                throw new InvalidOperationException(
                    "Fleet backend returned HTTP " + (int)response.StatusCode + " " +
                    response.StatusDescription + (String.IsNullOrWhiteSpace(body) ? "" : ": " + body),
                    ex);
            }
        }
    }

    private static bool IsIPv4(string value)
    {
        IPAddress address;
        return !String.IsNullOrWhiteSpace(value) &&
               IPAddress.TryParse(value.Trim(), out address) &&
               address.AddressFamily == AddressFamily.InterNetwork;
    }

    private static void WriteLog(string message)
    {
        lock (LogLock)
        {
            Directory.CreateDirectory(InstallDirectory);
            var line = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture) +
                       " " + message + Environment.NewLine;
            File.AppendAllText(LogPath, line, new UTF8Encoding(false));
        }
    }

    private static void Uninstall()
    {
        if (MessageBox.Show(
                "Remove the MakeJEasy IP Agent scheduled task and its local files for this Windows user?",
                "Uninstall MakeJEasy IP Agent",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            var query = RunSchtasks("/Query /TN \"" + TaskName + "\"", false);
            if (query.ExitCode == 0)
            {
                RunSchtasks("/End /TN \"" + TaskName + "\"", false);
                RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", true);
            }
            else if (!IsMissingTask(query.Output))
            {
                throw new InvalidOperationException("Could not inspect the scheduled task: " + query.Output);
            }

            string revokeWarning = "";
            if (File.Exists(InstalledConfig))
            {
                try
                {
                    var config = ReadConfig(InstalledConfig);
                    var request = new Dictionary<string, object>
                    {
                        { "action", "unregister" },
                        { "deviceId", config.DeviceId }
                    };
                    PostJson(config.ApiUrl, config.DeviceToken, Json.Serialize(request), 15000);
                    WriteLog("Device credential revoked from fleet backend during uninstall.");
                }
                catch (Exception ex)
                {
                    revokeWarning = "\n\nThe local agent will still be removed, but backend revocation failed: " + ex.Message;
                    WriteLog("Backend revocation failed during uninstall: " + ex);
                }
            }

            StartCleanupHelper();
            MessageBox.Show(
                "The scheduled task was removed. Local agent files will be deleted after this window closes." + revokeWarning,
                "MakeJEasy IP Agent",
                MessageBoxButtons.OK,
                String.IsNullOrEmpty(revokeWarning) ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            ShowFailure("Uninstall failed; local files were kept.", ex);
        }
    }

    private static bool IsMissingTask(string output)
    {
        var value = (output ?? "").ToLowerInvariant();
        return value.Contains("cannot find the file specified") ||
               value.Contains("cannot find the path specified") ||
               value.Contains("does not exist");
    }

    private static void StartCleanupHelper()
    {
        var path = Convert.ToBase64String(Encoding.UTF8.GetBytes(InstallDirectory));
        var script = "$target=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + path + "')); " +
                     "$owner=Get-Process -Id " + Process.GetCurrentProcess().Id + " -ErrorAction SilentlyContinue; " +
                     "if($owner){$owner.WaitForExit()}; " +
                     "if(Test-Path -LiteralPath $target){Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop}";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"System32\WindowsPowerShell\v1.0\powershell.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = powershell,
            Arguments = "-NoProfile -NonInteractive -EncodedCommand " + encoded,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(startInfo);
    }

    private static ProcessResult RunSchtasks(string arguments, bool requireSuccess)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using (var process = Process.Start(startInfo))
        {
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            var result = new ProcessResult
            {
                ExitCode = process.ExitCode,
                Output = (output + Environment.NewLine + error).Trim()
            };
            if (requireSuccess && result.ExitCode != 0)
            {
                throw new InvalidOperationException("schtasks.exe failed: " + result.Output);
            }
            return result;
        }
    }

    private static void ShowFailure(string title, Exception ex)
    {
        MessageBox.Show(
            title + ":\n" + ex.Message,
            "MakeJEasy IP Agent",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }

    private sealed class ProcessResult
    {
        public int ExitCode;
        public string Output;
    }
}
