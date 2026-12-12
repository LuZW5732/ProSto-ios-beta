// Deploy this file as a module Worker and bind a KV namespace as MOD_STATS.
// With Wrangler set main = "stats-worker.js" when running from Tools/Workshop,
// set a compatibility_date, and declare [[kv_namespaces]] with
// binding = "MOD_STATS" and id = "<namespace ID>". Set the catalogue's
// statsApiUrl to the HTTPS origin of the deployed Worker.
//
// KV is eventually consistent and accepts one write per second per key.
// Locks and cooldowns below apply within a single isolate. Concurrent writes
// across isolates can overwrite one another, and public reads can lag behind
// successful mutations. Counts are best-effort across Cloudflare locations.
// Mutations return 429 when a same-isolate write cannot start promptly or KV
// rejects a write due to its own rate limit.
// This API accepts client-generated device IDs as deduplication keys, so it
// does not authenticate users or prevent someone from submitting more IDs.

// POST /v1/feedback { modId, deviceId, action } accepts add/remove (working)
// and addBroken/removeBroken. Adding replaces the device's opposite vote.
// Feedback responses and GET /v1/stats entries include downloadCount,
// feedbackCount and brokenCount. Legacy records have zero broken votes.
const keyPrefix = "mod:";
const modIdPattern = /^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$/;
const deviceIdPattern = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const feedbackActions = new Set(["add", "remove", "addBroken", "removeBroken"]);
const writeIntervalMs = 1050;
const maxQueueWaitMs = 5000;
const inProgress = new Set();
const lastWrites = new Map();

function json(value, status = 200, headers = {}) {
    return Response.json(value, {
        status,
        headers: { "Cache-Control": "no-store", ...headers },
    });
}

function busy() {
    return json({ error: "Try again shortly" }, 429, { "Retry-After": "1" });
}

function delay(ms) {
    return new Promise((resolve) => setTimeout(resolve, ms));
}

async function listStats(kv) {
    const mods = Object.create(null);
    let cursor;
    do {
        const page = await kv.list({ prefix: keyPrefix, cursor });
        for (const key of page.keys) {
            if (key.metadata) {
                mods[key.name.slice(keyPrefix.length)] = {
                    downloadCount: key.metadata.downloadCount,
                    feedbackCount: key.metadata.feedbackCount,
                    brokenCount: key.metadata.brokenCount ?? 0,
                };
            }
        }
        cursor = page.list_complete ? undefined : page.cursor;
    } while (cursor);
    return json({ mods });
}

async function updateStats(request, kv, isFeedback) {
    let input;
    try {
        input = await request.json();
    } catch {
        return json({ error: "Invalid JSON" }, 400);
    }

    if (typeof input?.modId !== "string" || !modIdPattern.test(input.modId)) {
        return json({ error: "Invalid modId" }, 400);
    }
    if (typeof input.deviceId !== "string" || !deviceIdPattern.test(input.deviceId)) {
        return json({ error: "Invalid deviceId" }, 400);
    }
    if (isFeedback && !feedbackActions.has(input.action)) {
        return json({ error: "Invalid feedback action" }, 400);
    }

    const key = keyPrefix + input.modId.toLowerCase();
    const deadline = Date.now() + maxQueueWaitMs;
    while (inProgress.has(key)) {
        if (Date.now() >= deadline) {
            return busy();
        }
        // Each request owns its timer. No request awaits another's KV I/O.
        await delay(50);
    }

    inProgress.add(key);
    try {
        const stats = await kv.get(key, "json") ?? { downloadCount: 0, feedback: [] };
        const deviceIds = new Set(stats.feedback);
        const brokenDeviceIds = new Set(stats.broken);
        const deviceId = input.deviceId.toLowerCase();
        const add = input.action === "add" || input.action === "addBroken";
        const broken = input.action === "addBroken" || input.action === "removeBroken";
        const votes = broken ? brokenDeviceIds : deviceIds;
        const oppositeVotes = broken ? deviceIds : brokenDeviceIds;
        const unchanged = isFeedback && votes.has(deviceId) === add && (!add || !oppositeVotes.has(deviceId));
        if (!isFeedback) {
            stats.downloadCount++;
        } else if (add) {
            votes.add(deviceId);
            oppositeVotes.delete(deviceId);
        } else {
            votes.delete(deviceId);
        }

        const counts = {
            downloadCount: stats.downloadCount,
            feedbackCount: deviceIds.size,
            brokenCount: brokenDeviceIds.size,
        };
        if (unchanged) {
            return json(counts);
        }

        const now = Date.now();
        for (const [modKey, writtenAt] of lastWrites) {
            if (now - writtenAt >= writeIntervalMs) {
                lastWrites.delete(modKey);
            }
        }
        const readyAt = (lastWrites.get(key) ?? -Infinity) + writeIntervalMs;
        if (readyAt > deadline) {
            return busy();
        }
        if (readyAt > now) {
            await delay(readyAt - now);
        }

        stats.feedback = [...deviceIds];
        stats.broken = [...brokenDeviceIds];
        await kv.put(key, JSON.stringify(stats), { metadata: counts });
        lastWrites.set(key, Date.now());
        return json(isFeedback ? counts : { downloadCount: counts.downloadCount });
    } finally {
        inProgress.delete(key);
    }
}

export default {
    async fetch(request, env) {
        const path = new URL(request.url).pathname;
        let method;
        switch (path) {
            case "/v1/stats":
                method = "GET";
                break;
            case "/v1/feedback":
            case "/v1/download":
                method = "POST";
                break;
            default:
                return json({ error: "Unknown endpoint" }, 404);
        }
        if (request.method !== method) {
            return json({ error: "Method not allowed" }, 405, { Allow: method });
        }

        try {
            if (path === "/v1/stats") {
                return await listStats(env.MOD_STATS);
            }
            return await updateStats(request, env.MOD_STATS, path === "/v1/feedback");
        } catch (error) {
            if (/\b429\b/.test(String(error))) {
                return busy();
            }
            return json({ error: "Stats storage unavailable" }, 503);
        }
    },
};
