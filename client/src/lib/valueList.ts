import type { CollectionItem } from '../types'

/** What one copy is worth: your own figure first, then the market's. */
export const unitValue = (i: CollectionItem) => i.manualValue ?? i.marketPrice ?? null

/** Quotes a cell, and stops a spreadsheet running one that starts like a formula. */
function cell(value: string | number | null | undefined) {
  const text = String(value ?? '')
  const safe = /^[=+\-@]/.test(text) ? `'${text}` : text
  return `"${safe.replaceAll('"', '""')}"`
}

export function downloadValueList(items: CollectionItem[]) {
  const header = ['Name', 'Set', 'Number', 'Printing', 'Condition', 'Quantity', 'Value each', 'Total', 'Location']
  const rows = items.map((i) => [
    i.name,
    i.setName,
    i.number,
    i.variant,
    i.grade || i.condition,
    i.quantity,
    unitValue(i)?.toFixed(2),
    i.lineValue?.toFixed(2),
    i.location,
  ])
  const csv = [header, ...rows].map((r) => r.map(cell).join(',')).join('\r\n')

  // The BOM is for Excel, which otherwise reads é and ♀ as nonsense.
  const url = URL.createObjectURL(new Blob(['\ufeff', csv], { type: 'text/csv;charset=utf-8' }))
  const link = document.createElement('a')
  link.href = url
  link.download = 'cards-worth-a-look.csv'
  link.click()
  URL.revokeObjectURL(url)
}
