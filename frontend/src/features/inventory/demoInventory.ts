import { products } from '@/features/catalog/products';
import { stores } from '@/features/stores/storeScope';
import type { StoreScope } from '@/features/stores/storeScope';

type StoreId = Exclude<StoreScope, 'all'>;
const stock = {
  'brooklyn-central': {
    'ACC-102': [46, 9],
    'APP-214': [65, 8],
    'HOM-330': [19, 10],
  },
  'manhattan-west': {
    'ACC-102': [39, 12],
    'APP-214': [29, 5],
    'HOM-330': [14, 3],
  },
  'queens-north': {
    'ACC-102': [40, 4],
    'APP-214': [18, 4],
    'HOM-330': [31, 5],
  },
  'jersey-city': { 'ACC-102': [20, 7], 'APP-214': [42, 9], 'HOM-330': [18, 2] },
} satisfies Record<
  StoreId,
  Record<(typeof products)[number]['sku'], [number, number]>
>;

export function getDemoInventory(scope: StoreScope, search: string) {
  const term = search.toLowerCase();
  const matches = products.filter(
    ({ sku, name }) =>
      sku.toLowerCase().includes(term) || name.toLowerCase().includes(term),
  );
  return stores
    .filter((store) => scope === 'all' || store.id === scope)
    .flatMap((store) =>
      matches.map((product) => {
        const [onHand, reserved] = stock[store.id][product.sku];
        const available = onHand - reserved;
        return {
          storeId: store.id,
          storeName: store.name,
          productId: product.sku,
          name: product.name,
          sku: product.sku,
          onHand,
          reserved,
          available,
          reorderThreshold: product.threshold,
          isLowStock: available <= product.threshold,
        };
      }),
    );
}
