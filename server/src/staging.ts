import api from "./index.js";
import type { Env } from "./types.js";

export { InboxMailbox, IntroductionMailbox, HistoryArchive, AttachmentStore } from "./index.js";

interface StagingEnv extends Env {
  YINWYR_STAGING_ACCESS_KEY?: string;
}

// An outer test-environment gate, not a substitute for device authentication.
export default {
  scheduled: api.scheduled,

  async fetch(request: Request, env: StagingEnv): Promise<Response> {
    const secret = env.YINWYR_STAGING_ACCESS_KEY;
    const supplied = request.headers.get("X-Yinwyr-Staging");
    if (!secret || !/^[0-9a-f]{64}$/.test(secret) || !supplied || !/^[0-9a-f]{64}$/.test(supplied))
      return denied();
    const encoder = new TextEncoder();
    const expected = await crypto.subtle.digest("SHA-256", encoder.encode(secret));
    const actual = await crypto.subtle.digest("SHA-256", encoder.encode(supplied));
    if (!crypto.subtle.timingSafeEqual(expected, actual)) return denied();
    const headers = new Headers(request.headers);
    headers.delete("X-Yinwyr-Staging");
    return api.fetch(new Request(request, { headers }), env);
  },
};

function denied(): Response {
  return new Response(null, { status: 404, headers: { "Cache-Control": "no-store" } });
}
