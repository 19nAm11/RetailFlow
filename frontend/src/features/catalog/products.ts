export const products = [
  {
    sku: 'ACC-102',
    name: 'Canvas tote',
    category: 'Accessories',
    price: '24.00',
    isActive: true,
    threshold: 15,
  },
  {
    sku: 'APP-214',
    name: 'Everyday tee',
    category: 'Apparel',
    price: '32.00',
    isActive: true,
    threshold: 20,
  },
  {
    sku: 'HOM-330',
    name: 'Studio mug',
    category: 'Home',
    price: '18.50',
    isActive: false,
    threshold: 12,
  },
] as const;
