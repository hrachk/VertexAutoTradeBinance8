/* Vertex AutoTrade — minimal PWA service worker (Blazor Server)
 * Caches static assets only. Live trading still needs network + SignalR.
 */
const CACHE = 'vertex-static-v2';
const PRECACHE = [
  '/',
  '/favicon.png',
  '/images/vertexailogo.png',
  '/css/site.css',
  '/manifest.webmanifest'
];

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE).then((c) => c.addAll(PRECACHE).catch(() => {})).then(() => self.skipWaiting())
  );
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k)))
    ).then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (event) => {
  const req = event.request;
  if (req.method !== 'GET') return;

  const url = new URL(req.url);
  // Never cache Blazor Server / hubs / API
  if (url.pathname.startsWith('/_blazor') ||
      url.pathname.startsWith('/hubs') ||
      url.pathname.startsWith('/api') ||
      url.pathname.includes('blazor.server.js')) {
    return;
  }

  // Network first: a new build must reach the browser at once. The cache only helps while offline.
  if (url.origin !== location.origin) return;
  event.respondWith(
    fetch(req).then((res) => {
      if (res.ok && /\.(css|js|png|svg|ico|woff2?|webmanifest)$/.test(url.pathname)) {
        const copy = res.clone();
        caches.open(CACHE).then((c) => c.put(req, copy)).catch(() => {});
      }
      return res;
    }).catch(() => caches.match(req).then((hit) => hit || Response.error()))
  );
});
