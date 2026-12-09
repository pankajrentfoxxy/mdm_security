import { UserManager, WebStorageStateStore } from 'oidc-client-ts';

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

export async function accessToken(): Promise<string | null> {
  const u = await userManager.getUser();
  return u && !u.expired ? u.access_token : null;
}

export const login = () => userManager.signinRedirect({ state: window.location.pathname });
export const logout = () => userManager.signoutRedirect().catch(() => userManager.removeUser().then(() => window.location.assign('/')));

/** Step-up: force a fresh interactive sign-in (with MFA) so the token's auth_time is recent. */
export const stepUp = () => userManager.signinRedirect({ prompt: 'login', max_age: 0, state: window.location.pathname });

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
