// F-094 FR-6: at most 3 reports per 10 minutes and 5 a day from one address, 30 a day in total.
// An address is kept only as a salted hash; salt and hashes live for one day (together they could be searched through).

export const WINDOW_MS = 10 * 60 * 1000;
export const PER_WINDOW = 3;
export const PER_ADDRESS_DAY = 5;
export const PER_DAY = 30;

const day = (now) => new Date(now).toISOString().slice(0, 10);

/** One computer: an IPv4 address, or the /64 network of an IPv6 address. */
export function addressKey(address) {
  if (!address.includes(":")) return address;
  const mapped = address.match(/(\d+\.\d+\.\d+\.\d+)$/);
  if (mapped && /^(0*:)*:?ffff:/i.test(address)) return mapped[1];

  const [head, tail] = address.split("::");
  const left = head ? head.split(":") : [];
  const right = tail ? tail.split(":") : [];
  const zeros = tail === undefined ? 0 : Math.max(0, 8 - left.length - right.length);
  const groups = [...left, ...Array(zeros).fill("0"), ...right];
  return groups.slice(0, 4).map((g) => (parseInt(g, 16) || 0).toString(16)).join(":") + "::/64";
}

/** Counts the report when it is allowed. `storage` has get(key), put(key, value) and delete(key). */
export async function take(storage, address, now) {
  let state = await storage.get("state");
  if (state?.day !== day(now)) {
    state = { day: day(now), total: 0, salt: crypto.randomUUID(), hits: {} };
  }

  const hash = await digest(state.salt + "|" + addressKey(address));
  const times = state.hits[hash] ?? [];
  const recent = times.filter((t) => now - t < WINDOW_MS).length;
  // A refusal writes nothing.
  if (state.total >= PER_DAY || times.length >= PER_ADDRESS_DAY || recent >= PER_WINDOW) return false;

  state.hits[hash] = [...times, now];
  state.total += 1;
  await storage.put("state", state);
  return true;
}

/** Forgets the salt and the hashes of a past day. */
export async function expire(storage, now) {
  const state = await storage.get("state");
  if (state && state.day !== day(now)) await storage.delete("state");
}

async function digest(text) {
  const bytes = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text));
  return Array.from(new Uint8Array(bytes), (b) => b.toString(16).padStart(2, "0")).join("");
}

/** The Durable Object: one instance, so the counts are exact. */
export class Limiter {
  constructor(context) {
    this.storage = context.storage;
    this.queue = Promise.resolve();
  }

  async fetch(request) {
    const { address, now } = await request.json();
    const turn = this.queue.then(() =>
      address === undefined ? expire(this.storage, now).then(() => false) : take(this.storage, address, now),
    );
    this.queue = turn.catch(() => {});
    return Response.json({ allowed: await turn });
  }
}

/** One request to the object. Without an address it only forgets the past day. */
export async function askLimiter(env, body) {
  const stub = env.LIMITER.get(env.LIMITER.idFromName("reports"));
  const response = await stub.fetch("https://limiter/take", { method: "POST", body: JSON.stringify(body) });
  return (await response.json()).allowed === true;
}
