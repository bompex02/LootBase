<template>
  <div class="space-y-3">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <slot />
      <div class="flex w-full items-center gap-1 sm:w-auto">
        <UButton
          color="neutral"
          :variant="open ? 'soft' : 'ghost'"
          icon="i-lucide-search"
          :aria-expanded="open"
          aria-controls="inventory-filters"
          class="shrink-0 cursor-pointer whitespace-nowrap"
          @click="() => { open = !open }"
        >
          Suchen & Filtern
          <UBadge v-if="filters.active.length" :label="filters.active.length" size="sm" />
        </UButton>
        <USelect
          v-model="filters.sort"
          :items="INVENTORY_SORT_OPTIONS"
          icon="i-lucide-arrow-down-up"
          color="neutral"
          variant="ghost"
          aria-label="Sortierung"
          class="min-w-0 flex-1 sm:w-48 sm:flex-none"
        />
      </div>
    </div>

    <div v-if="open" id="inventory-filters" class="grid gap-2 rounded-md border border-zinc-800 bg-[#101821] p-3 sm:grid-cols-2 lg:grid-cols-4">
      <UInput v-model="filters.search" icon="i-lucide-search" placeholder="Name suchen ..." autofocus class="w-full">
        <template v-if="filters.search" #trailing>
          <UButton color="neutral" variant="link" size="sm" icon="i-lucide-x" aria-label="Suche leeren" class="cursor-pointer" @click="() => { filters.search = '' }" />
        </template>
      </UInput>
      <USelectMenu v-for="select in selects" :key="select.key" v-model="filters[select.key]" :items="options?.[select.options] ?? []" :placeholder="select.placeholder" :aria-label="select.label" clear :search-input="false" class="w-full" />
    </div>

    <div v-if="filters.active.length" class="flex flex-wrap items-center gap-2 text-sm">
      <span class="text-zinc-500">{{ total }} Treffer</span>
      <!-- While the panel is open its inputs already show the filters -->
      <template v-if="!open">
        <UButton
          v-for="filter in filters.active"
          :key="filter.label"
          size="xs"
          color="neutral"
          variant="soft"
          trailing-icon="i-lucide-x"
          :aria-label="`Filter ${filter.label} entfernen`"
          class="cursor-pointer"
          @click="filter.clear"
        >
          {{ filter.label }}
        </UButton>
      </template>
      <UButton size="xs" color="neutral" variant="link" class="cursor-pointer" @click="filters.clearAll">
        Alles zurücksetzen
      </UButton>
    </div>
  </div>
</template>

<script setup lang="ts">
import type { InventoryFilterOptions } from '~/types/api'
import type { InventoryFilters } from '~/composables/useInventoryFilters'

const props = defineProps<{
  filters: InventoryFilters
  options?: InventoryFilterOptions | null
  total: number
}>()

const selects = [
  { key: 'type', options: 'types', label: 'Typ', placeholder: 'Alle Typen' },
  { key: 'exterior', options: 'exteriors', label: 'Wear', placeholder: 'Jeder Wear' },
  { key: 'rarity', options: 'rarities', label: 'Seltenheit', placeholder: 'Jede Seltenheit' }
] as const

// Collapsed by default to keep the page calm; a shared link with filters opens it
const open = ref(props.filters.active.length > 0)
</script>
