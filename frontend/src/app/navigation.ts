import {
  BarChart3,
  Boxes,
  LayoutDashboard,
  Package,
  ShoppingBag,
  Store,
} from 'lucide-react';

export const navigation = [
  { path: '/', label: 'Overview', icon: LayoutDashboard },
  { path: '/stores', label: 'Stores', icon: Store },
  { path: '/products', label: 'Products', icon: Package },
  { path: '/inventory', label: 'Inventory', icon: Boxes },
  { path: '/orders', label: 'Orders', icon: ShoppingBag },
  { path: '/analytics', label: 'Analytics', icon: BarChart3 },
] as const;
