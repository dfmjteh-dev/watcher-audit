import { prefetchApi } from './api.js';
import { startOfDay } from './format.js';

// Только обычные списки: просмотр записей/аудита и управляющие команды не предзагружаются.
export function prefetchPage(hash) {
  const path = hash.replace(/^#\/?/, '').split('?')[0];
  const since = encodeURIComponent(startOfDay(new Date()).toISOString());
  const urls = {
    '': ['/api/overview?prepared=true&since=' + since],
    hosts: ['/api/inventory?prepared=true&since=' + since, '/api/groups'],
    settings: ['/api/groups'],
    'settings/groups': ['/api/groups'],
    'settings/users': ['/api/groups'],
    'settings/apps': ['/api/settings/app-kinds/seen?limit=50&q='],
    'settings/updates': ['/api/agent-packages'],
    'settings/storage': ['/api/overview?prepared=true'],
  }[path] || [];
  for (const url of urls) prefetchApi(url);
}
