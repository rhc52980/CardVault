import { useEffect, useRef, useState } from 'react'
import { api, cardImage, money } from '../api'
import type { SearchCard } from '../types'
import { AddCardDialog } from './AddCardDialog'
import { CardTile } from './CardTile'

export function SearchView({ onCollectionChanged }: { onCollectionChanged: () => void }) {
  const [query, setQuery] = useState('')
  /** Oversized cards are searched separately: they aren't in the card list. */
  const [jumbo, setJumbo] = useState(false)
  const [results, setResults] = useState<SearchCard[]>([])
  const [total, setTotal] = useState(0)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [adding, setAdding] = useState<SearchCard | null>(null)
  const inputRef = useRef<HTMLInputElement>(null)

  /** Adds to the want list with no target yet — the price is set on the Wanted pane. */
  async function addWant(card: SearchCard) {
    try {
      await api.addWant({ cardId: card.id, variant: card.variants[0] ?? 'normal' })
      setResults((rs) => rs.map((r) => (r.id === card.id ? { ...r, isWanted: true } : r)))
      onCollectionChanged()
    } catch (e) {
      setError(e instanceof Error ? e.message : 'Could not add to your want list')
    }
  }

  useEffect(() => {
    inputRef.current?.focus()
  }, [])

  // Debounced search, so we don't fire on every keystroke.
  useEffect(() => {
    const term = query.trim()
    if (term.length < 2) {
      setResults([])
      setTotal(0)
      setError(null)
      return
    }

    const controller = new AbortController()
    const timer = setTimeout(() => {
      setLoading(true)
      setError(null)
      ;(jumbo ? api.searchJumbo(term, controller.signal) : api.search(term, 1, 36, controller.signal))
        .then((res) => {
          setResults(res.data)
          setTotal(res.totalCount)
        })
        .catch((e) => {
          if (e instanceof DOMException && e.name === 'AbortError') return
          setError(e instanceof Error ? e.message : 'Search failed')
        })
        .finally(() => setLoading(false))
    }, 350)

    return () => {
      controller.abort()
      clearTimeout(timer)
    }
  }, [query, jumbo])

  return (
    <div className="space-y-5">
      <div>
        <div role="group" aria-label="Card size" className="mb-3 inline-flex rounded-lg border border-edge p-1">
          {[false, true].map((big) => (
            <button
              key={String(big)}
              aria-pressed={jumbo === big}
              onClick={() => {
                if (jumbo !== big) {
                  setJumbo(big)
                  setResults([])
                  setTotal(0)
                  setError(null)
                }
                inputRef.current?.focus()
              }}
              className={`min-h-11 rounded-md px-4 py-1.5 text-sm transition sm:min-h-0 ${
                jumbo === big ? 'bg-arc font-medium text-white' : 'text-mute hover:text-bright'
              }`}
            >
              {big ? 'Jumbo cards' : 'Regular cards'}
            </button>
          ))}
        </div>

        <div className="relative">
          <span className="absolute top-1/2 left-4 -translate-y-1/2 text-mute">⌕</span>
          <input
            ref={inputRef}
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            // Escape empties it without reaching for the mouse or holding backspace.
            onKeyDown={(e) => {
              if (e.key === 'Escape') {
                setQuery('')
                setResults([])
                setTotal(0)
              }
            }}
            aria-label={jumbo ? 'Search jumbo cards' : 'Search cards'}
            placeholder={
              jumbo
                ? 'Jumbo card name or number, or paste its TCGplayer link'
                : 'Card name, or the number off the card — “charizard”, “045094”, “45 094”'
            }
            className="w-full rounded-xl border border-edge bg-surface py-3.5 pr-11 pl-11 text-bright placeholder:text-mute/70 focus:border-arc focus:ring-1 focus:ring-arc focus:outline-none"
          />
          {query && (
            <button
              onClick={() => {
                setQuery('')
                setResults([])
                setTotal(0)
                inputRef.current?.focus()
              }}
              title="Clear (Esc)"
              aria-label="Clear search"
              className="absolute top-1/2 right-3 -translate-y-1/2 rounded-md px-2 py-0.5 text-mute transition hover:text-bright"
            >
              ✕
            </button>
          )}
        </div>
        {jumbo ? (
          <p className="mt-2 text-xs text-mute">
            The oversized cards TCGplayer sells. They're priced like any other card and don't count
            towards set completion.
          </p>
        ) : (
          <p className="mt-2 text-xs text-mute">
            Type the number off the card and the denominator picks the set for you. Any of{' '}
            <code className="text-arc">045/094</code>, <code className="text-arc">45/094</code>,{' '}
            <code className="text-arc">45 094</code> or just <code className="text-arc">045094</code>{' '}
            find the same card — separator optional, leading zeros optional.{' '}
            <code className="text-arc">4</code> searches by number alone,{' '}
            <code className="text-arc">charizard 4</code> combines both.
          </p>
        )}
        <p className="mt-1 text-xs text-mute">
          The box empties itself once a card is added, so you can go straight into the next one.
          Escape clears it too.
        </p>
      </div>

      {error && <p className="rounded-lg bg-rose/10 px-4 py-3 text-sm text-rose">{error}</p>}

      {loading && (
        <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-5 xl:grid-cols-6">
          {Array.from({ length: 12 }).map((_, i) => (
            <div key={i} className="skeleton aspect-[245/342] rounded-xl" />
          ))}
        </div>
      )}

      {!loading && results.length > 0 && (
        <>
          <p className="text-sm text-mute">
            {total.toLocaleString()} match{total === 1 ? '' : 'es'}
            {total > results.length && ` · showing the first ${results.length}`}
          </p>
          <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-5 xl:grid-cols-6">
            {results.map((card) => (
              <CardTile
                key={card.id}
                image={cardImage(card.id, 'small')}
                fallbackImage={card.imageSmall}
                name={card.name}
                subtitle={
                  <>
                    {card.setName} · #{card.number}
                  </>
                }
                badge={
                  card.ownedQuantity > 0 ? (
                    <span className="rounded-full bg-mint/90 px-2 py-0.5 text-[11px] font-semibold text-black shadow">
                      ×{card.ownedQuantity} owned
                    </span>
                  ) : null
                }
                price={card.marketPrice != null ? money(card.marketPrice) : null}
                footer={
                  <div className="flex gap-1.5">
                    <button
                      onClick={(e) => {
                        e.stopPropagation()
                        setAdding(card)
                      }}
                      className="flex-1 rounded-lg bg-arc py-1.5 text-xs font-medium text-white transition hover:brightness-110"
                    >
                      Add to vault
                    </button>
                    <button
                      onClick={(e) => {
                        e.stopPropagation()
                        void addWant(card)
                      }}
                      disabled={card.isWanted}
                      title={card.isWanted ? 'Already on your want list' : 'Add to your want list'}
                      className="rounded-lg border border-white/25 bg-black/40 px-2 py-1.5 text-xs text-white transition hover:border-white/50 disabled:opacity-50"
                    >
                      {card.isWanted ? 'Wanted' : 'Want'}
                    </button>
                  </div>
                }
                onClick={() => setAdding(card)}
              />
            ))}
          </div>
        </>
      )}

      {!loading && query.trim().length >= 2 && results.length === 0 && !error && (
        <div className="panel rounded-xl px-6 py-12 text-center">
          <p className="text-mute">
            No {jumbo ? 'jumbo ' : ''}cards matched “{query.trim()}”.
          </p>
        </div>
      )}

      {query.trim().length < 2 && (
        <div className="panel rounded-xl px-6 py-16 text-center">
          <p className="text-lg text-bright">Find a {jumbo ? 'jumbo ' : ''}card to add</p>
          <p className="mx-auto mt-2 max-w-md text-sm text-mute">
            {jumbo
              ? 'Search by name or number, or paste the card’s TCGplayer link.'
              : 'Search the full Pokémon TCG catalogue by name, then pick the printing and condition you own. Prices and artwork come along automatically.'}
          </p>
        </div>
      )}

      {adding && (
        <AddCardDialog
          card={adding}
          onClose={() => setAdding(null)}
          onAdded={() => {
            onCollectionChanged()

            // Clear the box and put the cursor back in it. Working through a
            // physical stack, the card just added is finished with — leaving its
            // number sitting there means selecting it all before typing the next
            // one, every single time.
            setQuery('')
            setResults([])
            setTotal(0)
            // After the dialog has closed, or it takes the focus straight back.
            setTimeout(() => inputRef.current?.focus(), 0)
          }}
        />
      )}
    </div>
  )
}
