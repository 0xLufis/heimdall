<script setup lang="ts">
/**
 * Who a Lua script (or its schedule) runs as, with what that means. A script without a run-as user
 * gets a warning: it runs restricted until someone saves it again. A script that shipped with the
 * product runs as the built-in system identity until somebody saves it.
 *
 * Props
 *  - runAsUserId / runAsUserName  the run-as user (server-owned: the last editor)
 *  - runAsIsSystem  the run-as user is the system identity (`system:lua`): not an account, no link
 *  - subject  'script' (default) or 'schedule': a schedule's runs use the schedule's last editor
 *  - unsaved  a script not saved yet: it will run as whoever saves it
 *  - compact  one line plus the explanation as a tooltip-free second line (editors); default: full text
 */
import { computed } from 'vue'
import { Cog, TriangleAlert, UserCheck } from 'lucide-vue-next'
import EntityLink from '~/components/common/EntityLink.vue'

const props = withDefaults(defineProps<{
  runAsUserId?: string | null
  runAsUserName?: string | null
  runAsIsSystem?: boolean
  subject?: 'script' | 'schedule'
  unsaved?: boolean
  compact?: boolean
}>(), { runAsUserId: null, runAsUserName: null, runAsIsSystem: false, subject: 'script', unsaved: false, compact: false })

const hasUser = computed(() => !!props.runAsUserId)
</script>

<template>
  <div
    v-if="unsaved"
    class="flex items-start gap-2 text-xs text-muted-foreground"
    data-testid="lua-run-as" data-run-as="unsaved"
  >
    <UserCheck class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
    <p>Once saved, the script runs as you, with your rights as they are when each run starts.</p>
  </div>
  <div
    v-else-if="runAsIsSystem"
    class="flex items-start gap-2 text-xs text-muted-foreground"
    data-testid="lua-run-as" data-run-as="system"
  >
    <Cog class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
    <p>
      <span class="text-foreground">
        {{ subject === 'schedule' ? 'Scheduled runs execute as' : 'Runs as' }}
        <span class="font-medium">{{ runAsUserName || 'System' }}</span>
      </span>, the built-in system identity, because {{ subject === 'schedule' ? 'the script shipped with Heimdall and neither it nor this schedule has been saved by anyone' : 'this script shipped with Heimdall and nobody has saved it since' }}.
      <template v-if="!compact">
        It is not an account: nobody signs in as it. It may create and change tickets and tasks in every organisation and nothing else; a write to machines, machine groups or personnel groups needs an access request.
        Saving {{ subject === 'schedule' ? 'the schedule or the script' : 'the script' }}, with or without a change, makes {{ subject === 'schedule' ? 'the runs execute' : 'it run' }} as whoever saved it from then on, with that person's rights.
      </template>
      <template v-else> Tickets and tasks only. Saving {{ subject === 'schedule' ? 'the schedule' : 'it' }} makes it run as you from then on.</template>
    </p>
  </div>
  <div
    v-else-if="hasUser"
    class="flex items-start gap-2 text-xs text-muted-foreground"
    data-testid="lua-run-as" data-run-as="user"
  >
    <UserCheck class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
    <p>
      <span class="text-foreground">
        {{ subject === 'schedule' ? 'Scheduled runs execute as' : 'Runs as' }}
        <EntityLink kind="user" :id="runAsUserId" :label="runAsUserName || runAsUserId" class="font-medium" />
      </span><template v-if="subject === 'schedule'">, the last person who saved the schedule (else the script).</template><template v-else>, the last person who saved it.</template>
      <template v-if="!compact">
        Each run uses that user's rights as they are when it starts, and every write needs the right the user would need in the application.
        If the account is suspended, loses remote execution or leaves the organisation, runs are refused until someone who holds the rights saves the script again.
      </template>
      <template v-else> Runs use that user's rights; saving makes it run as you.</template>
    </p>
  </div>
  <div
    v-else
    class="flex items-start gap-2 rounded-md border border-amber-600/40 bg-amber-500/10 px-3 py-2 text-xs text-amber-900 dark:text-amber-200"
    role="note"
    data-testid="lua-run-as" data-run-as="none"
  >
    <TriangleAlert class="size-3.5 mt-0.5 shrink-0" aria-hidden="true" />
    <p>
      <span class="font-medium">No run-as user: restricted.</span>
      {{ subject === 'schedule' ? 'Neither the schedule nor the script has a run-as user' : 'This script was saved before scripts ran as a user (or by a caller without an account)' }},
      so its runs may change platform-managed machine groups only; other writes are refused.
      Save {{ subject === 'schedule' ? 'the schedule' : 'the script' }} again to make it run as you.
    </p>
  </div>
</template>
