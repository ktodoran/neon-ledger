// The ledger keeps a UTC calendar: a payment's effective date and a settlement
// run's date are calendar dates such as "2026-11-28", and a day turns at
// midnight UTC. The console uses the same day, not the visitor's local one.

export function todayUtc(now = new Date()) {
  return now.toISOString().slice(0, 10);
}

/** "2026-11-28" as "Nov 28". Read as UTC, so the day never shifts with the time zone. */
export function formatDay(date) {
  return new Date(`${date}T00:00:00Z`).toLocaleDateString('en-US', {
    month: 'short',
    day: 'numeric',
    timeZone: 'UTC',
  });
}
