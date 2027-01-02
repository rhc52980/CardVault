import { useState, type FormEvent } from 'react'
import { createPortal } from 'react-dom'
import { api } from '../api'
import type { SetCard, SetWantsResult } from '../types'
import { Modal } from './Modal'

const field =
  'w-20 rounded-lg border border-edge bg-abyss px-3 py-2 text-sm text-bright outline-none focus:border-arc focus:ring-1 focus:ring-arc disabled:opacity-40'

const quiet =
  'rounded-lg border border-edge px-4 py-2 text-sm text-mute transition hover:text-bright disabled:opacity-40'

const cardCount = (n: number) => `${n} ${n === 1 ? 'card' : 'cards'}`

/** "Add missing to Wanted" on a set page: the button, its options, and undo. */
export function WantMissing({
  setId,
  cards,
  printedTotal,
  master,
  onChanged,
}: {
  setId: string
  cards: SetCard[]
  printedTotal: number
  master: boolean
  onChanged: () => void
}) {
  const [open, setOpen] = useState(false)
  const [secrets, setSecrets] = useState(master)
  const [useTarget, setUseTarget] = useState(true)
  const [percent, setPercent] = useState('20')
  const [minPrice, setMinPrice] = useState('1')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [added, setAdded] = useState<SetWantsResult | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  const missing = cards.filter((c) => c.ownedQuantity === 0)
  const notWanted = missing.filter((c) => !c.wanted)
  const isSecret = (c: SetCard) => printedTotal > 0 && c.numberSort > printedTotal
  const hasSecrets = notWanted.some(isSecret)
  const chosen = notWanted.filter((c) => secrets || !isSecret(c))

  const pct = Number(percent)
  const min = Number(minPrice)
  const pctBad = useTarget && (!Number.isInteger(pct) || pct < 1 || pct > 90)
  const minBad = useTarget && (minPrice.trim() === '' || !Number.isFinite(min) || min < 0)
  const withTarget = useTarget
    ? chosen.filter(
        (c) =>
          c.marketPrice != null && c.marketPrice >= min && c.marketPrice * (100 - pct) >= 1,
      ).length
    : 0

  async function add(e: FormEvent) {
    e.preventDefault()
    if (busy || pctBad || minBad || chosen.length === 0) return
    setBusy(true)
    setError(null)
    try {
      const result = await api.addMissingToWants(setId, {
        includeSecrets: secrets,
        percentBelow: useTarget ? pct : null,
        minPrice: useTarget ? min : 0,
      })
      setAdded(result)
      setNotice(null)
      setOpen(false)
      onChanged()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not add those cards')
    } finally {
      setBusy(false)
    }
  }

  async function undo() {
    if (!added) return
    setBusy(true)
    try {
      const { removed } = await api.removeWants(added.ids)
      setNotice(`Took ${cardCount(removed)} off Wanted again.`)
      setAdded(null)
      onChanged()
    } catch (err) {
      setNotice(err instanceof Error ? err.message : 'Could not undo that')
    } finally {
      setBusy(false)
    }
  }

  if (missing.length === 0) return null

  return (
    <div className="mt-3 flex flex-wrap items-center gap-3">
      <button
        type="button"
        disabled={notWanted.length === 0}
        onClick={() => {
          setSecrets(master)
          setError(null)
          setOpen(true)
        }}
        className={quiet}
      >
        Add missing to Wanted
      </button>

      <p role="status" className="text-sm text-mute">
        {added ? (
          <>
            <span className="text-mint">
              Added {cardCount(added.added)} to Wanted, {added.withTarget} with a target price.
            </span>{' '}
            <button type="button" onClick={undo} disabled={busy} className="text-arc underline">
              Undo
            </button>
          </>
        ) : (
          (notice ?? (notWanted.length === 0 ? 'Every missing card is on Wanted.' : null))
        )}
      </p>

      {/* The panel this sits in has a backdrop filter, which would trap a fixed
          dialog inside it, so the dialog is rendered on the page itself. */}
      {open &&
        createPortal(
          <Modal onClose={() => setOpen(false)}>
            <form onSubmit={add} className="space-y-3 p-5">
              <h3 className="font-semibold text-bright">Add missing cards to Wanted</h3>

              {hasSecrets && (
                <label className="flex items-start gap-2 text-sm text-mute">
                  <input
                    type="checkbox"
                    checked={secrets}
                    onChange={(e) => setSecrets(e.target.checked)}
                    className="mt-0.5 h-4 w-4 accent-[color:var(--color-arc)]"
                  />
                  <span>Include secret rares (numbered above {printedTotal})</span>
                </label>
              )}

              <label className="flex items-start gap-2 text-sm text-mute">
                <input
                  type="checkbox"
                  checked={useTarget}
                  onChange={(e) => setUseTarget(e.target.checked)}
                  className="mt-0.5 h-4 w-4 accent-[color:var(--color-arc)]"
                />
                <span>Set target prices, so price alerts can tell me when to buy</span>
              </label>

              <div className="ml-6 space-y-2 text-sm text-mute">
                <div className="flex flex-wrap items-center gap-2">
                  <input
                    id="want-percent"
                    type="number"
                    min="1"
                    max="90"
                    inputMode="numeric"
                    value={percent}
                    disabled={!useTarget}
                    onChange={(e) => setPercent(e.target.value)}
                    className={field}
                  />
                  <label htmlFor="want-percent">% below today's price</label>
                </div>
                {pctBad && <p className="text-rose">Enter a whole number from 1 to 90.</p>}
                <div className="flex flex-wrap items-center gap-2">
                  <label htmlFor="want-min">Only on cards worth at least $</label>
                  <input
                    id="want-min"
                    type="number"
                    min="0"
                    step="0.5"
                    inputMode="decimal"
                    value={minPrice}
                    disabled={!useTarget}
                    onChange={(e) => setMinPrice(e.target.value)}
                    className={field}
                  />
                </div>
                {minBad && <p className="text-rose">Enter zero or more.</p>}
              </div>

              <p className="text-sm text-bright">
                {chosen.length === 0
                  ? 'No cards to add with these choices.'
                  : `${cardCount(chosen.length)}, ${pctBad || minBad ? 0 : withTarget} with a target price.`}
              </p>
              <p className="text-xs text-mute">
                Cards you own or already want are left as they are.
              </p>

              {error && <p className="text-sm text-rose">{error}</p>}

              <div className="flex justify-end gap-2">
                <button type="button" onClick={() => setOpen(false)} className={quiet}>
                  Cancel
                </button>
                <button
                  type="submit"
                  disabled={busy || pctBad || minBad || chosen.length === 0}
                  className="rounded-lg bg-arc px-4 py-2 text-sm font-medium text-white transition hover:brightness-110 disabled:opacity-40"
                >
                  {busy ? 'Adding…' : `Add ${cardCount(chosen.length)}`}
                </button>
              </div>
            </form>
          </Modal>,
          document.body,
        )}
    </div>
  )
}
