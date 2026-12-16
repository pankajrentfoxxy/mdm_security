// Drives one laptop's whole life against the local demo: set up, assign, Vendor Lock, allow wipe, request, two approvals by other people, the
// pretend laptop accepts, a person verifies (ADR-0026). Simulated laptops only: nothing real is ever erased. Needs the demo running
// (docs/runbooks/local-demo.md) and Wipe__ConsolePermits=true on that local API. Usage: node scripts/check-wipe.mjs <out-dir>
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
  page.on('response', (r) => { if (r.url().includes('/v1/') && r.status() >= 400 && !(r.status() === 404 && r.url().endsWith('/decommission'))) problems.push(`${user}: ${r.status()} ${r.request().method()} ${r.url()}`); });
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

const tech = await signIn('dev-itsupport');
const op = await signIn('dev-operator');
const pick = async (page, dlg, label, option) => {
  await dlg.getByRole('combobox', { name: label }).click();
  await page.getByRole('option', { name: option }).first().click();
};

// Set up: test message, then sign-off. The last row, because check-tracking uses the first device.
await tech.goto(`${UI}/enrollment`);
const ready = tech.locator('tbody tr').filter({ has: tech.getByRole('button', { name: 'Send test notice' }) }).last();
await ready.waitFor();
const asset = (await ready.locator('td').first().innerText()).trim();
const row = tech.locator('tbody tr').filter({ hasText: asset });
await row.getByRole('button', { name: 'Send test notice' }).click();
await row.getByText('OK (signed ack)').waitFor({ timeout: 60_000 });
await row.getByRole('button', { name: 'Sign off QC' }).click();
await tech.getByLabel(/QC notes/).fill('Screen, keyboard and charger checked');
await tech.getByRole('button', { name: 'Record sign-off' }).click();
await row.getByText(/QC passed/).waitFor();

// The customer agreement allows management and lock.
await tech.goto(`${UI}/policies`);
const flags = tech.locator('tr').filter({ has: tech.getByRole('button', { name: 'Change', exact: true }) }).first();
const customer = (await flags.locator('td').first().innerText()).trim();
await flags.getByRole('button', { name: 'Change', exact: true }).click();
for (const name of [/disclosed to the customer/, 'Notices allowed', 'Lock allowed']) await tech.getByRole('dialog').getByLabel(name).check({ force: true });
await tech.getByRole('dialog').getByLabel(/^Reason/).fill('Signed agreement, clause 7.2 (local check)');
await tech.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
await tech.getByRole('dialog').waitFor({ state: 'hidden' });

// Assign.
await op.goto(`${UI}/devices?lifecycle=qc_passed`);
await op.locator('tr.ds-row-link').filter({ hasText: asset }).click();
await op.getByRole('tab', { name: 'Lifecycle' }).click();
const base = op.url().replace(/\/lifecycle$/, '');
await op.getByRole('button', { name: 'Assign to a customer…' }).click();
let dlg = op.getByRole('dialog');
await pick(op, dlg, 'Customer', customer);
await pick(op, dlg, 'Active contract', /.+/);
await dlg.getByLabel(/^Reason/).fill('Handed over to the customer (local check)');
await shot(op, 'assign');
await dlg.getByRole('button', { name: 'Assign', exact: true }).click();
await op.getByRole('button', { name: 'Record return' }).waitFor();

// Lock.
const device = `${base}/lock`;
await op.goto(device);
await op.getByRole('button', { name: 'Request Vendor Lock…' }).first().click();
dlg = op.getByRole('dialog');
await pick(op, dlg, /Reason category/, 'stolen');
await dlg.getByLabel(/^Reason \(recorded/).fill('Reported stolen by the customer (local check)');
await dlg.getByRole('checkbox').first().check({ force: true });
await dlg.getByRole('button', { name: 'Request lock' }).click();
await dlg.getByRole('button', { name: 'Close', exact: true }).last().click();
await tech.goto(`${UI}/commands`);
await tech.locator('tr').filter({ hasText: asset }).filter({ hasText: 'Vendor Lock' }).first().click();
await tech.getByRole('button', { name: 'Approve', exact: true }).click();
await tech.getByText('Executed (signed result received)').first().waitFor({ timeout: 60_000 });
await op.reload();
await op.getByText('active', { exact: true }).waitFor();

// Wipe is off until a Security Approver allows this laptop.
await op.getByText('Wipe is off for this laptop').waitFor();
assert.equal(await op.getByRole('button', { name: 'Request wipe…' }).count(), 0, 'no wipe before it is allowed');
assert.equal(await op.getByRole('button', { name: 'Allow wipe…' }).count(), 0, 'the requester cannot allow it');
await tech.goto(device);
await tech.getByRole('button', { name: 'Allow wipe…' }).click();
dlg = tech.getByRole('dialog');
await dlg.getByLabel(/^Reason/).fill('Spare laptop in the test lab (local check)');
await dlg.getByLabel(/Type the asset ID/).fill('WRONG-ID');
assert.ok(await dlg.getByRole('button', { name: 'Allow wipe' }).isDisabled(), 'a wrong asset ID keeps the button off');
await dlg.getByLabel(/Type the asset ID/).fill(asset);
await shot(tech, 'wipe-allow');
await dlg.getByRole('button', { name: 'Allow wipe' }).click();
await tech.getByText('Wipe is allowed for this laptop').waitFor();
await shot(tech, 'wipe-allowed');

await op.reload();
await op.getByRole('button', { name: 'Request wipe…' }).click();
dlg = op.getByRole('dialog');
await pick(op, dlg, 'Purpose', 'The customer asked for it');
await dlg.getByLabel('Reference of their written request').fill('E-mail of 16 December');
await dlg.getByLabel('Reason (recorded').fill('The customer asked in writing to erase it (local check)');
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
await tech.goto(device);
await tech.getByRole('button', { name: 'Verify…' }).click();
await tech.getByLabel('Evidence reference').fill('PHOTO-0001');
await shot(tech, 'wipe-verify');
await tech.getByRole('button', { name: 'Confirm it is erased' }).click();
await tech.getByText('Erased, verified').waitFor();
await shot(tech, 'wipe-verified');

// Start again: return, reset, and a new token for the same laptop.
await op.goto(`${base}/lifecycle`);
for (const name of ['Record return', 'Start reimage']) {
  await op.getByRole('button', { name }).click();
  await op.getByRole('dialog').getByRole('textbox').fill('Setting it up again (local check)');
  await op.getByRole('dialog').getByRole('button').last().click();
  await op.getByRole('dialog').waitFor({ state: 'hidden' });
}
for (let i = 0; i < 2; i++) { // the second time: the first token was lost
  await tech.goto(`${UI}/enrollment`);
  await tech.getByRole('combobox', { name: /Generate an enrollment token/ }).fill(asset);
  await tech.getByRole('option', { name: new RegExp(asset) }).click();
  await tech.getByText('Enrollment token (shown once').waitFor();
}
await browser.close();
assert.deepEqual(problems, []);
console.log('all checks passed');
