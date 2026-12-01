const maxFrame = 65536;
const maxPromptBytes = 32000;

// Fixed guest control protocol. No repository paths, provider keys, model
// switches, arbitrary API routes or shell commands are accepted by this layer.
export function validateCommand(command) {
  if (!command || typeof command !== "object" || Array.isArray(command) ||
      !Number.isSafeInteger(command.id) || command.id < 1 || command.id > 1000000)
    throw new Error("Invalid guest control command.");
  const fields = Object.keys(command).sort().join(",");
  if (command.operation === "prompt") {
    if (fields !== "id,operation,text" || typeof command.text !== "string" || !command.text.trim() ||
        Buffer.byteLength(command.text) > maxPromptBytes || command.text.includes("\0"))
      throw new Error("Invalid guest prompt command.");
  } else if (!["interrupt", "stop"].includes(command.operation) || fields !== "id,operation") {
    throw new Error("Unsupported guest control operation.");
  }
  return command;
}

export async function* readCommands(input) {
  let buffered = Buffer.alloc(0);
  let frames = 0;
  // Consume large chunks in bounded slices; do not concatenate unbounded input
  // or assume a single read corresponds to exactly one command frame.
  for await (const chunk of input) {
    let offset = 0;
    while (offset < chunk.length) {
      const amount = Math.min(chunk.length - offset, maxFrame + 4 - buffered.length);
      if (amount <= 0) throw new Error("Guest control frame exceeds its bound.");
      buffered = Buffer.concat([buffered, chunk.subarray(offset, offset + amount)]);
      offset += amount;
      while (buffered.length >= 4) {
        const length = buffered.readUInt32LE();
        if (!length || length > maxFrame) throw new Error("Invalid guest control frame size.");
        if (buffered.length < length + 4) break;
        if (++frames > 1000) throw new Error("Guest control command quota exceeded.");
        const text = new TextDecoder("utf-8", { fatal: true }).decode(buffered.subarray(4, length + 4));
        const command = validateCommand(JSON.parse(text));
        buffered = buffered.subarray(length + 4);
        yield command;
      }
    }
  }
  if (buffered.length) throw new Error("Truncated guest control frame.");
}

export function frameEvent(event) {
  const content = Buffer.from(JSON.stringify(event));
  if (!content.length || content.length > maxFrame) throw new Error("Guest event exceeds its bound.");
  const header = Buffer.alloc(4);
  header.writeUInt32LE(content.length);
  return Buffer.concat([header, content]);
}

export function createSessionController({ host, sessionID, emit, close, turnTimeoutMs = 15 * 60 * 1000 }) {
  let state = "ready";
  let lastID = 0;
  let turn;
  let promptCount = 0;
  let deadline;
  let closed = false;
  let failed = false;
  let stopTask;
  const pendingEvents = new Set();
  let eventFailure;
  const publish = (event) => {
    if (pendingEvents.size >= 128) return Promise.reject(new Error("Guest event queue exceeds its bound."));
    const task = Promise.resolve().then(() => emit(event));
    pendingEvents.add(task);
    task.then(() => pendingEvents.delete(task), error => { pendingEvents.delete(task); failed = true; eventFailure = error; });
    return task;
  };
  const closeOnce = async () => {
    if (!closed) { closed = true; await close(); }
  };
  const stop = () => {
    if (stopTask) return stopTask;
    state = "stopping";
    stopTask = (async () => {
      clearTimeout(deadline);
      if (turn) {
        await host.sessions.interrupt({ sessionID, resume: false });
        await turn;
        await host.sessions.wait({ sessionID });
      }
      await closeOnce();
      if (eventFailure) throw eventFailure;
      // Closed SDK/router is only a guest-writer milestone, NOT VM termination.
      // Host lifecycle must still stop VM before it publishes a review.
      state = "stopped";
      await publish({ event: "sdk-closed" });
      await Promise.all([...pendingEvents]);
    })();
    return stopTask;
  };
  const finishTurn = async (id, text) => {
    try {
      await host.sessions.prompt({ sessionID, text });
      await host.sessions.wait({ sessionID });
      const messages = await host.sessions.context({ sessionID });
      // At most the most recent completed assistant's bounded text. No arbitrary
      // tool arguments/results, filesystem paths or provider error body forwarded.
      const assistant = [...messages].reverse().find(message => message.type === "assistant" && message.time?.completed);
      let content = "";
      for (const part of assistant?.content ?? []) {
        if (part.type !== "text") continue;
        const text = String(part.text);
        if (Buffer.byteLength(content) + Buffer.byteLength(text) + 1 > maxPromptBytes)
          throw new Error("Assistant output exceeds control bound.");
        content += (content ? "\n" : "") + text;
      }
      if (Buffer.byteLength(content) > maxPromptBytes) throw new Error("Assistant output exceeds control bound.");
      if (state === "busy") await publish({ event: "text", id, text: content });
    } catch {
      if (state !== "stopping" && state !== "interrupting") {
        failed = true;
        await publish({ event: "failed", id, reason: "Guest turn failed; stop the sandbox." });
      }
    } finally {
      clearTimeout(deadline);
      if (state === "busy") {
        state = failed ? "failed" : "ready";
        await publish({ event: failed ? "failed-state" : "idle", id });
      }
    }
  };
  return {
    get state() { return state; },
    async start() { await publish({ event: "ready" }); },
    async command(raw) {
      const command = validateCommand(raw);
      if (command.id <= lastID || state === "stopping" || state === "stopped") throw new Error("Replayed command or closed session.");
      lastID = command.id;
      if (command.operation === "stop") { await stop(); return; }
      if (failed || state === "failed") throw new Error("Guest session failed; only stop is permitted.");
      if (command.operation === "interrupt") {
        if (state === "busy") {
          state = "interrupting";
          await host.sessions.interrupt({ sessionID, resume: false });
          await turn;
          await host.sessions.wait({ sessionID });
          clearTimeout(deadline);
          state = "ready";
        }
        await publish({ event: "interrupted", id: command.id });
        return;
      }
      if (state !== "ready" || ++promptCount > 100) throw new Error("Guest busy or prompt quota exceeded.");
      state = "busy";
      await publish({ event: "busy", id: command.id });
      // Run in the background so another framed command can interrupt the turn.
      // The owner observes completion and always joins it during shutdown.
      turn = finishTurn(command.id, command.text);
      turn.catch(() => { failed = true; });
      deadline = setTimeout(() => {
        failed = true;
        stop().catch(() => {});
      }, turnTimeoutMs);
    },
    async disconnect() {
      // EOF is fail-closed shutdown, not permission to leave the SDK running.
      await stop();
    },
  };
}

export async function runSessionControl({ host, sessionID, input, output, close }) {
  let queue = Promise.resolve();
  const controller = createSessionController({ host, sessionID, close, emit(event) {
    const bytes = frameEvent(event);
    queue = queue.then(() => new Promise((resolve, reject) => output.write(bytes, error => error ? reject(error) : resolve())));
    return queue;
  } });
  try {
    await controller.start();
    for await (const command of readCommands(input)) {
      await controller.command(command);
      if (controller.state === "stopped") break;
    }
  } finally {
    await controller.disconnect();
    await queue;
  }
}
