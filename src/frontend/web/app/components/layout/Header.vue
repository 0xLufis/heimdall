<script setup lang="ts">
const route = useRoute()

/**
 * Dynamically generates breadcrumb links based on the current route.
 * Converts URL segments into human-readable titles and constructs their corresponding HREFs.
 * @returns {Array<object>} An array of link objects, each with a `title` and `href`.
 */
function setLinks() {
  // The path only: the query (?sort=status&view=list) and hash are page state, not a breadcrumb level.
  if (route.path === '/') {
    return [{ title: 'Home', href: '/' }]
  }

  const segments = route.path.split('/').filter(item => item !== '')

  const breadcrumbs = segments.map((item, index) => {
    const str = item.replace(/-/g, ' ')
    const title = str
      .split(' ')
      .map(word => word.charAt(0).toUpperCase() + word.slice(1).toLowerCase())
      .join(' ')

    return {
      title,
      href: `/${segments.slice(0, index + 1).join('/')}`,
    }
  })

  return [{ title: 'Home', href: '/' }, ...breadcrumbs]
}

/**
 * Reactive reference to the breadcrumb links, updated whenever the route changes.
 * @type {Ref<Array<{ title: string; href: string }>>}
 */
const links = ref<{
  title: string
  href: string
}[]>(setLinks())

watch(() => route.path, (val) => {
  if (val) {
    links.value = setLinks()
  }
})
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
</script>

<template>
  <header class="sticky top-0 md:peer-data-[variant=inset]:top-2 z-10 h-(--header-height) flex items-center gap-4 border-b bg-background px-4 md:px-6 md:rounded-tl-xl md:rounded-tr-xl">
    <div class="w-full flex items-center gap-4 h-4">
      <SidebarTrigger />
      <Separator orientation="vertical" />
      <BaseBreadcrumbCustom :links="links" />
    </div>
    <div class="ml-auto flex items-center gap-2">
      <slot />
      <LanguageSwitcher />
    </div>
  </header>
</template>

<style scoped>

</style>
