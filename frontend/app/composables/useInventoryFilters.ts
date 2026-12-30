export const INVENTORY_SORT_OPTIONS = [
  { label: 'Höchster Wert', value: 'value-desc' },
  { label: 'Niedrigster Wert', value: 'value-asc' },
  { label: 'Höchster Stückpreis', value: 'unitprice-desc' },
  { label: 'Größte Anzahl', value: 'quantity-desc' },
  { label: 'Steigende Prognose', value: 'prediction-up' },
  { label: 'Fallende Prognose', value: 'prediction-down' },
  { label: 'Name A–Z', value: 'name-asc' }
]

const DEFAULT_SORT = 'value-desc'

/**
 * Search, filter, sort and page state of an inventory list, kept in the URL so
 * it survives reloads and can be shared. Returned as one reactive object so
 * components can bind `v-model="filters.type"` directly.
 */
export const useInventoryFilters = (pageSize: number) => {
  const route = useRoute()

  // Page changes push history (back = previous page), everything else replaces
  const page = computed({
    get: () => Math.max(1, Number(route.query.page) || 1),
    set: (value: number) => { navigateTo({ query: { ...route.query, page: value > 1 ? value : undefined } }) }
  })

  // Changing a filter jumps back to page 1
  const queryParam = (key: string, fallback?: string) => computed({
    get: () => (typeof route.query[key] === 'string' ? route.query[key] : fallback),
    set: (value?: string | null) => {
      navigateTo({ query: { ...route.query, [key]: value && value !== fallback ? value : undefined, page: undefined } }, { replace: true })
    }
  })
  const q = queryParam('q')
  const type = queryParam('type')
  const exterior = queryParam('exterior')
  const rarity = queryParam('rarity')
  const sort = queryParam('sort', DEFAULT_SORT)

  // What the input shows; written to the URL debounced so typing doesn't fire a request per keystroke
  const search = ref(q.value ?? '')
  let searchTimer: ReturnType<typeof setTimeout> | undefined
  watch(search, (value) => {
    clearTimeout(searchTimer)
    searchTimer = setTimeout(() => {
      if (value.trim() !== (q.value ?? '')) {
        q.value = value.trim()
      }
    }, 300)
  })
  // Back/forward or a link can change q without typing: keep the input in sync
  watch(q, (value) => {
    if ((value ?? '') !== search.value.trim()) {
      search.value = value ?? ''
    }
  })
  // A pending write after leaving the page would navigate the next route
  onScopeDispose(() => clearTimeout(searchTimer))

  const clearSearch = () => {
    clearTimeout(searchTimer)
    search.value = ''
    q.value = undefined
  }

  const active = computed(() => [
    ...(q.value ? [{ label: `„${q.value}“`, clear: clearSearch }] : []),
    ...[type, exterior, rarity]
      .filter(filter => filter.value)
      .map(filter => ({ label: filter.value!, clear: () => { filter.value = undefined } }))
  ])

  // One navigation instead of one per filter; keeps the chosen sort
  const clearAll = () => {
    clearTimeout(searchTimer)
    search.value = ''
    navigateTo({ query: { sort: route.query.sort } }, { replace: true })
  }

  const apiQuery = computed(() => ({
    page: page.value,
    pageSize,
    q: q.value,
    type: type.value,
    exterior: exterior.value,
    rarity: rarity.value,
    sort: sort.value
  }))

  return reactive({ page, search, type, exterior, rarity, sort, active, clearAll, apiQuery })
}

export type InventoryFilters = ReturnType<typeof useInventoryFilters>
