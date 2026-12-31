import type { CollectionItem } from '../types'

const STALE_AFTER_DAYS = 7
const DAY = 86_400_000

/** "2026/12/30" as a local day; NaN when there is no date. */
const day = (d?: string | null) => (d ? new Date(`${d.replaceAll('/', '-')}T00:00:00`).getTime() : NaN)

const label = (t: number) =>
  new Date(t).toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' })

/**
 * How old the market prices on screen are.
 *
 * A source can stop updating while still answering every request, and the totals
 * look exactly as they did. It happened for eleven weeks before anyone noticed.
 */
export function PriceDate({ items }: { items: CollectionItem[] }) {
  const dates = items.filter((i) => i.marketPrice != null).map((i) => day(i.pricesUpdatedAt))
  const known = dates.filter((t) => !Number.isNaN(t))
  if (known.length === 0) return null

  const newest = known.reduce((a, b) => Math.max(a, b))
  const stale = Date.now() - newest > STALE_AFTER_DAYS * DAY
  const behind = known.filter((t) => newest - t > STALE_AFTER_DAYS * DAY).length

  return (
    <p className={`text-xs ${stale ? 'text-gold' : 'text-mute'}`} role={stale ? 'alert' : undefined}>
      {stale ? `⚠ Prices have not updated since ${label(newest)}` : `Prices as of ${label(newest)}`}
      {behind > 0 && ` · ${behind.toLocaleString()} ${behind === 1 ? 'card has' : 'cards have'} older prices`}
    </p>
  )
}
