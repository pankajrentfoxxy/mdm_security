// Drives the tracking screens (ADR-0025) end to end against the local demo: switches on, import, export, alert channel, Lost mode
// request + second-person approval, positions, software, baseline. Needs the demo running (docs/runbooks/local-demo.md, step 5).
// Changes demo data. Usage: node scripts/check-tracking.mjs <out-dir>
import assert from 'node:assert/strict';
import { mkdirSync, readFileSync } from 'node:fs';
import { chromium } from '@playwright/test';

const out = process.argv[2] ?? 'screenshots', UI = 'http://localhost:5173';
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
const go = (page, path) => page.goto(UI + path);
const reason = (page, text) => page.getByRole('dialog').getByLabel('Reason (recorded').fill(text);

// 1. Tenant admin: switches and an alert channel.
const admin = await signIn('dev-platform-admin');
await go(admin, '/organisation');
await admin.getByRole('button', { name: 'Edit' }).first().click();
for (const name of ['Allow location in Lost mode', 'Collect the list of installed software']) {
  const s = admin.getByRole('dialog').getByRole('switch', { name });
  if (!(await s.isChecked())) await s.click({ force: true });
}
await admin.getByRole('dialog').getByRole('textbox', { name: 'Reason' }).fill('Local check of the tracking screens');
await shot(admin, 'organisation-edit');
await admin.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
await admin.getByText('Location in Lost mode: on').waitFor();
await admin.getByRole('button', { name: 'Add', exact: true }).click();
const dlg = admin.getByRole('dialog');
await dlg.getByLabel('Name').fill('IT help desk');
await dlg.getByLabel('Email address').fill('helpdesk@demo.example');
await reason(admin, 'Local check of alert delivery');
await dlg.getByRole('button', { name: 'Add', exact: true }).click();
await dlg.waitFor({ state: 'hidden' });
await admin.getByRole('button', { name: 'Send test' }).first().click();
await admin.getByText('Working').first().waitFor({ timeout: 60_000 });
await shot(admin, 'organisation');

// 2. Operator: import, export, Lost mode.
const op = await signIn('dev-operator');
await go(op, '/devices');
await op.getByRole('button', { name: 'Import' }).click();
const tag = Date.now().toString(36).toUpperCase();
const csv = (rows) => ({ name: 'devices.csv', mimeType: 'text/csv', buffer: Buffer.from('asset_id,serial_number,manufacturer,model,business_critical\n' + rows.join('\n')) });
const pick = async (f) => { const [c] = await Promise.all([op.waitForEvent('filechooser'), op.getByRole('dialog').getByLabel('CSV file').click()]); await c.setFiles(f); };
await pick(csv([`IMP-${tag}-1,SN${tag}1,Dell Inc.,Latitude 5440,no`, `IMP-${tag}-1,,Dell Inc.,Latitude 5440,maybe`]));
await reason(op, 'Local check of the bulk import');
await op.getByRole('button', { name: 'Check file' }).click();
await op.getByText('Nothing was added').waitFor();
await shot(op, 'import-errors');
await pick(csv([`IMP-${tag}-1,SN${tag}1,Dell Inc.,Latitude 5440,no`, `IMP-${tag}-2,SN${tag}2,HP,EliteBook 840 G10,yes`]));
await op.getByRole('button', { name: 'Check file' }).click();
await op.getByRole('button', { name: 'Add 2 devices' }).click();
await op.getByText('2 added.').waitFor();
await op.getByRole('button', { name: 'Done' }).click();
await op.getByRole('dialog').waitFor({ state: 'hidden' });
await op.getByRole('button', { name: 'Export' }).click();
await reason(op, 'Local check of the device export');
const [file] = await Promise.all([op.waitForEvent('download'), op.getByRole('dialog').getByRole('button', { name: 'Export' }).click()]);
const exported = readFileSync(await file.path(), 'utf8');
await op.getByRole('dialog').waitFor({ state: 'hidden' });
assert.ok(exported.includes(`IMP-${tag}-2`), 'the export contains the imported device');
assert.ok(!/latitude,|longitude/i.test(exported.split('\n')[0]), 'the export never contains positions');

// An enrolled laptop in stock needs no customer disclosure.
await go(op, '/devices?lifecycle=provisioning&presence=online');
await op.locator('tr.ds-row-link').first().click();
await op.getByRole('tab', { name: 'Lost mode' }).click();
await op.getByRole('button', { name: 'Turn on Lost mode…' }).click();
await reason(op, 'Reported lost at the airport (local check)');
await op.getByRole('dialog').getByRole('checkbox').check({ force: true });
await shot(op, 'lost-mode-request');
await op.getByRole('dialog').getByRole('button', { name: 'Turn on Lost mode' }).click();
await op.getByText('Waiting to start').waitFor();

// 3. A different person approves it.
const approver = await signIn('dev-itsupport');
await go(approver, '/commands');
await approver.locator('tr', { hasText: 'Turn on Lost mode' }).first().click();
await shot(approver, 'lost-mode-approval');
await approver.getByRole('button', { name: /^Approve/ }).first().click();
const box = approver.getByRole('dialog');
if (await box.isVisible().catch(() => false)) {
  for (const t of await box.getByRole('textbox').all()) await t.fill('Report checked (local check)');
  await box.getByRole('button', { name: /Approve/ }).click();
}

// 4. The laptop starts sharing; positions load only on request.
await op.getByText('Position received').waitFor({ timeout: 90_000 });
assert.equal(await op.getByText('Open map').count(), 0, 'positions are not loaded by just opening the page');
await op.getByRole('button', { name: 'Show positions' }).click();
await op.getByText('Open map').first().waitFor();
await shot(op, 'lost-mode-on');
await op.getByRole('button', { name: 'Turn off' }).click();
await reason(op, 'Found at the office (local check)');
await op.getByRole('dialog').getByRole('button', { name: 'Turn off Lost mode' }).click();
await op.getByText('Turned off here').first().waitFor();
await shot(op, 'lost-mode-off');

// 5. Baseline in light and dark.
await go(op, '/fleet');
await op.getByText('Meet every check').waitFor();
await shot(op, 'baseline');
const dark = await signIn('dev-operator', 'dark');
await go(dark, '/fleet');
await dark.getByText('Meet every check').waitFor();
await shot(dark, 'baseline-dark');

// 6. Software: arrives with the next regular report, up to 11 minutes after it was switched on.
await go(op, '/software');
for (let i = 0; i < 48 && !(await op.getByText('7-Zip').count()); i++) { await op.waitForTimeout(15_000); await op.reload(); await op.waitForTimeout(1000); }
await op.getByRole('button', { name: /Show the laptops with 7-Zip/ }).click();
await op.getByRole('dialog').getByText('Reported').first().waitFor();
await shot(op, 'software');
await op.getByRole('dialog').getByRole('button').nth(1).click();
await op.waitForURL('**/software');
await op.getByText('Igor Pavlov').waitFor();

await browser.close();
assert.deepEqual(problems, [], 'no page errors or refused requests');
console.log('tracking screens: all checks passed');
