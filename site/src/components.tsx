// Small components shared by the pages.

/** "+16" in green, "−16" in red, "±0" in grey. */
export function RatingChange({ change }: { change: number }) {
  const kind = change > 0 ? 'up' : change < 0 ? 'down' : 'same'
  const text = change > 0 ? `+${change}` : change < 0 ? `−${-change}` : '±0'
  return <span className={`change ${kind}`}>{text}</span>
}

export function Status({ text }: { text: string }) {
  return <p className="status">{text}</p>
}
