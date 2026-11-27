<script setup lang="ts">
import { computed } from 'vue'
import { GlobeIcon, CheckIcon } from 'lucide-vue-next'
import { Button } from '@/components/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger
} from '@/components/ui/dropdown-menu'
import { useAppI18n, type SupportedLocale } from '~/composables/useAppI18n'

/**
 * The language switch. `dropdown`: the header's menu; `inline`: buttons in Settings; `kiosk`: one large touch button
 * on the dark shop-floor screens (station terminal, QR phone page) that shows both codes and switches to the other
 * language, so an operator without a user account can change it.
 */
withDefaults(defineProps<{
  variant?: 'dropdown' | 'inline' | 'kiosk'
  size?: 'sm' | 'default'
}>(), {
  variant: 'dropdown',
  size: 'sm'
})

// i18n: every user-visible text goes through t()
const { locale, setLocale, supportedLocales, t } = useAppI18n()

function handleSelectLocale(code: SupportedLocale) {
  setLocale(code)
}

const nextLocale = computed(() => supportedLocales.find(l => l.code !== locale.value) ?? supportedLocales[0]!)
const currentName = computed(() => supportedLocales.find(l => l.code === locale.value)?.nativeName ?? locale.value)
</script>

<template>
  <button
    v-if="variant === 'kiosk'"
    type="button"
    data-testid="language-switcher-kiosk"
    class="shrink-0 h-12 px-3 rounded-lg border border-slate-700 bg-slate-800 text-slate-100 text-sm font-bold font-mono flex items-center gap-1.5 cursor-pointer hover:border-slate-500"
    :aria-label="t('kiosk.language.switch', { current: currentName, next: nextLocale.nativeName })"
    :title="t('kiosk.language.switch', { current: currentName, next: nextLocale.nativeName })"
    @click="handleSelectLocale(nextLocale.code)"
  >
    <GlobeIcon class="w-4 h-4 text-slate-400" aria-hidden="true" />
    <span v-for="loc in supportedLocales" :key="loc.code" :class="locale === loc.code ? 'text-cyan-300' : 'text-slate-500'">{{ loc.code.toUpperCase() }}</span>
  </button>

  <div v-else-if="variant === 'inline'" class="flex items-center gap-2">
    <Button
      v-for="loc in supportedLocales"
      :key="loc.code"
      type="button"
      :variant="locale === loc.code ? 'default' : 'outline'"
      size="sm"
      class="text-xs flex items-center gap-1.5"
      :data-testid="`locale-btn-${loc.code}`"
      @click="handleSelectLocale(loc.code)"
    >
      <span>{{ loc.flag }}</span>
      <span class="font-medium">{{ loc.nativeName }}</span>
      <CheckIcon v-if="locale === loc.code" class="w-3.5 h-3.5 ml-1" />
    </Button>
  </div>

  <DropdownMenu v-else>
    <DropdownMenuTrigger as-child>
      <Button
        variant="ghost"
        :size="size"
        class="h-8 px-2 flex items-center gap-1.5 text-xs text-muted-foreground hover:text-foreground"
        data-testid="language-switcher-trigger"
        :aria-label="t('common.language.select')"
      >
        <GlobeIcon class="w-3.5 h-3.5" />
        <span class="font-semibold">{{ locale }}</span>
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent align="end" class="w-40">
      <DropdownMenuLabel class="text-xs font-semibold text-muted-foreground">
        {{ t('common.language.select') }}
      </DropdownMenuLabel>
      <DropdownMenuSeparator />
      <DropdownMenuItem
        v-for="loc in supportedLocales"
        :key="loc.code"
        class="flex items-center justify-between text-xs cursor-pointer"
        :data-testid="`locale-option-${loc.code}`"
        @click="handleSelectLocale(loc.code)"
      >
        <div class="flex items-center gap-2">
          <span>{{ loc.flag }}</span>
          <span>{{ loc.nativeName }}</span>
        </div>
        <CheckIcon v-if="locale === loc.code" class="w-3.5 h-3.5 text-primary" />
      </DropdownMenuItem>
    </DropdownMenuContent>
  </DropdownMenu>
</template>
