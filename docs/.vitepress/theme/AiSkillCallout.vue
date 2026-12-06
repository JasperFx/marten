<script setup lang="ts">
// The "an AI skill covers this" callout at the end of an error-reference page (jasperfx#1341).
//
// Which skills cover which exception or diagnostic id comes from the Critter Stack AI Skills' covers.json
// (JasperFx/ai-skills#540), vendored at ../data/ai-skills-covers.json and refreshed with
// `npm run ai-skills:covers`. Nothing here is hand-typed, so the callout can't drift from the skills.
// When no skill covers any of the keys, the component renders nothing.
//
// The callout names the skill and links to the AI Skills product page. It never links to the skill itself:
// an exception links to a public docs page, and only that page mentions the paid product.
import { computed } from 'vue'
import covers from '../data/ai-skills-covers.json'

const props = defineProps<{
  // Full exception type names or diagnostic ids, comma-separated: "JasperFx.Events.StreamLockedException"
  covers: string
}>()

const productPage = 'https://jasperfx.net/our-products/ai-skills/'

const skills = computed(() => {
  const map = covers as Record<string, string[]>
  const keys = props.covers.split(',').map((k) => k.trim()).filter(Boolean)
  return [...new Set(keys.flatMap((k) => map[k] ?? []))].sort()
})
</script>

<template>
  <div v-if="skills.length" class="custom-block tip ai-skill-callout">
    <p class="custom-block-title">Critter Stack AI Skills</p>
    <p>
      If you work with an AI coding assistant, the
      <template v-for="(skill, i) in skills" :key="skill">
        <code>{{ skill }}</code><template v-if="i < skills.length - 2">, </template><template v-else-if="i === skills.length - 2"> and </template>
      </template>
      {{ skills.length === 1 ? 'skill covers' : 'skills cover' }} this problem: what causes it and how to fix it.
      <a :href="productPage" target="_blank" rel="noreferrer">Get the Critter Stack AI Skills</a>.
    </p>
  </div>
</template>
