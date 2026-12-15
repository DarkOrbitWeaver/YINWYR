export class DurableObject<TEnv = unknown> {
  protected ctx: DurableObjectState;
  protected env: TEnv;

  constructor(ctx: DurableObjectState, env: TEnv) {
    this.ctx = ctx;
    this.env = env;
  }

  fetch(_request: Request): Response | Promise<Response> {
    return new Response("Not implemented", { status: 501 });
  }

  alarm(): void | Promise<void> {}
  webSocketMessage(_ws: WebSocket, _message: string | ArrayBuffer): void | Promise<void> {}
}
