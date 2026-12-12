import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";

const source = await readFile(new URL("./stats-worker.js", import.meta.url));
const { default: worker } = await import(`data:text/javascript;base64,${source.toString("base64")}`);

test("legacy counts and mutually exclusive feedback persist through downloads and GET", async () => {
    const deviceId = "01234567-0123-0123-0123-0123456789ab";
    const modId = "LegacyMod";
    const key = "mod:legacymod";
    const records = new Map([[key, {
        value: JSON.stringify({ downloadCount: 7, feedback: [deviceId] }),
        metadata: { downloadCount: 7, feedbackCount: 1 },
    }]]);
    let writes = 0;
    const env = { MOD_STATS: {
        async get(name) {
            const record = records.get(name);
            return record ? JSON.parse(record.value) : null;
        },
        async put(name, value, { metadata }) {
            writes++;
            records.set(name, { value, metadata });
        },
        async list({ prefix }) {
            return {
                keys: Array.from(records, ([name, { metadata }]) => ({ name, metadata }))
                    .filter(({ name }) => name.startsWith(prefix)),
                list_complete: true,
            };
        },
    } };

    const counts = (downloadCount, feedbackCount, brokenCount) => ({ downloadCount, feedbackCount, brokenCount });
    async function request(path, body) {
        const options = body && { method: "POST", body: JSON.stringify(body) };
        const response = await worker.fetch(new Request(`https://stats.example/v1/${path}`, options), env);
        assert.equal(response.status, 200);
        return response.json();
    }
    const vote = (action) => request("feedback", { modId, deviceId, action });
    const readStats = async () => (await request("stats")).mods.legacymod;

    assert.deepEqual(await readStats(), counts(7, 1, 0));
    assert.deepEqual(await vote("add"), counts(7, 1, 0));
    assert.equal(writes, 0);

    assert.deepEqual(await vote("addBroken"), counts(7, 0, 1));
    assert.deepEqual(await vote("addBroken"), counts(7, 0, 1));
    assert.deepEqual(await vote("remove"), counts(7, 0, 1));
    assert.equal(writes, 1);
    assert.deepEqual(await readStats(), counts(7, 0, 1));

    assert.deepEqual(await request("download", { modId, deviceId }), { downloadCount: 8 });
    assert.deepEqual(await readStats(), counts(8, 0, 1));
    assert.deepEqual(await vote("add"), counts(8, 1, 0));
    assert.deepEqual(await vote("remove"), counts(8, 0, 0));
    assert.deepEqual(await vote("addBroken"), counts(8, 0, 1));
    assert.deepEqual(await vote("removeBroken"), counts(8, 0, 0));
    assert.deepEqual(await vote("removeBroken"), counts(8, 0, 0));
    assert.equal(writes, 6);
    assert.deepEqual(await readStats(), counts(8, 0, 0));
});
