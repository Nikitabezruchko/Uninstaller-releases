import { handleRequest } from "./handler.js";
import { removeOldReports } from "./github.js";
import { askLimiter } from "./limiter.js";

export { Limiter } from "./limiter.js";

export default {
  fetch(request, env) {
    return handleRequest(request, env, { fetch: (...args) => fetch(...args), now: () => Date.now() });
  },

  async scheduled(controller, env) {
    // Neither waits for the other: a failure of one does not skip the other.
    const results = await Promise.allSettled([
      askLimiter(env, { now: Date.now() }),
      removeOldReports(env, { fetch: (...args) => fetch(...args), now: () => Date.now() }),
    ]);
    if (results.some((r) => r.status === "rejected")) throw new Error("Scheduled cleanup failed");
  },
};
