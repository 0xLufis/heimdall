<script setup lang="ts">
/** A person's initials in a small round avatar (board cards, overview rows); the name is its accessible label. */
import { Avatar, AvatarFallback } from '~/components/ui/avatar'
import { initialsOf } from '~/utils/taskAssignee'

withDefaults(defineProps<{ name: string; size?: 'xs' | 'sm' }>(), { size: 'xs' })
</script>

<template>
  <Avatar :class="size === 'xs' ? 'size-4 text-[0.5rem]' : 'size-6 text-2xs'" class="border border-border" :title="name" role="img" :aria-label="name">
    <AvatarFallback class="bg-muted font-semibold text-foreground">{{ initialsOf(name) }}</AvatarFallback>
  </Avatar>
</template>
