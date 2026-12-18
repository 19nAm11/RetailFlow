type DateErrors = { from?: string; through?: string };

function utcDay(value: string) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value) || value.startsWith('0000'))
    return undefined;
  const date = new Date(`${value}T00:00:00Z`);
  return Number.isFinite(date.valueOf()) &&
    date.toISOString().slice(0, 10) === value
    ? date
    : undefined;
}

export function utcDateRange(
  from: string,
  through: string,
):
  | { fromInclusive?: string; beforeExclusive?: string }
  | { errors: DateErrors } {
  const start = from ? utcDay(from) : undefined;
  const end = through ? utcDay(through) : undefined;
  const errors: DateErrors = {};
  if (from && !start) errors.from = 'Enter a valid start date.';
  if (through && !end) errors.through = 'Enter a valid end date.';
  else if (through === '9999-12-31')
    errors.through = 'Enter an end date before December 31, 9999.';
  else if (start && end && end < start)
    errors.through = 'Choose an end date on or after the start date.';
  if (errors.from || errors.through) return { errors };
  // The API uses an exclusive upper bound. Include the selected final UTC day.
  end?.setUTCDate(end.getUTCDate() + 1);
  return {
    fromInclusive: start?.toISOString(),
    beforeExclusive: end?.toISOString(),
  };
}
