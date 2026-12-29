import { useState, useEffect, useRef } from './lib.js';
import { t, ts } from './i18n.js';
import { createRequestCache } from './request-cache.js';

export class HttpError extends Error {
  constructor(status, body) {
    super(`HTTP ${status}`);
    this.status = status;
    this.body = body;
  }
}

const responseCache = createRequestCache();
const reads = new Map();
let cacheScope = '';

function cacheKey(url) {
  const u = new URL(url, location.origin);
  if (!cacheScope || u.origin !== location.origin) return null;
  const path = u.pathname;
  const exact = ['/api/groups', '/api/overview', '/api/inventory', '/api/host-names',
    '/api/agent-packages', '/api/terminal-sessions', '/api/settings/app-kinds/seen'];
  if (!exact.includes(path) && !path.startsWith('/api/reports/')) return null;
  u.searchParams.sort();
  return cacheScope + '|' + path + u.search;
}

export function clearApiCache(auth = false) {
  responseCache.clear();
  if (auth) cacheScope = '';
  for (const r of reads.values()) r.controller.abort();
  reads.clear();
}

export function setApiSession(me) {
  const scope = JSON.stringify([me.username, me.role, me.version, me.cacheScope, me.canExport, me.canManagePhones]);
  if (scope !== cacheScope) { clearApiCache(); cacheScope = scope; }
}

export function cachedApiData(url) {
  const key = url && cacheKey(url);
  return key ? responseCache.get(key) : null;
}

// Конфиги с паролями, токены, служебные команды и тела записей сюда не входят.
export function prefetchApi(url) {
  const key = cacheKey(url);
  if (!key || responseCache.fresh(key)) return;
  api(url).catch(() => {});
}

async function fetchApi(url, { method, body, signal }) {
  const headers = { 'X-Requested-With': 'XMLHttpRequest' };
  const opts = { method, headers, signal };
  // Для multipart браузер сам задаёт Content-Type с границей частей.
  if (body instanceof FormData) opts.body = body;
  else if (body !== undefined) { headers['Content-Type'] = 'application/json'; opts.body = JSON.stringify(body); }
  const r = await fetch(url, opts);
  if (r.status === 401 || r.status === 403) {
    clearApiCache(true);
    if (r.status === 401) location.href = '/login.html' + location.hash;
    throw new HttpError(r.status, null);
  }
  const text = await r.text();
  let data = null;
  if (text) { try { data = JSON.parse(text); } catch { data = text; } }
  if (!r.ok) throw new HttpError(r.status, data);
  if (method !== 'GET') clearApiCache(url === '/api/logout' || url === '/api/login');
  return data;
}

// Общий запрос живёт, пока он нужен хотя бы одному потребителю.
// Уход со страницы отменяет только её ожидание, не загрузку другой вкладки/подсказки.
export function api(url, { method = 'GET', body, signal, fresh = false } = {}) {
  if (fresh) return fetchApi(url, { method, body, signal });
  const key = method === 'GET' && cacheKey(url);
  if (!key) return fetchApi(url, { method, body, signal });
  if (signal?.aborted) return Promise.reject(new DOMException('Aborted', 'AbortError'));
  let entry = reads.get(key);
  if (!entry) {
    const controller = new AbortController(), generation = responseCache.generation;
    entry = { controller, users: new Set(), done: false };
    entry.promise = fetchApi(url, { method, body, signal: controller.signal }).then(data => {
      responseCache.set(key, data, { expectedGeneration: generation });
      return data;
    }).finally(() => { entry.done = true; if (reads.get(key) === entry) reads.delete(key); });
    reads.set(key, entry);
  }
  const token = {};
  entry.users.add(token);
  return new Promise((resolve, reject) => {
    let released = false;
    const release = () => {
      if (released) return;
      released = true; signal?.removeEventListener('abort', abort); entry.users.delete(token);
      if (!entry.users.size && !entry.done) {
        if (reads.get(key) === entry) reads.delete(key);
        entry.controller.abort();
      }
    };
    const abort = () => { release(); reject(new DOMException('Aborted', 'AbortError')); };
    signal?.addEventListener('abort', abort, { once: true });
    entry.promise.then(data => { if (!released) { release(); resolve(data === null ? null : JSON.parse(JSON.stringify(data))); } }, error => { if (!released) { release(); reject(error); } });
  });
}

// Загрузка для вьюхи: перезапрашивает при смене url или reloadKey. url = null —
// ничего не грузить (например, ждём другой запрос).
//
// 0.13: refreshMs — автообновление: тот же url раз в refreshMs, пока вкладка
// браузера видна (и сразу, когда её снова открыли). Фоновый запрос не стирает
// уже показанное: ни «Загрузка…», ни ошибка одного неудачного опроса — данные
// остаются прежними до следующего. Не для страниц с формами (затрёт ввод) и не
// для списков записей: каждый их запрос пишется в журнал доступа (C3).
export function useApi(url, reloadKey = 0, refreshMs = 0) {
  const initial = () => ({ url, data: cachedApiData(url), error: null, loading: true });
  const [state, setState] = useState(initial);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    if (!refreshMs || url === null) return;
    const bump = () => { if (document.visibilityState === 'visible') setTick(t => t + 1); };
    const timer = setInterval(bump, refreshMs);
    document.addEventListener('visibilitychange', bump);
    return () => { clearInterval(timer); document.removeEventListener('visibilitychange', bump); };
  }, [url, refreshMs]);
  useEffect(() => {
    if (url === null) return;
    let cancelled = false;
    const controller = new AbortController();
    setState(s => s.url === url ? { ...s, loading: true } : initial());
    api(url, { signal: controller.signal }).then(
      data => { if (!cancelled) setState({ url, data, error: null, loading: false }); },
      error => {
        if (!cancelled) setState(s => {
          const denied = error instanceof HttpError && [401, 403, 404].includes(error.status);
          return !denied && s.url === url && s.data !== null
            ? { ...s, error: null, loading: false }
            : { url, data: null, error, loading: false };
        });
      },
    );
    return () => { cancelled = true; controller.abort(); };
  }, [url, reloadKey, tick]);
  // При смене фильтра прежние данные не выдаются за результат нового URL.
  return state.url === url ? state : initial();
}

// Интервалы автообновления (0.13): списки и состояние хостов — 30 с, обзор — по
// замеру загрузки сервера (15 с).
export const REFRESH = { overview: 15_000, hosts: 30_000, slow: 60_000 };

export function errorText(error) {
  if (error instanceof HttpError && error.status === 403) return t('Нет доступа: раздел недоступен для вашей роли');
  // Сервер объяснил, что не так, — показываем его сообщение (на языке интерфейса).
  const msg = error instanceof HttpError && error.body && typeof error.body === 'object' ? (error.body.error || error.body.message) : null;
  if (error instanceof HttpError && typeof msg === 'string' && msg) return t('Ошибка сервера ({0})', error.status) + ': ' + ts(msg);
  if (error instanceof HttpError) return t('Ошибка сервера ({0})', error.status);
  return t('Сервер недоступен');
}

// Порции со стабильным серверным курсором; устаревшие ответы не дописываются.
export function useCursorApi(url, reloadKey = 0) {
  const initial = () => { const cached = cachedApiData(url); return { url, data: cached?.items ?? null, next: cached?.nextCursor ?? null, error: null, loading: true }; };
  const [state, setState] = useState(initial);
  const active = useRef(null);
  useEffect(() => {
    const request = { controller: new AbortController(), busy: true, next: null };
    active.current = request;
    setState(initial());
    api(url, { signal: request.controller.signal }).then(page => {
      if (active.current !== request) return;
      request.busy = false; request.next = page.nextCursor;
      setState({ url, data: page.items, next: page.nextCursor, error: null, loading: false });
    }, error => {
      if (active.current !== request) return;
      request.busy = false;
      setState({ url, data: null, next: null, error, loading: false });
    });
    return () => { if (active.current === request) active.current = null; request.controller.abort(); };
  }, [url, reloadKey]);
  const loadMore = async () => {
    const request = active.current;
    if (!request || request.busy || !request.next) return;
    request.busy = true;
    setState(s => ({ ...s, loading: true, error: null }));
    try {
      const page = await api(url + '&cursor=' + encodeURIComponent(request.next), { signal: request.controller.signal });
      if (active.current !== request) return;
      request.next = page.nextCursor;
      setState(s => ({ url, data: [...s.data, ...page.items], next: page.nextCursor, error: null, loading: false }));
    } catch (error) {
      if (active.current === request) setState(s => ({ ...s, error, loading: false }));
    } finally { request.busy = false; }
  };
  return { ...(state.url === url ? state : initial()), loadMore };
}
