<script setup lang="ts">
import {
  HelpCircle,
  Search,
  Cpu,
  AlertOctagon,
  ShieldCheck,
  Radio,
  ArrowRight
} from 'lucide-vue-next'
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from '~/components/ui/card'
import { Badge } from '~/components/ui/badge'
import { Button } from '~/components/ui/button'
import { useAppI18n } from '~/composables/useAppI18n'

// i18n: every user-visible text goes through t()
const { t } = useAppI18n()

definePageMeta({
  layout: 'shadcn-dashboard'
})
</script>

<template>
  <div class="space-y-6 max-w-6xl mx-auto pb-12">
    <!-- Header -->
    <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-4 pb-2 border-b border-border">
      <div class="flex items-center gap-3">
        <HelpCircle class="size-6 shrink-0 text-muted-foreground" />
        <div>
          <h1 class="text-2xl font-bold tracking-tight text-foreground">
            {{ t('help.title') }}
          </h1>
          <p class="text-sm text-muted-foreground mt-0.5">
            {{ t('help.subtitle') }}
          </p>
        </div>
      </div>

      <div class="flex items-center gap-2.5">
        <NuxtLink to="/dashboard/telemetry/templates">
          <Button variant="outline" size="sm" class="border-border bg-card hover:bg-accent text-foreground rounded-lg h-8 text-xs font-medium gap-1.5 transition-colors cursor-pointer">
            <Radio class="size-3.5 text-primary" />
            <span>{{ t('help.telemetryStudio') }}</span>
          </Button>
        </NuxtLink>
        <NuxtLink to="/dashboard/tickets">
          <Button size="sm" class="bg-primary hover:bg-primary/90 text-primary-foreground rounded-lg h-8 px-3.5 text-xs font-medium gap-1.5 transition-colors cursor-pointer">
            <AlertOctagon class="size-3.5" />
            <span>{{ t('help.incidentLog') }}</span>
          </Button>
        </NuxtLink>
      </div>
    </div>

    <!-- Section 1: Heimdall Search & Global Navigation -->
    <Card class="bg-card border-border rounded-lg">
      <CardHeader class="p-5 border-b border-border">
        <div class="flex items-center gap-2.5">
          <Search class="size-4 shrink-0 text-muted-foreground" />
          <div>
            <CardTitle class="text-base font-semibold text-foreground">
              {{ t('help.search.title') }}
            </CardTitle>
            <CardDescription class="text-xs text-muted-foreground mt-0.5">
              {{ t('help.search.description') }}
            </CardDescription>
          </div>
        </div>
      </CardHeader>
      <CardContent class="p-5 space-y-4">
        <p class="text-xs text-foreground/90 leading-relaxed">
          {{ t('help.search.intro') }}
        </p>

        <div class="grid grid-cols-1 md:grid-cols-3 gap-3 pt-1">
          <div class="p-3.5 rounded-lg bg-muted/40 border border-border space-y-2">
            <div class="flex items-center justify-between">
              <span class="text-xs font-semibold text-foreground">{{ t('help.search.shortcut') }}</span>
              <kbd class="px-2 py-0.5 rounded bg-muted border border-border text-foreground font-mono text-2xs">{{ 'Ctrl + K' }}</kbd>
            </div>
            <p class="text-2xs text-muted-foreground">
              {{ t('help.search.shortcutHint') }}
            </p>
          </div>

          <div class="p-3.5 rounded-lg bg-muted/40 border border-border space-y-2">
            <div class="flex items-center justify-between">
              <span class="text-xs font-semibold text-foreground">{{ t('help.search.mac') }}</span>
              <Badge variant="outline" class="bg-primary/10 text-primary border-primary/30 text-2xs font-mono">00:01:05:*</Badge>
            </div>
            <p class="text-2xs text-muted-foreground">
              {{ t('help.search.macBefore') }} <code class="text-foreground font-mono">{{ 'BKHF-IPC-01' }}</code>).
            </p>
          </div>

          <div class="p-3.5 rounded-lg bg-muted/40 border border-border space-y-2">
            <div class="flex items-center justify-between">
              <span class="text-xs font-semibold text-foreground">{{ t('help.search.ou') }}</span>
              <Badge variant="outline" class="bg-muted text-foreground border-border text-2xs font-mono">{{ '*Line-A*' }}</Badge>
            </div>
            <p class="text-2xs text-muted-foreground">
              {{ t('help.search.ouBefore') }}<code class="text-foreground font-mono">{{ 'Beckhoff' }}</code>, <code class="text-foreground font-mono">{{ 'Vision' }}</code>{{ t('help.search.ouAfter') }}
            </p>
          </div>
        </div>
      </CardContent>
    </Card>

    <!-- Section 2: OT Telemetry & Industrial Fieldbus Protocols -->
    <Card class="bg-card border-border rounded-lg">
      <CardHeader class="p-5 border-b border-border">
        <div class="flex items-center gap-2.5">
          <Cpu class="size-4 shrink-0 text-muted-foreground" />
          <div>
            <CardTitle class="text-base font-semibold text-foreground">
              {{ t('help.protocols.title') }}
            </CardTitle>
            <CardDescription class="text-xs text-muted-foreground mt-0.5">
              {{ t('help.protocols.description') }}
            </CardDescription>
          </div>
        </div>
      </CardHeader>
      <CardContent class="p-5 space-y-4">
        <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
          <!-- Beckhoff ADS -->
          <div class="p-4 rounded-lg bg-muted/30 border border-border space-y-2">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-foreground">{{ 'Beckhoff TwinCAT ADS' }}</span>
              <Badge class="bg-primary/10 text-primary border border-primary/30 text-2xs">{{ t('help.protocols.highFrequency') }}</Badge>
            </div>
            <p class="text-xs text-muted-foreground">
              {{ t('help.protocols.ads') }}
            </p>
            <div class="text-2xs text-muted-foreground/70 font-mono pt-1">{{ t('help.protocols.defaultPort', { port: 48898 }) }}</div>
          </div>

          <!-- OPC UA -->
          <div class="p-4 rounded-lg bg-muted/30 border border-border space-y-2">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-foreground">{{ t('help.protocols.opcClient') }}</span>
              <Badge class="bg-emerald-500/10 text-emerald-700 dark:text-emerald-300 border border-emerald-500/30 text-2xs">{{ t('help.protocols.standardized') }}</Badge>
            </div>
            <p class="text-xs text-muted-foreground">
              {{ t('help.protocols.opc') }}
            </p>
            <div class="text-2xs text-muted-foreground/70 font-mono pt-1">{{ t('help.protocols.defaultPort', { port: 4840 }) }}</div>
          </div>

          <!-- Modbus TCP -->
          <div class="p-4 rounded-lg bg-muted/30 border border-border space-y-2">
            <div class="flex items-center justify-between gap-2">
              <span class="text-xs font-bold text-foreground">{{ t('help.protocols.modbusTitle') }}</span>
              <Badge class="bg-amber-500/10 text-amber-700 dark:text-amber-300 border border-amber-500/30 text-2xs">{{ t('help.protocols.legacy') }}</Badge>
            </div>
            <p class="text-xs text-muted-foreground">
              {{ t('help.protocols.modbus') }}
            </p>
            <div class="text-2xs text-muted-foreground/70 font-mono pt-1">{{ t('help.protocols.defaultPort', { port: 502 }) }}</div>
          </div>
        </div>

        <div class="p-3.5 rounded-lg bg-muted/30 border border-border flex items-center justify-between text-xs text-muted-foreground">
          <div class="flex items-center gap-2">
            <ShieldCheck class="size-4 text-primary shrink-0" />
            <span><strong class="text-foreground">{{ t('help.protocols.tamperTitle') }}</strong> {{ t('help.protocols.tamper') }}</span>
          </div>
          <NuxtLink to="/dashboard/telemetry/configure" class="text-primary hover:underline font-medium whitespace-nowrap ml-4 flex items-center gap-1">
            {{ t('help.protocols.configurePolicy') }} <ArrowRight class="size-3" />
          </NuxtLink>
        </div>
      </CardContent>
    </Card>

    <!-- Section 3: Incident Management & Line Stop SOP -->
    <Card class="bg-card border-border rounded-lg">
      <CardHeader class="p-5 border-b border-border">
        <div class="flex items-center gap-2.5">
          <AlertOctagon class="size-4 shrink-0 text-rose-600 dark:text-rose-400" />
          <div>
            <CardTitle class="text-base font-semibold text-foreground">
              {{ t('help.incidents.title') }}
            </CardTitle>
            <CardDescription class="text-xs text-muted-foreground mt-0.5">
              {{ t('help.incidents.description') }}
            </CardDescription>
          </div>
        </div>
      </CardHeader>
      <CardContent class="p-5 space-y-4">
        <div class="grid grid-cols-1 md:grid-cols-4 gap-3">
          <!-- Critical -->
          <div class="p-3.5 rounded-lg bg-rose-500/10 border border-rose-500/30 space-y-1.5">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-rose-700 dark:text-rose-400">{{ t('help.incidents.critical') }}</span>
              <span class="text-2xs font-mono text-rose-700 dark:text-rose-400 font-semibold">{{ t('help.incidents.sla15m') }}</span>
            </div>
            <p class="text-xs text-foreground font-medium">{{ t('help.incidents.criticalTitle') }}</p>
            <p class="text-2xs text-muted-foreground">{{ t('help.incidents.criticalText') }}</p>
          </div>

          <!-- High -->
          <div class="p-3.5 rounded-lg bg-amber-500/10 border border-amber-500/30 space-y-1.5">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-amber-700 dark:text-amber-400">{{ t('help.incidents.high') }}</span>
              <span class="text-2xs font-mono text-amber-700 dark:text-amber-400 font-semibold">{{ t('help.incidents.sla1h') }}</span>
            </div>
            <p class="text-xs text-foreground font-medium">{{ t('help.incidents.highTitle') }}</p>
            <p class="text-2xs text-muted-foreground">{{ t('help.incidents.highText') }}</p>
          </div>

          <!-- Medium -->
          <div class="p-3.5 rounded-lg bg-primary/10 border border-primary/30 space-y-1.5">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-primary">{{ t('help.incidents.medium') }}</span>
              <span class="text-2xs font-mono text-primary font-semibold">{{ t('help.incidents.sla4h') }}</span>
            </div>
            <p class="text-xs text-foreground font-medium">{{ t('help.incidents.mediumTitle') }}</p>
            <p class="text-2xs text-muted-foreground">{{ t('help.incidents.mediumText') }}</p>
          </div>

          <!-- Low -->
          <div class="p-3.5 rounded-lg bg-muted/40 border border-border space-y-1.5">
            <div class="flex items-center justify-between">
              <span class="text-xs font-bold text-muted-foreground">{{ t('help.incidents.low') }}</span>
              <span class="text-2xs font-mono text-muted-foreground font-semibold">{{ t('help.incidents.sla24h') }}</span>
            </div>
            <p class="text-xs text-foreground font-medium">{{ t('help.incidents.lowTitle') }}</p>
            <p class="text-2xs text-muted-foreground">{{ t('help.incidents.lowText') }}</p>
          </div>
        </div>
      </CardContent>
    </Card>

    <!-- Section 4: Security, mTLS & Active Directory Architecture -->
    <Card class="bg-card border-border rounded-lg">
      <CardHeader class="p-5 border-b border-border">
        <div class="flex items-center gap-2.5">
          <ShieldCheck class="size-4 shrink-0 text-emerald-600 dark:text-emerald-400" />
          <div>
            <CardTitle class="text-base font-semibold text-foreground">
              {{ t('help.security.title') }}
            </CardTitle>
            <CardDescription class="text-xs text-muted-foreground mt-0.5">
              {{ t('help.security.description') }}
            </CardDescription>
          </div>
        </div>
      </CardHeader>
      <CardContent class="p-5 space-y-4">
        <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
          <div class="p-4 rounded-lg bg-muted/30 border border-border space-y-2">
            <div class="text-xs font-semibold text-foreground">{{ t('help.security.adTitle') }}</div>
            <p class="text-xs text-muted-foreground leading-relaxed">
              {{ t('help.security.ad') }}
            </p>
          </div>

          <div class="p-4 rounded-lg bg-muted/30 border border-border space-y-2">
            <div class="text-xs font-semibold text-foreground">{{ t('help.security.signTitle') }}</div>
            <p class="text-xs text-muted-foreground leading-relaxed">
              {{ t('help.security.sign') }}
            </p>
          </div>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
