import { createHash, randomUUID, timingSafeEqual } from "node:crypto";
import { isIPv4 } from "node:net";
import { getStore } from "@netlify/blobs";

const DEVICE_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const MAX_LABEL_LENGTH = 80;

function jsonResponse(payload, status = 200) {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store" }
  });
}

function equalSecret(actual, expected) {
  if (typeof actual !== "string" || typeof expected !== "string") return false;
  const actualBytes = Buffer.from(actual);
  const expectedBytes = Buffer.from(expected);
  return actualBytes.length === expectedBytes.length && timingSafeEqual(actualBytes, expectedBytes);
}

function tokenHash(token) {
  return createHash("sha256").update(token, "utf8").digest("hex");
}

function validId(value) {
  return typeof value === "string" && DEVICE_ID_PATTERN.test(value);
}

function validText(value, maxLength) {
  return typeof value === "string" && value.length <= maxLength;
}

async function authorizeDashboard(request) {
  const expected = (process.env.proxctl || "").trim();
  if (!expected) {
    return { ok: false, response: jsonResponse({ error: "Netlify environment variable proxctl is missing. Set the exact key and redeploy." }, 503) };
  }
  if (expected.length < 32) {
    return { ok: false, response: jsonResponse({ error: "The Netlify variable proxctl must contain a random secret of at least 32 characters. Update its value and redeploy." }, 503) };
  }
  const authorization = request.headers.get("authorization") || "";
  const provided = authorization.startsWith("Bearer ") ? authorization.slice(7) : "";
  if (!equalSecret(provided, expected)) {
    return { ok: false, response: jsonResponse({ error: "Dashboard authentication failed. Check the value configured for Netlify variable proxctl." }, 401) };
  }
  return { ok: true };
}

async function authorizeDevice(request, credentials, deviceId) {
  const authorization = request.headers.get("authorization") || "";
  const provided = authorization.startsWith("Bearer ") ? authorization.slice(7) : "";
  if (!validId(deviceId) || !/^[0-9a-f]{64}$/i.test(provided)) return false;
  const storedHash = await credentials.get(deviceId);
  return typeof storedHash === "string" && equalSecret(tokenHash(provided), storedHash);
}

async function parseBody(request) {
  try {
    return await request.json();
  } catch {
    return null;
  }
}

async function listDevices(statusStore, labelStore) {
  const { blobs } = await statusStore.list();
  const devices = await Promise.all(blobs.map(async blob => {
    const status = await statusStore.get(blob.key, { type: "json" });
    if (!status || !validId(status.deviceId)) return null;
    const labelData = await labelStore.get(status.deviceId, { type: "json" });
    return { ...status, label: labelData?.label || "" };
  }));
  return devices.filter(Boolean);
}

async function runDiagnostics(statusStore, labelStore, credentialStore, refreshStore) {
  const checks = [
    { name: "Function runtime", ok: true, detail: "Netlify Function is responding." },
    { name: "Dashboard authorization", ok: true, detail: "Dashboard token accepted." }
  ];
  const scratch = `diagnostic-${randomUUID()}`;
  for (const [name, store] of [
    ["Status storage read/write", statusStore],
    ["Owner-label storage read/write", labelStore],
    ["Credential storage read/write", credentialStore],
    ["Refresh-request storage read/write", refreshStore]
  ]) {
    try {
      await store.set(scratch, "diagnostic");
      const value = await store.get(scratch);
      if (value !== "diagnostic") throw new Error("Stored value did not match.");
      checks.push({ name, ok: true, detail: "Write and read succeeded." });
    } catch (error) {
      checks.push({ name, ok: false, detail: `Storage check failed: ${error.message}` });
    } finally {
      try {
        await store.delete(scratch);
      } catch (error) {
        checks.push({ name: `${name} cleanup`, ok: false, detail: `Could not remove temporary diagnostic record: ${error.message}` });
      }
    }
  }
  return checks;
}

export default async function handler(request) {
  try {
    const statusStore = getStore("makejeasy-fleet-status");
    const labelStore = getStore("makejeasy-fleet-labels");
    const credentialStore = getStore("makejeasy-fleet-credentials");
    const refreshStore = getStore("makejeasy-fleet-refresh");

    if (request.method === "GET") {
      const url = new URL(request.url);
      const action = url.searchParams.get("action");
      if (action !== "list" && action !== "diagnostics") return jsonResponse({ error: "Unknown action." }, 400);
      const auth = await authorizeDashboard(request);
      if (!auth.ok) return auth.response;
      if (action === "diagnostics") {
        const checks = await runDiagnostics(statusStore, labelStore, credentialStore, refreshStore);
        return jsonResponse({ checks });
      }
      return jsonResponse({ devices: await listDevices(statusStore, labelStore) });
    }

    if (request.method !== "POST") return jsonResponse({ error: "Method not allowed." }, 405);
    const body = await parseBody(request);
    if (!body || typeof body !== "object" || Array.isArray(body)) return jsonResponse({ error: "Request body must be a JSON object." }, 400);

    if (body.action === "check-refresh") {
      if (!validId(body.deviceId)) return jsonResponse({ error: "Invalid device ID." }, 400);
      if (!await authorizeDevice(request, credentialStore, body.deviceId)) {
        return jsonResponse({ error: "Device authentication failed." }, 401);
      }
      const pendingRefresh = await refreshStore.get(body.deviceId, { type: "json" });
      if (!pendingRefresh) return jsonResponse({ refresh: false });
      const requestedAt = Date.parse(pendingRefresh.requestedAt || "");
      const age = Date.now() - requestedAt;
      if (!Number.isFinite(requestedAt) || age < -60000 || age > 5 * 60 * 1000) {
        await refreshStore.delete(body.deviceId);
        return jsonResponse({ refresh: false });
      }
      await refreshStore.delete(body.deviceId);
      return jsonResponse({ refresh: true, requestedAt: pendingRefresh.requestedAt });
    }

    if (body.action === "heartbeat") {
      if (!validId(body.deviceId)) return jsonResponse({ error: "Invalid device ID." }, 400);
      if (!await authorizeDevice(request, credentialStore, body.deviceId)) {
        return jsonResponse({ error: "Device authentication failed. Re-enroll this client from the protected dashboard." }, 401);
      }
      if (!validText(body.pcName, 100) || !validText(body.userName, 100) || !validText(body.errorMsg || "", 2000)) {
        return jsonResponse({ error: "Invalid PC name, username, or diagnostic message." }, 400);
      }
      const status = body.status === "ERROR" ? "ERROR" : body.status === "OK" ? "OK" : null;
      if (!status) return jsonResponse({ error: "Invalid heartbeat status." }, 400);
      const safeIp = value => typeof value === "string" && isIPv4(value) ? value : null;
      const receivedAt = new Date().toISOString();
      const record = {
        deviceId: body.deviceId,
        pcName: body.pcName,
        userName: body.userName,
        localIp: safeIp(body.localIp),
        publicIp: safeIp(body.publicIp),
        status,
        errorMsg: body.errorMsg || "",
        collectedAt: validText(body.collectedAt, 64) ? body.collectedAt : "",
        receivedAt
      };
      await statusStore.setJSON(body.deviceId, record);
      return jsonResponse({ ok: true, receivedAt });
    }

    if (body.action === "unregister") {
      if (!validId(body.deviceId)) return jsonResponse({ error: "Invalid device ID." }, 400);
      if (!await authorizeDevice(request, credentialStore, body.deviceId)) {
        return jsonResponse({ error: "Device authentication failed; backend record was not removed." }, 401);
      }
      await Promise.all([
        credentialStore.delete(body.deviceId),
        statusStore.delete(body.deviceId),
        labelStore.delete(body.deviceId),
        refreshStore.delete(body.deviceId)
      ]);
      return jsonResponse({ ok: true });
    }

    const auth = await authorizeDashboard(request);
    if (!auth.ok) return auth.response;

    if (body.action === "request-refresh") {
      const { blobs } = await credentialStore.list();
      const deviceIds = blobs.map(blob => blob.key).filter(validId);
      const requestedAt = new Date().toISOString();
      await Promise.all(deviceIds.map(deviceId =>
        refreshStore.setJSON(deviceId, { requestedAt })
      ));
      return jsonResponse({ requestedAt, deviceIds });
    }

    if (body.action === "enroll") {
      if (!validId(body.deviceId) || typeof body.deviceToken !== "string" || !/^[0-9a-f]{64}$/i.test(body.deviceToken)) {
        return jsonResponse({ error: "Invalid device ID or device token." }, 400);
      }
      if (!validText(body.label, MAX_LABEL_LENGTH) || !body.label.trim()) {
        return jsonResponse({ error: "Assigned name must be between 1 and 80 characters." }, 400);
      }
      await credentialStore.set(body.deviceId, tokenHash(body.deviceToken));
      await labelStore.setJSON(body.deviceId, { label: body.label.trim() });
      return jsonResponse({ ok: true });
    }

    if (body.action === "label") {
      if (!validId(body.deviceId) || !validText(body.label, MAX_LABEL_LENGTH)) {
        return jsonResponse({ error: "Invalid device ID or assigned name." }, 400);
      }
      if (!await credentialStore.get(body.deviceId)) return jsonResponse({ error: "Unknown device. Enroll a client first." }, 404);
      await labelStore.setJSON(body.deviceId, { label: body.label.trim() });
      return jsonResponse({ ok: true });
    }

    if (body.action === "revoke") {
      if (!validId(body.deviceId)) return jsonResponse({ error: "Invalid device ID." }, 400);
      if (!await credentialStore.get(body.deviceId)) return jsonResponse({ error: "Unknown device. Enroll a client first." }, 404);
      await Promise.all([
        credentialStore.delete(body.deviceId),
        statusStore.delete(body.deviceId),
        labelStore.delete(body.deviceId),
        refreshStore.delete(body.deviceId)
      ]);
      return jsonResponse({ ok: true });
    }

    return jsonResponse({ error: "Unknown action." }, 400);
  } catch (error) {
    return jsonResponse({ error: `Fleet backend failure: ${error.message}` }, 500);
  }
}
