// Кэш одной вкладки браузера: сериализованные данные, предел памяти и времени.
// Внешнее состояние форм не может изменить сохранённый ответ.
export function createRequestCache({ maxEntries = 64, maxBytes = 4 * 1024 * 1024, maxItemBytes = 512 * 1024, now = Date.now } = {}) {
  const entries = new Map();
  let bytes = 0, generation = 0;
  const remove = key => { const v = entries.get(key); if (v) { bytes -= v.bytes; entries.delete(key); } };
  const read = key => {
    const v = entries.get(key);
    if (!v) return null;
    if (v.until <= now()) { remove(key); return null; }
    entries.delete(key); entries.set(key, v);
    return v;
  };
  return {
    get generation() { return generation; },
    get size() { return entries.size; },
    get bytes() { return bytes; },
    get(key) { const v = read(key); return v ? JSON.parse(v.text) : null; },
    fresh(key) { const v = read(key); return !!v && v.freshUntil > now(); },
    set(key, data, { maxAge = 300000, freshFor = 15000, expectedGeneration = generation } = {}) {
      if (expectedGeneration !== generation) return false;
      const text = JSON.stringify(data);
      if (text === undefined) return false;
      const size = new TextEncoder().encode(text).byteLength;
      if (size > maxItemBytes || size > maxBytes) { remove(key); return false; }
      remove(key);
      while (entries.size && (entries.size >= maxEntries || bytes + size > maxBytes)) remove(entries.keys().next().value);
      entries.set(key, { text, bytes: size, until: now() + maxAge, freshUntil: now() + freshFor });
      bytes += size;
      return true;
    },
    clear() { entries.clear(); bytes = 0; generation++; },
  };
}
