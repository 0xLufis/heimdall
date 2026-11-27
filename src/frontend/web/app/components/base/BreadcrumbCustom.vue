<script setup lang="ts">
import { computed } from 'vue'
import { ChevronLeft } from 'lucide-vue-next'
import { useAppI18n } from '~/composables/useAppI18n'

const { t } = useAppI18n()

interface Links {
  title: string
  href: string
}
const props = withDefaults(defineProps<{
  links: Links[]
  separator?: string
}>(), {
  separator: 'i-lucide-chevron-right'
})

// Below `sm` the trail does not fit the header: it shows a back arrow to the parent level and the current level only,
// on one line (the full trail wrapped to three lines and pushed "Home > Dashboard" above the header).
const parent = computed(() => props.links.length > 1 ? props.links[props.links.length - 2] : null)
</script>

<template>
  <Breadcrumb class="min-w-0">
    <BreadcrumbList class="flex-nowrap min-w-0">
      <BreadcrumbItem v-if="parent" class="sm:hidden shrink-0">
        <BreadcrumbLink as-child>
          <NuxtLink :to="parent.href" :aria-label="t('nav.frame.backTo', { title: parent.title })" :title="parent.title" data-testid="breadcrumb-back">
            <ChevronLeft class="size-4" aria-hidden="true" />
          </NuxtLink>
        </BreadcrumbLink>
      </BreadcrumbItem>
      <template v-for="(link, index) in links" :key="index">
        <BreadcrumbItem :class="index < links.length - 1 ? 'max-sm:hidden shrink-0' : 'min-w-0'">
          <BreadcrumbLink v-if="index !== links.length - 1" as-child>
            <NuxtLink :to="link.href">
              {{ link.title }}
            </NuxtLink>
          </BreadcrumbLink>
          <BreadcrumbPage v-else class="block truncate" :title="link.title">
            {{ link.title }}
          </BreadcrumbPage>
        </BreadcrumbItem>
        <BreadcrumbSeparator v-if="index < links.length - 1" class="max-sm:hidden">
          <Icon :name="separator" mode="svg" />
        </BreadcrumbSeparator>
      </template>
    </BreadcrumbList>
  </Breadcrumb>
</template>
