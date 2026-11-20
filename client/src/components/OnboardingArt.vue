<script setup lang="ts">
defineProps<{ step: number }>()
</script>

<template>
  <svg class="art-svg" viewBox="0 0 280 170" fill="none" xmlns="http://www.w3.org/2000/svg">
    <defs>
      <linearGradient id="artCard" x1="0" y1="0" x2="1" y2="1">
        <stop offset="0" stop-color="#fff8f2" />
        <stop offset="1" stop-color="#fdeee2" />
      </linearGradient>
    </defs>

    <!-- 背景光晕 -->
    <ellipse cx="140" cy="150" rx="92" ry="12" fill="#f4e3d3" opacity="0.55" />

    <template v-if="step === 0">
      <rect x="64" y="34" width="152" height="98" rx="16" fill="url(#artCard)" stroke="#f0d8c2" stroke-width="2" />
      <circle cx="108" cy="70" r="13" fill="#fde2cd" />
      <path d="M92 104c0-11 7-18 16-18s16 7 16 18" fill="#fde2cd" />
      <circle cx="164" cy="70" r="13" fill="#f8cfae" />
      <path d="M148 104c0-11 7-18 16-18s16 7 16 18" fill="#f8cfae" />
      <circle cx="140" cy="58" r="9" fill="#e2621b" />
      <path
        d="M140 67v16m0 0l-6 7m6-7l6 7"
        stroke="#e2621b"
        stroke-width="3"
        stroke-linecap="round"
        stroke-linejoin="round"
      />
      <path d="M120 118h40" stroke="#f2b98d" stroke-width="2.5" stroke-linecap="round" opacity="0.7" />
    </template>

    <template v-else-if="step === 1">
      <rect x="52" y="40" width="86" height="86" rx="14" fill="url(#artCard)" stroke="#f0d8c2" stroke-width="2" />
      <g fill="#3b2f26">
        <rect x="66" y="54" width="16" height="16" rx="3" />
        <rect x="90" y="54" width="8" height="8" rx="2" />
        <rect x="102" y="66" width="8" height="8" rx="2" />
        <rect x="66" y="78" width="8" height="8" rx="2" />
        <rect x="78" y="90" width="16" height="16" rx="3" />
        <rect x="102" y="90" width="8" height="8" rx="2" />
        <rect x="78" y="66" width="8" height="8" rx="2" opacity="0.55" />
        <rect x="90" y="78" width="8" height="8" rx="2" opacity="0.55" />
      </g>

      <path
        d="M154 82h30m0 0l-8-8m8 8l-8 8"
        stroke="#e2621b"
        stroke-width="3"
        stroke-linecap="round"
        stroke-linejoin="round"
      />

      <rect x="196" y="44" width="58" height="80" rx="28" fill="#fdeee2" stroke="#f0d8c2" stroke-width="2" />
      <circle cx="225" cy="72" r="11" fill="#e2621b" />
      <path d="M209 108c0-9 7-15 16-15s16 6 16 15" fill="#f2b98d" />
    </template>

    <template v-else>
      <rect x="66" y="30" width="124" height="112" rx="14" fill="url(#artCard)" stroke="#f0d8c2" stroke-width="2" />
      <rect x="82" y="48" width="46" height="10" rx="5" fill="#e2621b" />
      <rect x="82" y="68" width="92" height="7" rx="3.5" fill="#f2c9ad" />
      <rect x="82" y="82" width="78" height="7" rx="3.5" fill="#f6dcc8" />
      <rect x="82" y="96" width="86" height="7" rx="3.5" fill="#f9e9dc" />
      <rect x="82" y="110" width="54" height="7" rx="3.5" fill="#fbf1e8" />
      <g transform="translate(196 112)">
        <rect x="0" y="0" width="34" height="10" rx="5" fill="#fdeee2" />
        <path d="M8 5h10" stroke="#e2621b" stroke-width="2.5" stroke-linecap="round" />
      </g>
      <path
        d="M206 34l6 12 13 2-9 9 2 13-12-6-12 6 2-13-9-9 13-2z"
        fill="#fff3e8"
        stroke="#f2b98d"
        stroke-width="1.5"
        opacity="0.9"
      />
    </template>
  </svg>
</template>

<style scoped>
.art-svg {
  width: 100%;
  max-width: 300px;
  height: auto;
  display: block;
  margin: 0 auto 6px;
}
</style>
