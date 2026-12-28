// F-094 FR-6, FR-7: the only place that talks to GitHub. The token goes into the Authorization header and nowhere else.

export const KEEP_DAYS = 90;
// One run of the Worker may make only a limited number of requests (50 on the free plan); the rest waits for the next day.
// With 930 attachments a month (10 pages) this still leaves more deletions than the 30 reports a day.
export const MAX_REQUESTS = 45;
const ASSET_NAME = /^R-\d{8}-[0-9a-f]{6}\.zip$/;

const API = "https://api.github.com";

function call(env, deps, url, options = {}) {
  return deps.fetch(url.startsWith("https://") ? url : `${API}/repos/${env.GITHUB_REPOSITORY}${url}`, {
    ...options,
    redirect: "manual",
    headers: {
      Accept: "application/vnd.github+json",
      "X-GitHub-Api-Version": "2022-11-28",
      "User-Agent": "uninstaller-feedback-worker",
      Authorization: `Bearer ${env.GITHUB_TOKEN}`,
      ...options.headers,
    },
  });
}

async function json(response) {
  if (!response.ok) throw new Error(`GitHub ${response.status}`);
  return response.json();
}

async function findRelease(env, deps, tag) {
  const response = await call(env, deps, `/releases/tags/${tag}`);
  return response.status === 404 ? null : json(response);
}

/** The release of the month: GitHub limits the number of attachments of one release. */
async function release(env, deps) {
  const tag = monthTag(deps.now());
  const found = await findRelease(env, deps, tag);
  if (found) return found;

  const created = await call(env, deps, "/releases", {
    method: "POST",
    body: JSON.stringify({ tag_name: tag, name: tag, body: "Attachments of problem reports." }),
  });
  // Two first reports of a month at once: the other one has created it.
  if (!created.ok) {
    const other = await findRelease(env, deps, tag);
    if (other) return other;
  }
  return json(created);
}

export function monthTag(now) {
  return `reports-${new Date(now).toISOString().slice(0, 7)}`;
}

/** Uploads the ZIP as an asset of the release and opens an issue about it. Without the issue the asset is removed. */
export async function publish(env, deps, { id, version, description, zip }) {
  // The reports are private only while the repository is: nothing is uploaded to a public one.
  const repository = await json(await call(env, deps, ""));
  if (repository.private !== true) throw new Error("The repository is not private");

  const target = await release(env, deps);
  const upload = `${target.upload_url.split("{")[0]}?name=${encodeURIComponent(id + ".zip")}`;
  if (!upload.startsWith("https://uploads.github.com/")) throw new Error("Unexpected upload address");
  const asset = await json(
    await call(env, deps, upload, { method: "POST", body: zip, headers: { "Content-Type": "application/zip" } }),
  );
  try {
    await json(
      await call(env, deps, "/issues", {
        method: "POST",
        body: JSON.stringify({ title: `${id} (${version})`, body: issueBody(id, version, description, asset.browser_download_url) }),
      }),
    );
  } catch (error) {
    await call(env, deps, `/releases/assets/${asset.id}`, { method: "DELETE" });
    throw error;
  }
}

/** The text of the user is inside a code block whose fence it cannot close: no mentions, links or markup work there. */
export function issueBody(id, version, description, link) {
  const longest = Math.max(2, ...Array.from(description.matchAll(/`+/g), (m) => m[0].length));
  const fence = "`".repeat(longest + 1);
  return [`Report ${id}, version ${version}`, "", `Attachment: ${link}`, "", `${fence}text`, description, fence].join("\n");
}

/**
 * Removes the attachments older than KEEP_DAYS, the oldest months first, and the emptied releases of past months. Only what
 * the Worker itself made is touched; one run makes at most MAX_REQUESTS requests.
 */
export async function removeOldReports(env, deps) {
  let requests = 0;
  const limited = {
    now: deps.now,
    fetch: (...args) => {
      requests++;
      return deps.fetch(...args);
    },
  };
  const releases = (await json(await call(env, limited, "/releases?per_page=100")))
    .filter((r) => /^reports-\d{4}-\d{2}$/.test(r.tag_name))
    .sort((a, b) => a.tag_name.localeCompare(b.tag_name));

  const cutoff = deps.now() - KEEP_DAYS * 24 * 60 * 60 * 1000;
  let removed = 0;
  for (const target of releases) {
    // A month that began after the cutoff has nothing old yet.
    if (Date.parse(`${target.tag_name.slice(8)}-01T00:00:00Z`) > cutoff) break;

    // All pages first: deleting while paging would skip entries.
    const assets = [];
    const old = [];
    let complete = false;
    for (let page = 1; !complete && old.length < MAX_REQUESTS - requests - 1 && requests < MAX_REQUESTS; page++) {
      const found = await json(await call(env, limited, `/releases/${target.id}/assets?per_page=100&page=${page}`));
      assets.push(...found);
      old.push(...found.filter((a) => ASSET_NAME.test(a.name) && Date.parse(a.created_at) < cutoff));
      complete = found.length < 100;
    }

    let gone = 0;
    for (const asset of old) {
      if (requests >= MAX_REQUESTS) break;
      const response = await call(env, limited, `/releases/assets/${asset.id}`, { method: "DELETE" });
      if (response.ok) gone++;
    }
    removed += gone;

    const past = target.tag_name < monthTag(deps.now());
    if (past && complete && gone === assets.length && requests < MAX_REQUESTS) {
      await call(env, limited, `/releases/${target.id}`, { method: "DELETE" });
    }
    if (requests >= MAX_REQUESTS) break;
  }

  return removed;
}
