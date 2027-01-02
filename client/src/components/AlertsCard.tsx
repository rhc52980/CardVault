import { useEffect, useState, type FormEvent } from 'react'
import { api } from '../api'
import type { AlertStatus } from '../types'

const field =
  'rounded-lg border border-edge bg-abyss px-3 py-2 text-sm text-bright outline-none focus:border-arc focus:ring-1 focus:ring-arc'

const quiet =
  'rounded-lg border border-edge px-4 py-2 text-sm text-mute transition hover:text-bright disabled:opacity-40'

type Message = { kind: 'ok' | 'error'; text: string }

export function AlertsCard() {
  const [status, setStatus] = useState<AlertStatus | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [url, setUrl] = useState('')
  const [wants, setWants] = useState(true)
  const [moves, setMoves] = useState(true)
  const [minAmount, setMinAmount] = useState('2')
  const [busy, setBusy] = useState<'save' | 'test' | 'remove' | null>(null)
  const [message, setMessage] = useState<Message | null>(null)

  function show(next: AlertStatus) {
    setStatus(next)
    setWants(next.wants)
    setMoves(next.moves)
    setMinAmount(String(next.minAmount))
  }

  useEffect(() => {
    api
      .alerts()
      .then(show)
      .catch((e) => setLoadError(e instanceof Error ? e.message : 'Could not load price alerts'))
  }, [])

  async function run(what: 'save' | 'test' | 'remove', work: () => Promise<AlertStatus>, done: string) {
    setBusy(what)
    setMessage(null)
    try {
      const next = await work()
      // A test changes nothing, so leave any unsaved ticks and numbers alone.
      if (what === 'test') setStatus(next)
      else show(next)
      if (what === 'save') setUrl('')
      setMessage({ kind: 'ok', text: done })
    } catch (e) {
      setMessage({ kind: 'error', text: e instanceof Error ? e.message : 'That did not work' })
    } finally {
      setBusy(null)
    }
  }

  const amount = Number(minAmount)
  const amountBad = minAmount.trim() === '' || !Number.isFinite(amount) || amount < 0
  const configured = status?.configured ?? false
  const canSave = !busy && !amountBad && (configured || url.trim() !== '')

  function save(e: FormEvent) {
    e.preventDefault()
    if (!canSave) return
    void run(
      'save',
      () => api.saveAlerts({ url: url.trim() || null, wants, moves, minAmount: amount }),
      configured ? 'Saved.' : 'Saved. Send a test to check it arrives.',
    )
  }

  return (
    <section className="panel rounded-xl p-4">
      <h2 className="font-medium text-bright">Price alerts</h2>
      <p className="mt-1 text-sm text-mute">
        A message on Discord or ntfy after the daily price update, when there's something new.
        Each collection has its own.
      </p>

      {loadError ? (
        <p className="mt-3 text-sm text-rose">{loadError}</p>
      ) : !status ? (
        <div className="skeleton mt-3 h-40 rounded-lg" />
      ) : (
        <form onSubmit={save}>
          <div className="mt-3 flex flex-wrap items-center gap-2 rounded-lg bg-white/[0.03] px-3 py-2 text-sm">
            <span className={configured ? 'text-mint' : 'text-gold'}>
              {configured ? '● Alerts on' : '○ Not set up'}
            </span>
            {status.destination && (
              <span className="min-w-0 break-all text-xs text-mute">· {status.destination}</span>
            )}
          </div>

          <label htmlFor="alert-url" className="mt-3 block text-sm text-bright">
            Discord webhook or ntfy topic link
          </label>
          <input
            id="alert-url"
            type="password"
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            placeholder={configured ? 'Leave blank to keep the saved link' : 'https://…'}
            autoComplete="off"
            className={`${field} mt-1 w-full font-mono`}
          />

          <label className="mt-3 flex items-start gap-2 text-sm text-mute">
            <input
              type="checkbox"
              checked={wants}
              onChange={(e) => setWants(e.target.checked)}
              className="mt-0.5 h-4 w-4 accent-[color:var(--color-arc)]"
            />
            <span>A wanted card comes down to my target price</span>
          </label>

          <label className="mt-2 flex items-start gap-2 text-sm text-mute">
            <input
              type="checkbox"
              checked={moves}
              onChange={(e) => setMoves(e.target.checked)}
              className="mt-0.5 h-4 w-4 accent-[color:var(--color-arc)]"
            />
            <span>
              A card I own moves a lot
              <span className="block text-xs">At least 25% over 30 days, and enough money below.</span>
            </span>
          </label>

          <div className="mt-2 ml-6 flex flex-wrap items-center gap-2 text-sm text-mute">
            <label htmlFor="alert-min">Changes what my copies are worth by at least $</label>
            <input
              id="alert-min"
              type="number"
              min="0"
              step="0.5"
              inputMode="decimal"
              value={minAmount}
              disabled={!moves}
              title={moves ? undefined : 'Tick "A card I own moves a lot" to use this'}
              onChange={(e) => setMinAmount(e.target.value)}
              className={`${field} w-24 disabled:opacity-40`}
            />
          </div>
          {amountBad && <p className="mt-1 ml-6 text-sm text-rose">Enter zero or more.</p>}

          <div className="mt-3 flex flex-wrap gap-2">
            <button
              type="submit"
              disabled={!canSave}
              className="rounded-lg bg-arc px-4 py-2 text-sm font-medium text-white transition hover:brightness-110 disabled:opacity-40"
            >
              {busy === 'save' ? 'Saving…' : 'Save alerts'}
            </button>
            <button
              type="button"
              disabled={!!busy || !configured || url.trim() !== ''}
              onClick={() => run('test', api.testAlerts, 'Test sent. Check Discord or ntfy.')}
              className={quiet}
            >
              {busy === 'test' ? 'Sending…' : 'Send test'}
            </button>
            {configured && (
              <button
                type="button"
                disabled={!!busy}
                onClick={() => run('remove', api.removeAlerts, 'Link removed. Alerts are off.')}
                className={quiet}
              >
                Remove link
              </button>
            )}
          </div>

          {(!configured || url.trim() !== '') && (
            <p className="mt-2 text-xs text-mute">Save the link before sending a test.</p>
          )}

          {message && (
            <p role="status" className={`mt-2 text-sm ${message.kind === 'ok' ? 'text-mint' : 'text-rose'}`}>
              {message.text}
            </p>
          )}

          {status.lastError && status.lastError !== message?.text && (
            <p className="mt-2 text-sm text-rose">Last alert failed: {status.lastError}</p>
          )}
          {status.lastSentAt && (
            <p className="mt-2 text-xs text-mute">
              Last alert sent {new Date(status.lastSentAt).toLocaleString()}.
            </p>
          )}
        </form>
      )}
    </section>
  )
}
