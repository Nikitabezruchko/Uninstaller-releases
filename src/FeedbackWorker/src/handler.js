// F-094 FR-6: POST /report with a ZIP. Everything received is untrusted. Answers carry a number or an error code only.
import { publish } from "./github.js";
import { askLimiter } from "./limiter.js";

// The same limit as ReportPackager.MaxZipBytes of the application.
export const MAX_BYTES = 8 * 1024 * 1024;
const MAX_DESCRIPTION_CHARS = 600;
const SIGNATURE = [0x50, 0x4b, 0x03, 0x04];
// The end record of a ZIP: its smallest size, and the longest comment that may follow it.
const END_BYTES = 22;
const MAX_COMMENT = 0xffff;

const refuse = (status, error) => Response.json({ error }, { status });

export async function handleRequest(request, env, deps) {
  if (new URL(request.url).pathname !== "/report") return refuse(404, "not-found");
  if (request.method !== "POST") return refuse(405, "method");

  const length = Number(request.headers.get("content-length") ?? NaN);
  if (!Number.isInteger(length) || length < END_BYTES) return refuse(411, "length");
  if (length > MAX_BYTES) return refuse(413, "too-large");
  if (!request.body) return refuse(400, "not-zip");

  const reader = request.body.getReader();
  try {
    // The signature is checked on the first bytes, before the rest is taken into memory.
    const chunks = [];
    let size = 0;
    const read = async () => {
      const { done, value } = await reader.read();
      if (!done) {
        chunks.push(value);
        size += value.byteLength;
      }
      return !done;
    };

    while (size < SIGNATURE.length && (await read()));
    const head = concat(chunks, size);
    if (size < SIGNATURE.length || SIGNATURE.some((b, i) => head[i] !== b)) return refuse(400, "not-zip");

    const address = request.headers.get("cf-connecting-ip") ?? "unknown";
    if (!(await askLimiter(env, { address, now: deps.now() }))) return refuse(429, "too-many");

    while (size <= MAX_BYTES && (await read()));
    if (size > MAX_BYTES) return refuse(413, "too-large");

    const zip = concat(chunks, size);
    if (!hasEndRecord(zip)) return refuse(400, "not-zip");

    const id = newId(deps.now());
    await publish(env, deps, {
      id,
      version: version(request.headers.get("x-report-version")),
      description: description(request.headers.get("x-report-description")),
      zip,
    });
    return Response.json({ id }, { status: 201 });
  } catch {
    // Nothing of the error goes out or into the log: it may quote requests to GitHub.
    return refuse(502, "failed");
  } finally {
    reader.cancel().catch(() => {});
  }
}

function concat(chunks, size) {
  const all = new Uint8Array(size);
  let at = 0;
  for (const chunk of chunks) {
    all.set(chunk, at);
    at += chunk.byteLength;
  }
  return all;
}

function hasEndRecord(zip) {
  for (let at = zip.length - END_BYTES; at >= 0 && at >= zip.length - END_BYTES - MAX_COMMENT; at--) {
    if (zip[at] === 0x50 && zip[at + 1] === 0x4b && zip[at + 2] === 0x05 && zip[at + 3] === 0x06) {
      if (at + END_BYTES + zip[at + 20] + zip[at + 21] * 256 === zip.length) return true;
    }
  }
  return false;
}

function newId(now) {
  const random = Array.from(crypto.getRandomValues(new Uint8Array(3)), (b) => b.toString(16).padStart(2, "0")).join("");
  return `R-${new Date(now).toISOString().slice(0, 10).replaceAll("-", "")}-${random}`;
}

function version(value) {
  return /^\d{1,4}\.\d{1,4}\.\d{1,4}$/.test(value ?? "") ? value : "unknown";
}

function description(value) {
  let text;
  try {
    text = decodeURIComponent((value ?? "").slice(0, MAX_DESCRIPTION_CHARS * 12));
  } catch {
    return "";
  }
  // Control and direction-override characters are dropped; line breaks stay.
  return text
    .replace(/\r\n?/g, "\n")
    .replace(/[\u0000-\u0008\u000b-\u001f\u007f\u200b-\u200f\u202a-\u202e\u2066-\u2069]/g, "")
    .slice(0, MAX_DESCRIPTION_CHARS);
}
