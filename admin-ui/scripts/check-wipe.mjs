// Drives remote wipe (ADR-0026) end to end against the local demo: request, two approvals by other people, the pretend laptop accepts, a
// person verifies. Simulated laptops only: nothing real is ever erased. Needs the demo running (docs/runbooks/local-demo.md) and
// Wipe__AllowedSerials=* on that local API. Usage: node scripts/check-wipe.mjs <out-dir>
import assert from 'node:assert/strict';
import { mkdirSync } from 'node:fs';
import { chromium } from '@playwright/test';

const out = process.argv[2] ?? 'screenshots', UI = 'http://localhost:5173'; // local only, on purpose
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'msedge' });
const problems = [];
async function signIn(user, scheme = 'light') {
  const page = await (await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: scheme })).newPage();
  page.on('pageerror', (e) => problems.push(`${user}: ${e.message}`));
  page.on('response', (r) => { if (r.url().includes('/v1/') && r.status() >= 400) problems.push(`${user}: ${r.status()} ${r.request().method()} ${r.url()}`); });
  await page.addInitScript((s) => localStorage.setItem('ds-color-scheme', s), scheme);
  await page.goto(UI);
  await page.getByRole('button', { name: 'Sign in with company SSO' }).click();
  await page.fill('input[name=username]', user);
  await page.fill('textarea[name=claims]', JSON.stringify({ amr: ['pwd', 'mfa'], aud: ['rdc-api'], email: `${user}@dev.local`, name: user }));
  await page.click('input[type=submit]');
  await page.waitForURL(`${UI}/**`);
  await page.getByLabel('Your account').waitFor();
  return page;
}
const shot = async (page, name) => { await page.waitForTimeout(500); await page.screenshot({ path: `${out}/${name}.png`, fullPage: true }); };

const op = await signIn('dev-operator');
await op.goto(`${UI}/devices?lifecycle=provisioning&presence=online`);
await op.locator('tr.ds-row-link').last().click(); // check-tracking uses the first
await op.getByRole('tab', { name: 'Lock and recovery' }).click();
const device = op.url();
await op.getByRole('button', { name: 'Request wipe…' }).click();
const dlg = op.getByRole('dialog');
const asset = (await dlg.getByRole('heading').first().innerText()).split(': ')[1];
await dlg.getByRole('combobox', { name: 'Purpose' }).click();
await op.getByRole('option', { name: /Returned laptop/ }).click();
await dlg.getByLabel('Contract clause').fill('MSA clause 9.3');
await dlg.getByLabel('Reason (recorded').fill('Returned by the customer, next rental on Monday (local check)');
await dlg.getByLabel(/Type the asset ID/).fill('WRONG-ID');
await dlg.getByRole('checkbox').check({ force: true });
const send = dlg.getByRole('button', { name: 'Request wipe' });
assert.ok(await send.isDisabled(), 'a wrong asset ID keeps the button off');
await dlg.getByLabel(/Type the asset ID/).fill(asset);
await shot(op, 'wipe-request');
await send.click();
await op.getByText('Waiting', { exact: true }).waitFor();
await op.getByRole('button', { name: 'Details' }).click();
await op.getByText('needs 2 independent approvals').waitFor();
assert.equal(await op.getByRole('button', { name: 'Approve', exact: true }).count(), 0, 'the requester cannot approve');
const command = op.url();

for (const [i, user] of ['dev-itsupport', 'dev-approver'].entries()) {
  const page = await signIn(user, i ? 'dark' : 'light');
  await page.goto(command);
  const approve = page.getByRole('button', { name: 'Approve', exact: true });
  await approve.waitFor();
  assert.ok(await approve.isDisabled(), 'approving needs the typed asset ID');
  await page.getByLabel(/Type the asset ID/).fill(asset);
  await shot(page, `wipe-approval-${i + 1}`);
  await approve.click();
  if (i === 0) await page.getByText('It waits for a second Security Approver').waitFor();
}

await op.getByText('Wipe started — not proof').waitFor({ timeout: 60_000 });
await op.goto(device);
await op.getByText('Started: not verified').waitFor();
assert.equal(await op.getByRole('button', { name: 'Verify…' }).count(), 0, 'the requester cannot verify');
const tech = await signIn('dev-itsupport');
await tech.goto(device);
await tech.getByRole('button', { name: 'Verify…' }).click();
await tech.getByLabel('Evidence reference').fill('PHOTO-0001');
await shot(tech, 'wipe-verify');
await tech.getByRole('button', { name: 'Confirm it is erased' }).click();
await tech.getByText('Erased, verified').waitFor();
await shot(tech, 'wipe-verified');
await browser.close();
assert.deepEqual(problems, []);
console.log('all checks passed');
