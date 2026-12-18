export function usdAmount(cents: bigint) {
  const absolute = cents < 0n ? -cents : cents;
  const dollars = (absolute / 100n).toLocaleString('en-US');
  const fraction = String(absolute % 100n).padStart(2, '0');
  return `${cents < 0n ? '-' : ''}$${dollars}.${fraction}`;
}
