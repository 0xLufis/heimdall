<script setup lang="ts">
// Industrial landing page for Heimdall
</script>

<template>
  <div class="min-h-screen flex flex-col bg-background text-foreground">
    <header class="border-b border-border">
      <div class="max-w-5xl mx-auto px-4 sm:px-6 h-14 flex items-center justify-between">
        <div class="flex items-center gap-2.5">
          <div class="size-8 rounded-lg bg-primary text-primary-foreground flex items-center justify-center font-semibold" aria-hidden="true">H</div>
          <span class="text-lg font-semibold tracking-tight">Heimdall</span>
        </div>
        <NuxtLink to="/auth/login" class="inline-flex items-center h-8 px-3 rounded-md bg-primary text-primary-foreground text-sm font-medium hover:bg-primary/90">
          Sign in
        </NuxtLink>
      </div>
    </header>

    <main class="flex-1">
      <section class="max-w-5xl mx-auto px-4 sm:px-6 py-14 sm:py-20">
        <h1 class="text-3xl sm:text-4xl font-semibold tracking-tight max-w-2xl">Maintenance and plant monitoring</h1>
        <p class="mt-4 text-base text-muted-foreground max-w-2xl">
          Heimdall keeps a plant's maintenance tickets, machines, controllers and spare parts in one place, with live telemetry from the shop floor.
        </p>
        <div class="mt-8 flex flex-wrap gap-3">
          <NuxtLink to="/dashboard" class="inline-flex items-center h-10 px-4 rounded-md bg-primary text-primary-foreground text-sm font-medium hover:bg-primary/90">Open the dashboard</NuxtLink>
          <NuxtLink to="/auth/signup" class="inline-flex items-center h-10 px-4 rounded-md border border-border text-sm font-medium hover:bg-muted">Create account</NuxtLink>
        </div>
      </section>

      <section class="border-t border-border">
        <dl class="max-w-5xl mx-auto px-4 sm:px-6 py-12 grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-x-8 gap-y-8">
          <div>
            <dt class="text-sm font-semibold">Tickets</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">Incidents raised by operators or by the machines themselves, with SLA, escalation and a service journal.</dd>
          </div>
          <div>
            <dt class="text-sm font-semibold">Machines and controllers</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">Every station and client PC with its state, live figures, hardware and the people responsible for it.</dd>
          </div>
          <div>
            <dt class="text-sm font-semibold">Telemetry</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">OEE, throughput and machine dynamics as reported by the PLCs, on the floor plan and per station.</dd>
          </div>
          <div>
            <dt class="text-sm font-semibold">Inventory</dt>
            <dd class="mt-1.5 text-sm text-muted-foreground">Serialized parts and spares: where they are installed, what is in stock and what was used on which ticket.</dd>
          </div>
        </dl>
      </section>
    </main>

    <footer class="border-t border-border">
      <div class="max-w-5xl mx-auto px-4 sm:px-6 py-6 text-xs text-muted-foreground">Heimdall</div>
    </footer>
  </div>
</template>
