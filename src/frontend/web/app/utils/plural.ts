/**
 * A count with its noun in the right number: `1 ticket`, `3 tickets`, `0 tickets` (never "ticket(s)"). `plural`
 * defaults to the noun plus "s"; pass it for irregular nouns (`countLabel(n, 'entry', 'entries')`).
 */
export function countLabel(count: number, singular: string, plural = `${singular}s`): string {
  return `${count} ${count === 1 ? singular : plural}`
}
