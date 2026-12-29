const { test, expect, login, F } = require('./helpers');

async function groups(page) {
  await page.locator('.topnav a[href="#/settings"]').click();
  await page.locator('.tabs a[href="#/settings/groups"]').click();
  await expect(page.locator('tbody')).toContainText(F.group);
}
async function users(page) {
  await page.locator('.tabs a[href="#/settings/users"]').click();
  await expect(page.locator('.tabs a.current')).toHaveText('Пользователи');
}

// Задержка сети делает видимым требуемое поведение, а не случайную скорость API.
test('посещённая вкладка видна сразу, пока её данные обновляются в фоне', async ({ page }) => {
  await login(page); await groups(page); await users(page);
  let release;
  const gate = new Promise(r => { release = r; });
  let requested = false;
  await page.route('**/api/groups', async route => { requested = true; await gate; await route.continue().catch(() => {}); });
  try {
    await page.locator('.tabs a[href="#/settings/groups"]').click();
    await expect(page.locator('tbody')).toContainText(F.group, { timeout: 700 });
    await expect.poll(() => requested).toBe(true);
    await expect(page.locator('.loading')).toHaveCount(0);
  } finally { release(); }
});

test('новая область прав не показывает кэш предыдущей области', async ({ page }) => {
  await login(page); await groups(page); await users(page);
  await page.route('**/api/me', async route => {
    const response = await route.fetch(); const data = await response.json();
    await route.fulfill({ response, json: { ...data, cacheScope: 'changed-access-scope' } });
  });
  let release;
  const gate = new Promise(r => { release = r; });
  await page.route('**/api/groups', async route => { await gate; await route.continue().catch(() => {}); });
  try {
    await page.locator('.tabs a[href="#/settings/groups"]').click();
    await expect(page.locator('.loading')).toBeVisible();
    await expect(page.locator('tbody')).toHaveCount(0);
  } finally { release(); }
  await expect(page.locator('tbody')).toContainText(F.group);
});

test('кэш не скрывает отказ в доступе при повторной загрузке', async ({ page }) => {
  await login(page); await groups(page); await users(page);
  page.expectHttpError(403, '/api/groups');
  await page.route('**/api/groups', route => route.fulfill({ status: 403, contentType: 'application/json', body: '{}' }));
  await page.locator('.tabs a[href="#/settings/groups"]').click();
  await expect(page.locator('.empty.error')).toBeVisible();
  await expect(page.locator('tbody')).toHaveCount(0);
});

test('один потребитель может уйти, не отменяя общий запрос другого', async ({ page }) => {
  await login(page);
  let calls = 0;
  await page.route('**/api/reports/cache-probe', async route => {
    calls++; await new Promise(r => setTimeout(r, 150));
    await route.fulfill({ status: 200, json: { value: 'ready' } });
  });
  const result = await page.evaluate(async () => {
    const { api } = await import('/api.js');
    const first = new AbortController(), second = new AbortController();
    const a = api('/api/reports/cache-probe', { signal: first.signal }).catch(e => e.name);
    const b = api('/api/reports/cache-probe', { signal: second.signal });
    first.abort();
    return [await a, await b];
  });
  expect(calls).toBe(1);
  expect(result).toEqual(['AbortError', { value: 'ready' }]);
});

test('сохранение сбрасывает сохранённые списки перед следующим открытием', async ({ page }) => {
  await login(page); await groups(page); await users(page);
  let release, id;
  const gate = new Promise(r => { release = r; });
  await page.route('**/api/groups', async route => {
    if (route.request().method() === 'GET') { await gate; await route.continue().catch(() => {}); }
    else await route.continue();
  });
  const name = 'cache-mutation-' + Date.now();
  try {
    const created = await page.evaluate(async name => {
      const { api } = await import('/api.js');
      return api('/api/groups', { method: 'POST', body: { name } });
    }, name);
    id = created.id;
    await page.locator('.tabs a[href="#/settings/groups"]').click();
    await expect(page.locator('.loading')).toBeVisible();
    await expect(page.locator('tbody')).toHaveCount(0);
    release();
    await expect(page.locator('tbody')).toContainText(name);
  } finally {
    release();
    if (id) await page.request.delete('/api/groups/' + id, { headers: { 'X-Requested-With': 'XMLHttpRequest' } });
  }
});


test('временная ошибка обновления не стирает уже загруженный список', async ({ page }) => {
  await login(page); await groups(page); await users(page);
  page.expectHttpError(500, '/api/groups');
  await page.route('**/api/groups', route => route.fulfill({ status: 500, body: '' }));
  const failed = page.waitForResponse(r => r.url().endsWith('/api/groups') && r.status() === 500);
  await page.locator('.tabs a[href="#/settings/groups"]').click();
  await failed;
  await expect(page.locator('tbody')).toContainText(F.group);
  await expect(page.locator('.empty.error')).toHaveCount(0);
});

test('смена сессии в соседней вкладке исключает данные администратора', async ({ page }) => {
  await login(page);
  await page.click('.topnav a[href="#/hosts"]');
  await expect(page.locator('a.hostlink', { hasText: 'buh-01' })).toBeVisible();
  await page.click('.topnav a[href="#/"]');
  await expect(page.locator('.topnav a.current')).toHaveText('Обзор');
  const other = await page.context().newPage();
  await login(other, F.viewer.username);
  await other.close();
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  await page.route('**/api/inventory?*', async route => {
    await gate;
    await route.continue().catch(() => {});
  });
  try {
    await page.click('.topnav a[href="#/hosts"]');
    await expect(page.locator('.topnav a.current')).toHaveText('Хосты');
    await expect(page.locator('.topnav a[href="#/settings"]')).toHaveCount(0);
    await expect(page.locator('a.hostlink')).toHaveCount(0);
  } finally { release(); }
  await expect(page.locator('a.hostlink')).toHaveText(F.groupHosts);
});

for (const [section, path] of [['apps', '/api/settings/app-kinds'], ['users', '/api/users']]) {
  test(`редактируемая форма ${section} ждёт свежий ответ после возврата`, async ({ page }) => {
    await login(page);
    await page.goto('/#/settings/' + section);
    await expect(page.locator('tbody tr').first()).toBeVisible();
    await groups(page);
    let release;
    const gate = new Promise(r => { release = r; });
    await page.route(url => url.pathname === path, async route => { await gate; await route.continue().catch(() => {}); });
    try {
      await page.locator('.tabs a[href="#/settings/' + section + '"]').click();
      await expect(page.locator('.main .loading')).toBeVisible();
      await expect(page.locator('tbody')).toHaveCount(0);
    } finally { release(); }
    await expect(page.locator('tbody tr').first()).toBeVisible();
  });
}

test('переименование группы начинает редактировать свежее имя после обновления списка', async ({ page }) => {
  await login(page); await groups(page); await users(page);
  const name = F.group + ' refreshed';
  await page.route('**/api/groups', async route => {
    const response = await route.fetch(); const data = await response.json();
    await route.fulfill({ response, json: data.map(g => g.name === F.group ? { ...g, name } : g) });
  });
  await page.locator('.tabs a[href="#/settings/groups"]').click();
  const row = page.locator('tbody tr').filter({ hasText: name });
  await expect(row).toBeVisible();
  await row.getByRole('button', { name: name + ' ✎' }).click();
  const input = page.getByRole('textbox', { name: 'Название группы', exact: true });
  await expect(input).toHaveValue(name);
  await input.press('Escape');
});

test('ответ на сохранение программы сохраняет более позднюю правку', async ({ page }) => {
  await login(page);
  await page.goto('/#/settings/apps');
  await page.getByPlaceholder('имя процесса без .exe').fill('pending-edit');
  await page.getByRole('button', { name: 'Добавить процесс' }).click();
  const kind = page.locator('tbody tr', { hasText: 'pending-edit' }).locator('select');
  await expect(kind).toHaveValue('browser');
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const sent = [];
  await page.route('**/api/settings/app-kinds', async route => {
    const body = route.request().postDataJSON();
    sent.push(body.overrides['pending-edit']);
    await gate;
    await route.fulfill({ json: body });
  });
  const save = page.getByRole('button', { name: 'Сохранить', exact: true });
  try {
    await save.click();
    await expect.poll(() => sent.length).toBe(1);
    await kind.selectOption('document');
  } finally { release(); }
  await expect(save).toBeEnabled();
  await expect(page.locator('.hint.ok-text')).toHaveCount(0);
  await expect(kind).toHaveValue('document');
  await save.click();
  await expect(page.locator('.hint.ok-text')).toContainText('Сохранено');
  await expect(save).toBeDisabled();
  expect(sent).toEqual(['browser', 'document']);
});
