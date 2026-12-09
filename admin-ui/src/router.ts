import { useSyncExternalStore } from 'react';

// ponytail: a 20-line history router; reach for a router library only when we need nested layouts or loaders.
const listeners = new Set<() => void>();
const notify = () => listeners.forEach((l) => l());
window.addEventListener('popstate', notify);

export function navigate(path: string) {
  if (path === window.location.pathname + window.location.search) return;
  window.history.pushState({}, '', path);
  window.scrollTo(0, 0);
  notify();
}

const subscribe = (l: () => void) => { listeners.add(l); return () => listeners.delete(l); };
const snapshot = () => window.location.pathname + window.location.search;

/** Current path split into segments, plus its query string: "/devices/abc/security?x=1" → { parts: ['devices','abc','security'], query }. */
export function useRoute() {
  const href = useSyncExternalStore(subscribe, snapshot);
  const url = new URL(href, window.location.origin);
  return { parts: url.pathname.split('/').filter(Boolean), query: url.searchParams, path: url.pathname };
}
