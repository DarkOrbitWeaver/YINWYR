import { expect, it, vi } from "vitest";
import { encodeCbor } from "../src/cbor.ts";
import witness from "../witness/src/index.ts";

it("limits witness work before the upstream lookup and fails closed when the limiter is unavailable", async () => {
  const upstream = vi.spyOn(globalThis, "fetch")
    .mockResolvedValueOnce(new Response(null, { status: 404 }))
    .mockRejectedValueOnce(new DOMException("Timed out", "TimeoutError"));
  const limit = vi.fn()
    .mockResolvedValueOnce({ success: true })
    .mockResolvedValueOnce({ success: false })
    .mockResolvedValueOnce({ success: true })
    .mockRejectedValueOnce(new Error("Limiter unavailable"));
  const env = { YINWYR_WITNESS_BURST: { limit }, YINWYR_MAIN_ORIGIN: "https://directory.test" };
  const request = (ip) => witness.fetch(new Request("https://witness.test/v1/witness/head", {
    method: "POST",
    headers: { "Content-Type": "application/cbor", ...(ip ? { "CF-Connecting-IP": ip } : {}) },
    body: encodeCbor(new Map([[1, new Uint8Array(32)], [2, new Uint8Array(48)], [3, new Uint8Array(16)]])),
  }), env);
  try {
    expect((await request("192.0.2.1")).status).toBe(404);
    const blocked = await request("192.0.2.1");
    expect(blocked.status).toBe(429);
    expect(blocked.headers.get("Retry-After")).toBe("10");
    expect((await request("192.0.2.2")).status).toBe(503);
    expect((await request("192.0.2.2")).status).toBe(503);
    expect((await request(null)).status).toBe(503);
    expect(limit.mock.calls.map(([value]) => value.key)).toEqual(
      ["192.0.2.1", "192.0.2.1", "192.0.2.2", "192.0.2.2"]);
    expect(upstream).toHaveBeenCalledTimes(2);
  } finally {
    upstream.mockRestore();
  }
});
