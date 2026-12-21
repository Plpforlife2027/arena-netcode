// Turning numbers and times into text, shared by the pages.

/** Kills per death, as players are used to seeing it. */
export function kd(kills: number, deaths: number): string {
  return (deaths === 0 ? kills : kills / deaths).toFixed(2)
}

/** "3 min ago", "yesterday"... relative to `now` (passed in so tests are stable). */
export function timeAgo(iso: string, now: Date = new Date()): string {
  const seconds = Math.max(0, (now.getTime() - new Date(iso).getTime()) / 1000)
  if (seconds < 60) return 'just now'
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min ago`
  const hours = Math.floor(minutes / 60)
  if (hours < 24) return `${hours} h ago`
  const days = Math.floor(hours / 24)
  return days === 1 ? 'yesterday' : `${days} days ago`
}

/** "3:00" from two times. */
export function duration(startIso: string, endIso: string): string {
  const seconds = Math.round((new Date(endIso).getTime() - new Date(startIso).getTime()) / 1000)
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`
}
