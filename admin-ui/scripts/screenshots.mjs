// Visual QA: signs in through the dev OIDC and screenshots the main pages in light and dark (Edge via Playwright).
// Needs the local stack and demo data running (docs/runbooks/local-demo.md). Usage: npm run screenshots -- <out-dir> [user]
import { mkdirSync } from 'node:fs';
import { chromium } from '@playwright/test';
const out = process.argv[2] ?? 'screenshots', user = process.argv[3] ?? 'dev-operator';
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'msedge' });
for (const scheme of ['light', 'dark']) {
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: scheme });
  const page = await ctx.newPage();
  await page.addInitScript((s) => localStorage.setItem('ds-color-scheme', s), scheme);
  await page.goto('http://localhost:5173/');
  if (scheme === 'light') await page.screenshot({ path: `${out}/signin-${scheme}.png` });
  await page.getByRole('button', { name: 'Sign in with company SSO' }).click();
  await page.fill('input[name=username]', user);
  await page.fill('textarea[name=claims]', JSON.stringify({ amr: ['pwd', 'mfa'], aud: ['rdc-api'], email: `${user}@dev.local`, name: user }));
  await page.click('input[type=submit]');
  await page.waitForURL('http://localhost:5173/**');
  await page.waitForTimeout(2500);
  const pages = scheme === 'light' ? ['/', '/devices', '/alerts', '/commands', '/enrollment', '/fleet', '/recovery', '/policies', '/integrations', '/organisation', '/audit', '/users'] : ['/', '/devices'];
  for (const p of pages) {
    await page.goto('http://localhost:5173' + p); await page.waitForTimeout(1800);
    await page.screenshot({ path: `${out}/${scheme}${p === '/' ? '-home' : p.replaceAll('/', '-')}.png`, fullPage: true });
  }
  await page.goto('http://localhost:5173/devices'); await page.waitForTimeout(1500);
  await page.locator('tr.ds-row-link').first().click(); await page.waitForTimeout(2000);
  const url = page.url();
  for (const t of scheme === 'light' ? ['', '/security', '/lock', '/hardware', '/activity', '/lifecycle'] : ['']) {
    await page.goto(url + t); await page.waitForTimeout(1800);
    await page.screenshot({ path: `${out}/${scheme}-device${t.replace('/', '-')}.png`, fullPage: true });
  }
  const errs = []; page.on('pageerror', (e) => errs.push(e.message));
  if (errs.length) console.log('page errors', errs);
  await ctx.close();
}
await browser.close();
console.log('done');
