import assert from "node:assert/strict";
import { test } from "node:test";

import { issueBody, MAX_REQUESTS, removeOldReports } from "../src/github.js";
import { handleRequest, MAX_BYTES } from "../src/handler.js";
import { addressKey, askLimiter, Limiter } from "../src/limiter.js";

const TOKEN = "test-token-value";
const DAY = 24 * 60 * 60 * 1000;
const NOW = Date.parse("2026-12-28T12:00:00Z");
// A local header and the end record of a ZIP.
const ZIP = new Uint8Array([0x50, 0x4b, 0x03, 0x04, 1, 2, 3, 4, 0x50, 0x4b, 0x05, 0x06, ...new Array(18).fill(0)]);

function environment() {
  const values = new Map();
  const limiter = new Limiter({
    storage: {
      get: async (k) => structuredClone(values.get(k)),
      put: async (k, v) => values.set(k, v),
      delete: async (k) => values.delete(k),
    },
  });
  return {
    values,
    GITHUB_TOKEN: TOKEN,
    GITHUB_REPOSITORY: "owner/feedback",
    LIMITER: { idFromName: (n) => n, get: () => ({ fetch: (url, init) => limiter.fetch(new Request(url, init)) }) },
  };
}

function github(overrides = {}) {
  const calls = [];
  const deps = {
    calls,
    time: NOW,
    now: () => deps.time,
    fetch: async (url, options = {}) => {
      const method = options.method ?? "GET";
      calls.push({ method, url, options });
      for (const [key, respond] of Object.entries(overrides)) {
        if (`${method} ${url}`.includes(key)) return respond();
      }
      if (url.includes("/releases/tags/")) {
        return Response.json({ id: 7, upload_url: "https://uploads.github.com/repos/owner/feedback/releases/7/assets{?name,label}" });
      }
      if (url.endsWith("/repos/owner/feedback")) return Response.json({ private: true });
      if (url.startsWith("https://uploads.github.com/")) return Response.json({ id: 5, browser_download_url: "https://github.com/x.zip" }, { status: 201 });
      return Response.json({ number: 1 }, { status: 201 });
    },
  };
  return deps;
}

function report({ body = ZIP, method = "POST", path = "/report", headers = {}, address = "203.0.113.7" } = {}) {
  return new Request(`https://receiver.example.com${path}`, {
    method,
    body: method === "GET" ? undefined : body,
    headers: {
      "content-length": String(body.byteLength),
      "cf-connecting-ip": address,
      "x-report-version": "1.0.2",
      "x-report-description": encodeURIComponent("broken @octocat see https://example.com ``` end"),
      ...headers,
    },
  });
}

test("not a POST, not a ZIP, too large: refused without calling GitHub", async () => {
  const env = environment();
  const deps = github();
  const cases = [
    [report({ method: "GET" }), 405],
    [report({ path: "/other" }), 404],
    [report({ body: new TextEncoder().encode("MZ this is not a zip file at all") }), 400],
    [report({ headers: { "content-length": String(MAX_BYTES + 1) } }), 413],
    // The announced length is a lie: the real one counts.
    [report({ body: new Uint8Array(MAX_BYTES + 1).fill(0).map((_, i) => ZIP[i] ?? 0), headers: { "content-length": "100" } }), 413],
  ];
  for (const [request, status] of cases) {
    assert.equal((await handleRequest(request, env, deps)).status, status);
  }
  assert.equal(deps.calls.length, 0);
});

test("success: an asset and an issue; the token stays in the Authorization header; the text cannot act", async () => {
  const env = environment();
  const deps = github();

  const response = await handleRequest(report(), env, deps);
  const answer = await response.text();

  assert.equal(response.status, 201);
  assert.match(JSON.parse(answer).id, /^R-20261228-[0-9a-f]{6}$/);
  assert.ok(!answer.includes(TOKEN));
  const upload = deps.calls.find((c) => c.url.startsWith("https://uploads.github.com/"));
  assert.deepEqual(upload.options.body, ZIP);
  const issue = JSON.parse(deps.calls.find((c) => c.url.endsWith("/issues")).options.body);
  assert.ok(!issue.title.includes("broken"));
  assert.ok(issue.body.includes("````text\nbroken @octocat see https://example.com ``` end\n````"));
  assert.ok(!issue.body.includes(TOKEN));
  assert.ok(deps.calls.every((c) => c.options.headers.Authorization === `Bearer ${TOKEN}`));
  assert.ok(!JSON.stringify([...env.values]).includes("203.0.113.7"));
});

test("the 4th report in 10 minutes is refused without GitHub; later it passes again", async () => {
  const env = environment();
  const deps = github();
  for (let i = 0; i < 3; i++) assert.equal((await handleRequest(report(), env, deps)).status, 201);
  const before = deps.calls.length;

  assert.equal((await handleRequest(report(), env, deps)).status, 429);
  assert.equal(deps.calls.length, before);
  assert.equal((await handleRequest(report({ address: "203.0.113.8" }), env, deps)).status, 201);
  deps.time += 10 * 60 * 1000;
  assert.equal((await handleRequest(report(), env, deps)).status, 201);
});

test("5 a day from one address and 30 a day in total", async () => {
  const env = environment();
  const deps = github();
  for (let i = 0; i < 5; i++) {
    assert.equal((await handleRequest(report(), env, deps)).status, 201);
    deps.time += 10 * 60 * 1000;
  }
  assert.equal((await handleRequest(report(), env, deps)).status, 429);

  for (let i = 0; i < 25; i++) assert.equal((await handleRequest(report({ address: `198.51.100.${i}` }), env, deps)).status, 201);
  assert.equal((await handleRequest(report({ address: "203.0.113.200" }), env, deps)).status, 429);
  deps.time += DAY;
  assert.equal((await handleRequest(report(), env, deps)).status, 201);
});

test("addresses of one IPv6 /64 are one sender; a mapped IPv4 is the IPv4", async () => {
  assert.equal(addressKey("2001:db8:1:2::1"), addressKey("2001:0db8:0001:0002:ffff:eeee:dddd:cccc"));
  assert.notEqual(addressKey("2001:db8:1:2::1"), addressKey("2001:db8:1:3::1"));
  assert.equal(addressKey("::ffff:203.0.113.7"), "203.0.113.7");
  const env = environment();
  const deps = github();
  for (let i = 1; i <= 3; i++) assert.equal((await handleRequest(report({ address: `2001:db8:1:2::${i}` }), env, deps)).status, 201);
  assert.equal((await handleRequest(report({ address: "2001:db8:1:2:aaaa::9" }), env, deps)).status, 429);
});

test("the salt and the hashes of a past day are forgotten", async () => {
  const env = environment();
  await handleRequest(report(), env, github());

  await askLimiter(env, { now: NOW });
  assert.equal(env.values.size, 1);
  await askLimiter(env, { now: NOW + DAY });
  assert.equal(env.values.size, 0);
});

test("a ZIP without its end is refused; four bytes do not reach the limits", async () => {
  const env = environment();
  const deps = github();

  assert.equal((await handleRequest(report({ body: ZIP.slice(0, 4) }), env, deps)).status, 411);
  assert.equal(env.values.size, 0);
  const cut = new Uint8Array(30);
  cut.set(ZIP.slice(0, 4));
  assert.equal((await handleRequest(report({ body: cut }), env, deps)).status, 400);
  assert.equal(deps.calls.length, 0);
});

test("a new month has its own release; a public repository gets nothing", async () => {
  const deps = github();
  await handleRequest(report(), environment(), deps);
  deps.time = Date.parse("2027-01-01T00:00:00Z");
  await handleRequest(report(), environment(), deps);
  assert.deepEqual(
    deps.calls.filter((c) => c.url.includes("/releases/tags/")).map((c) => c.url.split("/").pop()),
    ["reports-2026-12", "reports-2027-01"],
  );

  const open = github({ "GET https://api.github.com/repos/owner/feedback": () => Response.json({ private: false }) });
  assert.equal((await handleRequest(report(), environment(), open)).status, 502);
  assert.equal(open.calls.length, 1);
});

test("a failure of GitHub gives a code only, and the asset without an issue is removed", async () => {
  const deps = github({ "/issues": () => new Response(`secret details ${TOKEN}`, { status: 500 }) });

  const response = await handleRequest(report(), environment(), deps);

  assert.equal(response.status, 502);
  assert.deepEqual(await response.json(), { error: "failed" });
  assert.ok(deps.calls.some((c) => c.method === "DELETE" && c.url.endsWith("/releases/assets/5")));
});

test("the release is created when there is none, or read again when another report has just made it", async () => {
  const missing = () => new Response("", { status: 404 });
  const made = () => Response.json({ id: 7, upload_url: "https://uploads.github.com/repos/owner/feedback/releases/7/assets{?name}" });
  const deps = github({ "/releases/tags/": missing, "POST https://api.github.com/repos/owner/feedback/releases": made });
  assert.equal((await handleRequest(report(), environment(), deps)).status, 201);

  let reads = 0;
  const raced = github({
    "/releases/tags/": () => (reads++ === 0 ? missing() : made()),
    "POST https://api.github.com/repos/owner/feedback/releases": () => new Response("", { status: 422 }),
  });
  assert.equal((await handleRequest(report(), environment(), raced)).status, 201);
});

const asset = (id, age, name = `R-20260101-${String(id).padStart(6, "0")}.zip`) => ({ id, name, created_at: new Date(NOW - age * DAY).toISOString() });
const removedIds = (deps) => deps.calls.filter((c) => c.method === "DELETE").map((c) => c.url.split("/").slice(-2).join("/"));

test("attachments of 89 and 91 days: only the second is removed; foreign names and tags stay", async () => {
  const deps = github({
    "/releases?per_page": () => Response.json([{ id: 1, tag_name: "v1.0.0" }, { id: 7, tag_name: "reports-2026-09" }]),
    "/releases/7/assets?": () => Response.json([asset(89, 89), asset(91, 91), asset(400, 400, "backup.zip")]),
    "DELETE ": () => new Response(null, { status: 204 }),
  });

  assert.equal(await removeOldReports(environment(), deps), 1);
  assert.deepEqual(removedIds(deps), ["assets/91"]);
  assert.ok(!deps.calls.some((c) => c.url.includes("/releases/1/")));
});

test("an emptied month is removed with its release", async () => {
  const deps = github({
    "/releases?per_page": () => Response.json([{ id: 7, tag_name: "reports-2026-08" }]),
    "/releases/7/assets?": () => Response.json([asset(1, 130)]),
    "DELETE ": () => new Response(null, { status: 204 }),
  });

  await removeOldReports(environment(), deps);

  assert.deepEqual(removedIds(deps), ["assets/1", "releases/7"]);
});

test("a full month is cleared within the request budget, oldest first, faster than reports arrive", async () => {
  const full = Array.from({ length: 100 }, (_, i) => asset(i + 1, 130));
  const deps = github({
    "/releases?per_page": () => Response.json([{ id: 8, tag_name: "reports-2026-09" }, { id: 7, tag_name: "reports-2026-08" }]),
    "/releases/7/assets?": () => Response.json(full),
    "DELETE ": () => new Response(null, { status: 204 }),
  });

  const removed = await removeOldReports(environment(), deps);

  assert.ok(deps.calls.length <= MAX_REQUESTS);
  assert.ok(removed > 30);
  assert.ok(!deps.calls.some((c) => c.url.includes("/releases/8/")));
});

test("a fence in the text cannot close the block", () => {
  assert.ok(issueBody("R-1", "1.0.0", "`````", "link").endsWith("``````text\n`````\n``````"));
});
