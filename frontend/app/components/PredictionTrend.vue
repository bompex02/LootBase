<template>
  <UTooltip :text="tooltip">
    <span
      v-if="label"
      class="inline-flex items-center gap-1 rounded-md px-2 py-1 text-xs font-medium"
      :class="prediction.goesUp ? 'bg-emerald-500/10 text-emerald-400' : 'bg-red-500/10 text-red-400'"
    >
      <UIcon :name="icon" class="size-4" :class="prediction.goesUp ? 'drift-up' : 'drift-down'" />
      {{ prediction.goesUp ? 'Steigend' : 'Fallend' }}
    </span>
    <span v-else class="inline-flex shrink-0">
      <UIcon :name="icon" class="size-4" :class="prediction.goesUp ? 'text-emerald-400' : 'text-red-400'" />
      <!-- UIcon is aria-hidden, so screen readers get the text here -->
      <span class="sr-only">{{ tooltip }}</span>
    </span>
  </UTooltip>
</template>

<script setup lang="ts">
import type { PricePrediction } from '~/types/api'

const props = defineProps<{
  prediction: PricePrediction
  /** Animated badge with text instead of a bare icon */
  label?: boolean
}>()

const icon = computed(() => props.prediction.goesUp ? 'i-lucide-trending-up' : 'i-lucide-trending-down')

const tooltip = computed(() => {
  // probability from the Api is always P(goesUp) - when the prediction is
  // "falling", the confidence in THAT direction is the inverse
  const { goesUp, probability } = props.prediction
  const confidence = Math.round((goesUp ? probability : 1 - probability) * 100)
  return `7-Tage-Prognose: Preis ${goesUp ? 'steigt' : 'fällt'} (${confidence}% Wahrscheinlichkeit)`
})
</script>

<style scoped>
@keyframes drift-up {
  0%, 100% { transform: translateY(0); opacity: 1; }
  50% { transform: translateY(-3px); opacity: 0.6; }
}
@keyframes drift-down {
  0%, 100% { transform: translateY(0); opacity: 1; }
  50% { transform: translateY(3px); opacity: 0.6; }
}
.drift-up { animation: drift-up 1.4s ease-in-out infinite; }
.drift-down { animation: drift-down 1.4s ease-in-out infinite; }

@media (prefers-reduced-motion: reduce) {
  .drift-up, .drift-down { animation: none; }
}
</style>
