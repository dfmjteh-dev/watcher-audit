const fs = require('fs');
const path = require('path');
const { test, expect } = require('@playwright/test');
const source = fs.readFileSync(path.join(__dirname, '../../../src/Watcher.Server/wwwroot/request-cache.js'), 'utf8');
const moduleUrl = 'data:text/javascript;base64,' + Buffer.from(source).toString('base64');

test('кэш ограничивает память, срок жизни и не отдаёт изменяемый общий объект', async () => {
  const { createRequestCache } = await import(moduleUrl);
  let now = 0;
  const c = createRequestCache({ maxEntries: 2, maxBytes: 80, maxItemBytes: 40, now: () => now });
  c.set('a', { n: 1 }, { freshFor: 10, maxAge: 20 });
  c.get('a').n = 9;
  expect(c.get('a')).toEqual({ n: 1 });
  now = 11;
  expect(c.fresh('a')).toBe(false);
  expect(c.get('a')).toEqual({ n: 1 });
  c.set('b', 2); c.set('c', 3);
  expect(c.size).toBe(2); expect(c.get('a')).toBeNull();
  expect(c.set('large', 'x'.repeat(100))).toBe(false);
  expect(c.bytes).toBeLessThanOrEqual(80);
  c.set('expires', 4, { maxAge: 1 }); now += 2;
  expect(c.get('expires')).toBeNull();
});

test('старый запрос не возвращает данные в кэш после сброса сессии или изменения', async () => {
  const { createRequestCache } = await import(moduleUrl);
  const c = createRequestCache();
  const generation = c.generation;
  c.set('old', [1]); c.clear();
  expect(c.set('late', [2], { expectedGeneration: generation })).toBe(false);
  expect(c.get('old')).toBeNull(); expect(c.get('late')).toBeNull();
  expect(c.set('new', [3], { expectedGeneration: c.generation })).toBe(true);
});
