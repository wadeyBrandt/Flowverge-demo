/* Flowverge service worker  (v2)
   - Makes the site installable on phones and computers.
   - Pages always come from the network, so people see the latest version.
   - If there is no connection, a friendly offline page is shown.
   - API calls and sign-in are never cached or touched.
   - NEW: shows push alerts and opens Flowverge when one is tapped. */
const CACHE = 'flowverge-shell-v2';
const OFFLINE_URL = '/offline.html';
const PRECACHE = [OFFLINE_URL, '/icons/icon-192.png', '/icons/icon-512.png', '/icons/apple-touch-icon.png', '/icons/badge-96.png'];

self.addEventListener('install', (event) => {
  event.waitUntil(caches.open(CACHE).then((c) => c.addAll(PRECACHE)).then(() => self.skipWaiting()));
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((k) => k.startsWith('flowverge-') && k !== CACHE).map((k) => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (event) => {
  const req = event.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  if (url.pathname.startsWith('/api/')) return;           // live data: never cached

  if (req.mode === 'navigate') {
    event.respondWith(fetch(req).catch(() => caches.match(OFFLINE_URL)));
    return;
  }
  if (url.pathname.startsWith('/icons/')) {
    event.respondWith(caches.match(req).then((hit) => hit || fetch(req)));
  }
});

/* ---------- push alerts ---------- */
self.addEventListener('push', (event) => {
  let data = {};
  try {
    data = event.data ? event.data.json() : {};
  } catch (e) {
    data = { title: 'Flowverge', body: event.data ? event.data.text() : '' };
  }
  const title = String(data.title || 'Flowverge').slice(0, 120);
  const options = {
    body: String(data.body || '').slice(0, 220),
    icon: '/icons/icon-192.png',
    badge: '/icons/badge-96.png',
    tag: data.tag ? String(data.tag).slice(0, 100) : 'flowverge',   // one alert per event, so they do not replace each other
    data: { url: typeof data.url === 'string' ? data.url : '/' }
  };
  event.waitUntil(self.registration.showNotification(title, options));
});

self.addEventListener('notificationclick', (event) => {
  event.notification.close();
  let target = self.location.origin + '/';
  try {
    const wanted = new URL((event.notification.data && event.notification.data.url) || '/', self.location.origin);
    if (wanted.origin === self.location.origin) target = wanted.href;   // only ever open our own site
  } catch (e) { /* keep the home page */ }

  event.waitUntil(
    self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then((list) => {
      for (const client of list) {
        if (client.url.indexOf(self.location.origin) === 0 && 'focus' in client) return client.focus();
      }
      return self.clients.openWindow(target);
    })
  );
});
