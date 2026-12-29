const { test, expect, login, F } = require('./helpers');

test('Windows — наследование, предупреждения и смена режима оператором', async ({ page }) => {
  await login(page);
  const api = page.request;
  const post = async (url, data, headers = {}) => {
    const response = await api.post(url, { data, headers: { 'X-Requested-With': 'XMLHttpRequest', ...headers } });
    expect(response.ok(), url).toBeTruthy();
    return response.json();
  };
  const host = 'activity-test';
  const { id } = await post('/api/groups', { name: 'activity-test' });
  const { token } = await post('/api/agents/enroll-tokens', { name: host, ttlHours: 1, groupId: id });
  const capabilities = { host, capturePolicyVersion: 1, windowsActivityVersion: 1 };
  const { secret } = await post('/api/enroll', { ...capabilities, token, kind: 'video' });
  const beat = data => post('/api/heartbeat', { ...capabilities, ...data }, { Authorization: 'Bearer ' + secret });
  const confirm = async mode => {
    const { configHash, capturePolicy } = await beat({});
    expect(capturePolicy.mode).toBe(mode);
    await beat({ configHash, captures: [{ user: 'test', configHash, captureMode: mode,
      at: new Date().toISOString(), policyRevision: capturePolicy.revision, recording: false }] });
  };
  await confirm('video');
  await login(page, F.operator.username);
  await page.goto('/#/settings/groups/' + id + '/config');
  const mode = page.locator('select[name=captureMode]');
  const detail = page.locator('select[name=activity]');
  const save = async path => {
    const response = page.waitForResponse(r => r.url().endsWith(path) && r.request().method() === 'PUT');
    await page.locator('form:has(select[name=captureMode]) button[type=submit]').click();
    expect((await response).status()).toBe(200);
  };
  await expect(page.locator('.config-status')).toContainText('Можно назначить');
  await mode.selectOption('activity');
  await detail.selectOption('off');
  await expect(page.locator('form .warn-text')).toContainText('Сбор окон отключён');
  await expect(page.locator('form .hint').first()).toContainText('останутся в очереди');
  await detail.selectOption('process');
  await save('/api/groups/' + id + '/config');
  await confirm('activity');
  await page.goto('/#/hosts/' + host + '/config');
  await expect(mode).toHaveValue('');
  await expect(page.locator('.config-status')).toContainText('Режим экрана activity, источник — группа');
  await expect(page.locator('.config-status')).toContainText('ревизия подтверждена');
  await mode.selectOption('video');
  const entry = (await (await api.get('/api/inventory')).json()).find(h => h.name === host);
  await save('/api/fleet/' + entry.id + '/config');
  await confirm('video');
  await page.reload();
  await expect(mode).toHaveValue('video');
  await expect(page.locator('.config-status')).toContainText('источник — хост');
});

test('Наблюдатель не может менять режим экрана', async ({ page }) => {
  await login(page, F.viewer.username);
  const result = await page.request.put('/api/fleet/1/config', {
    headers: { 'X-Requested-With': 'XMLHttpRequest' }, data: { config: { captureMode: 'activity' } },
  });
  expect(result.status()).toBe(403);
});

test('Детализация сайта и давность ввода в пакете, источниках и CSV', async ({page}) => {
  await login(page);
  const api = page.request;
  const host = 'activity-details';
  const post = async (path, data, secret) => {
    const headers = { 'X-Requested-With': 'XMLHttpRequest' };
    if (secret) headers.Authorization = 'Bearer ' + secret;
    const resp = await api.post(path, {data, headers});
    expect(resp.status(), path).toBe(200);
    return resp.json();
  };
  const group = await post('/api/groups', {name:host});
  await page.goto('/#/settings/groups/'+group.id+'/config');
  await page.locator('select[name=captureMode]').selectOption('activity');
  await page.locator('select[name=activity]').selectOption('full');
  await expect(page.locator('select[name=siteDetail] option[value=category]')).toHaveCount(0);
  await page.locator('select[name=siteDetail]').selectOption('path');
  await page.locator('select[name=inputCounters]').selectOption('true');
  await page.locator('select[name=inputSummary]').selectOption('true');
  const saved = page.waitForResponse(r => r.url().endsWith('/api/groups/'+group.id+'/config') && r.request().method()==='PUT');
  await page.locator('form:has(select[name=captureMode]) button[type=submit]').click();
  expect((await saved).status()).toBe(200);
  const {token} = await post('/api/agents/enroll-tokens',{name:host,ttlHours:1,groupId:group.id});
  const caps = {host,capturePolicyVersion:1,windowsActivityVersion:1};
  const {secret} = await post('/api/enroll',{...caps,token,kind:'video'});
  const {capturePolicy,config} = await post('/api/heartbeat',caps,secret);
  expect(config).toMatchObject({siteDetail:'path',inputSummary:true,inputCounters:true});
  const startUtc = new Date(Date.now()-120000).toISOString();
  const endUtc = new Date(Date.parse(startUtc)+45000).toISOString();
  await post('/api/activity',{version:1,batchId:require('crypto').randomUUID(),sessionId:'desktop',user:'demo',
    policyRevision:capturePolicy.revision,startUtc,endUtc,counters:{mouseClicks:37,keyPresses:82,mouseMoveMs:1300},input:{recentMs:18000,idleMs:26000,unknownMs:1000},
    intervals:[{process:'chrome',site:'docs.google.com',page:'/document/d/{id}/edit',startUtc,endUtc}]},secret);
  await page.goto('/#/reports?t=source&kind=windows&host='+host+'&from='+startUtc.slice(0,10)+'&to='+endUtc.slice(0,10));
  await expect(page.getByText('/document/d/{id}/edit',{exact:true})).toBeVisible();
  await page.getByRole('link',{name:'Ввод в сеансе'}).click();
  await expect(page.getByRole('cell',{name:'26',exact:true})).toBeVisible();
  await expect(page.getByRole('cell',{name:'37',exact:true})).toBeVisible();
  const download=page.waitForEvent('download');
  await page.getByRole('button',{name:'CSV страницы'}).click();
  const csv=require('fs').readFileSync(await (await download).path(),'utf8');
  expect(csv).toContain(';18;26;1;37;82;1.3');
  expect(csv).not.toContain('chrome');
  const later = new Date(Date.parse(endUtc)+10000).toISOString();
  await post('/api/activity',{version:1,batchId:require('crypto').randomUUID(),sessionId:'desktop',user:'demo',
    policyRevision:capturePolicy.revision,startUtc:endUtc,endUtc:later,
    intervals:[{process:'chrome',site:'portal.example',page:'/crm/orders',startUtc:endUtc,endUtc:later}]},secret);
  await page.goto('/#/reports?t=subjects&host='+host+'&from='+startUtc.slice(0,10)+'&to='+later.slice(0,10));
  await page.reload();
  const domain = page.locator('details').filter({has:page.locator('summary',{hasText:'portal.example'})});
  await expect(domain.locator('summary')).toBeVisible();
  await expect(domain.getByText('/crm/orders')).toBeHidden();
  await domain.locator('summary').click();
  await expect(domain.getByText('/crm/orders')).toBeVisible();
  await expect(domain.getByText('10 с',{exact:true})).toBeVisible();
  const paths=page.waitForEvent('download');
  await page.getByRole('button',{name:'CSV путей'}).click();
  expect(require('fs').readFileSync(await (await paths).path(),'utf8')).toContain('portal.example;/crm/orders;10.000');
  await login(page,F.viewer.username);
  expect((await api.get('/api/reports/source?kind=input&host='+host+'&from='+startUtc.slice(0,10)+'&to='+endUtc.slice(0,10))).status()).toBe(403);
});
