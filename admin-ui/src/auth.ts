import { UserManager, WebStorageStateStore } from 'oidc-client-ts';

/** Company SSO is offered only where an IdP is configured (dev uses the local mock); staging uses built-in accounts. */
export const ssoEnabled = !!import.meta.env.VITE_OIDC_AUTHORITY || import.meta.env.DEV;

// OIDC authorization code + PKCE (oidc-client-ts default). MFA is enforced by the IdP and checked by the API.
export const userManager = new UserManager({
  authority: import.meta.env.VITE_OIDC_AUTHORITY ?? 'http://localhost:8081/default',
  client_id: import.meta.env.VITE_OIDC_CLIENT_ID ?? 'rdc-admin-ui',
  redirect_uri: `${window.location.origin}/callback`,
  post_logout_redirect_uri: window.location.origin,
  scope: import.meta.env.VITE_OIDC_SCOPE ?? 'openid profile email',
  // Session storage: tokens do not outlive the browser tab.
  userStore: new WebStorageStateStore({ store: window.sessionStorage }),
  automaticSilentRenew: false,
});

/** Built-in account session (password + TOTP, ADR-0017): our own token, also tab-scoped. */
const BUILT_IN = 'ds.builtin';
type BuiltIn = { token: string; expiresAt: string };
const builtIn = (): BuiltIn | null => {
  const b = JSON.parse(sessionStorage.getItem(BUILT_IN) ?? 'null') as BuiltIn | null;
  return b && new Date(b.expiresAt) > new Date() ? b : null;
};
export const isBuiltInSession = () => !!builtIn();
export const setBuiltInSession = (token: string, expiresAt: string) => sessionStorage.setItem(BUILT_IN, JSON.stringify({ token, expiresAt }));

export async function accessToken(): Promise<string | null> {
  const b = builtIn();
  if (b) return b.token;
  const u = await userManager.getUser();
  return u && !u.expired ? u.access_token : null;
}

/** Support grant the platform user is acting under (tenant switcher). Null = platform console. */
const GRANT = 'ds.grant';
export const activeGrant = () => sessionStorage.getItem(GRANT);
export const switchTenant = (grantId: string | null) => {
  if (grantId) sessionStorage.setItem(GRANT, grantId);
  else sessionStorage.removeItem(GRANT);
  window.location.assign('/');
};

export const login = () => userManager.signinRedirect({ state: window.location.pathname });
export const logout = () => {
  sessionStorage.removeItem(GRANT);
  if (sessionStorage.getItem(BUILT_IN)) {
    sessionStorage.removeItem(BUILT_IN);
    window.location.assign('/');
    return Promise.resolve();
  }
  return userManager.signoutRedirect().catch(() => userManager.removeUser().then(() => window.location.assign('/')));
};

/** Step-up: force a fresh interactive sign-in (with MFA) so the token's auth_time is recent. Built-in accounts sign in again. */
export const stepUp = () => {
  if (sessionStorage.getItem(BUILT_IN)) return logout();
  return userManager.signinRedirect({ prompt: 'login', max_age: 0, state: window.location.pathname });
};

/** Idle timeout: 30 minutes without input signs the user out. Absolute 8 h limit is enforced by the API. */
export function startIdleTimer(minutes = 30) {
  let timer = 0;
  const reset = () => {
    window.clearTimeout(timer);
    timer = window.setTimeout(() => void logout(), minutes * 60_000);
  };
  for (const e of ['mousedown', 'keydown', 'touchstart', 'scroll']) window.addEventListener(e, reset, { passive: true });
  reset();
}
