// Only host-selected model metadata crosses the bootstrap capability.
export function parseSessionConfig(bytes) {
  if (!bytes?.length || bytes.length > 16384) throw new Error("Host session configuration exceeds its bound.");
  const settings = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(bytes));
  if (!settings || typeof settings !== "object" || Array.isArray(settings) ||
      Object.keys(settings).length !== 1 || typeof settings.model !== "string" ||
      !settings.model.trim() || settings.model.length > 256 || /[\x00-\x1f\x7f]/.test(settings.model))
    throw new Error("Invalid host-selected guest model.");
  // A single canonical JSON field also excludes duplicate model keys, which
  // JSON.parse by itself would silently accept. Host emits this exact shape.
  const canonical = JSON.stringify({ model: settings.model });
  if (new TextDecoder("utf-8", { fatal: true }).decode(bytes) !== canonical)
    throw new Error("Noncanonical host session configuration.");
  return settings;
}
