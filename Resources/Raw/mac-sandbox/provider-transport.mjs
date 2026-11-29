import net from "node:net";

const socketPath = "/run/codebadger/provider.sock";
const maxRequest = 4 * 1024 * 1024;
const maxResponse = 1024 * 1024;

// Guest-only Unix socket. A future native guest agent forwards this fixed
// socket to vsock; no TCP provider listener or network adapter is required.
export function createProviderTransport(connect = () => net.createConnection({ path: socketPath })) {
  let closed = false;
  let busy = false;
  let active;
  let quota = 0;
  async function complete(body, signal) {
    signal?.throwIfAborted();
    if (closed || busy || ++quota > 100) throw new Error("Provider transport unavailable or quota exceeded.");
    const bytes = Buffer.from(JSON.stringify({ operation: "complete", body: { ...body, stream: false } }));
    if (!bytes.length || bytes.length > maxRequest) throw new Error("Provider request exceeds its bound.");
    busy = true;
    try {
      return await new Promise((resolve, reject) => {
        const socket = connect();
        active = socket;
        let received = Buffer.alloc(0);
        let settled = false;
        const timer = setTimeout(() => fail("Provider response timed out."), 660000);
        const abort = () => fail("Provider request canceled.");
        const cleanup = () => { clearTimeout(timer); signal?.removeEventListener("abort", abort); active = undefined; };
        const fail = (message) => {
          if (settled) return;
          settled = true;
          cleanup();
          socket.destroy();
          reject(new Error(message));
        };
        signal?.addEventListener("abort", abort, { once: true });
        if (signal?.aborted) return abort();
        socket.once("connect", () => {
          const header = Buffer.alloc(4);
          header.writeUInt32LE(bytes.length);
          socket.end(Buffer.concat([header, bytes]));
        });
        socket.on("error", () => fail("Provider IPC failed."));
        socket.on("data", (chunk) => {
          if (received.length + chunk.length > maxResponse + 4) return fail("Provider response exceeds its bound.");
          received = Buffer.concat([received, chunk]);
          if (received.length >= 4) {
            const length = received.readUInt32LE();
            if (length < 1 || length > maxResponse || received.length > length + 4) fail("Invalid provider response frame.");
          }
        });
        // Require clean EOF, not merely a complete prefix with trailing data.
        socket.on("end", () => {
          if (settled) return;
          if (received.length < 4 || received.readUInt32LE() + 4 !== received.length) return fail("Truncated provider response.");
          try {
            const reply = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(received.subarray(4)));
            if (!reply || Object.keys(reply).length !== 1 || !reply.response || typeof reply.response !== "object" || Array.isArray(reply.response))
              return fail("Invalid provider reply.");
            settled = true;
            cleanup();
            socket.destroy();
            resolve(reply.response);
          } catch { fail("Invalid provider JSON."); }
        });
        socket.on("close", () => { if (!settled) fail("Provider IPC closed unexpectedly."); });
      });
    } finally { busy = false; }
  }
  return { complete, close() { closed = true; active?.destroy(); } };
}

export function completionResponse(completion, streaming) {
  if (!Array.isArray(completion?.choices) || completion.choices.length < 1) throw new Error("Invalid provider completion.");
  if (!streaming) return Response.json(completion);
  const common = { id: completion.id, object: "chat.completion.chunk", created: completion.created, model: completion.model };
  const chunks = [
    { ...common, choices: completion.choices.map(c => ({ index: c.index, delta: c.message, finish_reason: null })) },
    { ...common, choices: completion.choices.map(c => ({ index: c.index, delta: {}, finish_reason: c.finish_reason })), usage: completion.usage },
  ];
  return new Response(chunks.map(c => `data: ${JSON.stringify(c)}\n\n`).join("") + "data: [DONE]\n\n",
    { headers: { "content-type": "text/event-stream" } });
}

export function brokerFetch(transport) {
  return async (input, init) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    if (url.origin !== "https://codebadger.invalid" || url.pathname !== "/v1/chat/completions" || url.search || url.hash || request.method !== "POST")
      throw new Error("Direct network requests are disabled in the Mac VM.");
    // Byte-bound the body before parsing; clone/json alone is unbounded.
    const reader = request.body?.getReader();
    if (!reader) throw new Error("Provider body required.");
    let chunks = [], total = 0;
    try {
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        if ((total += value.length) > maxRequest) throw new Error("Provider request exceeds its bound.");
        chunks.push(value);
      }
    } finally { await reader.cancel(); }
    const body = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(Buffer.concat(chunks)));
    return completionResponse(await transport.complete(body, request.signal), body.stream === true);
  };
}
