import type { Schemas } from './api/client';

/** ADR-0023: one product, two customer types. Wording changes; rules, roles and safeguards do not. */
export type Terms = { customer: string; customers: string; contract: string; onRental: string; inStock: string; assetId: string };

const VENDOR: Terms = { customer: 'customer', customers: 'customers', contract: 'contract', onRental: 'With customer', inStock: 'In stock', assetId: 'Asset ID' };
const BUSINESS: Terms = { customer: 'employee', customers: 'employees', contract: 'assignment', onRental: 'Assigned', inStock: 'Available', assetId: 'Asset tag' };

export const termsFor = (me?: Schemas['MeDto']) => (me?.tenant?.customer_type === 'business' ? BUSINESS : VENDOR);

/** Lifecycle states in plain words. */
export function lifecycleLabel(state: string, t: Terms) {
  const map: Record<string, string> = {
    in_stock: t.inStock, provisioning: 'Setting up', qc_passed: 'Ready to hand over', dispatched: t.onRental, returned: 'Returned',
    reimaging: 'Being reset', decommissioned: 'Retired',
  };
  return map[state] ?? state.replaceAll('_', ' ');
}
