const dollars = new Intl.NumberFormat('en-US', {
  style: 'currency',
  currency: 'USD',
});
export const money = (cents: number) => dollars.format(cents / 100);
export const count = (n: number) => n.toLocaleString('en-US');
export const timestamp = (iso: string) =>
  'Jun ' + Number(iso.slice(8, 10)) + ', ' + iso.slice(11, 16) + ' UTC';
export const scopedPath = (page: string, storeId?: string) =>
  '/demo/' + page + (storeId ? '?store=' + storeId : '');
