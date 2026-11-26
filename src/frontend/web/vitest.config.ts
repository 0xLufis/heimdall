import { defineConfig } from 'vitest/config'
import vue from '@vitejs/plugin-vue'
import path from 'path'

export default defineConfig({
  plugins: [vue()],
  // Unit tests run the dev build (the dev routes and gates are under test); the production build's lack of
  // them is checked on the real `.output` (`just check-release-frontend`).
  define: {
    __HEIMDALL_DEV__: 'true'
  },
  server: {
    fs: {
      allow: ['../../..']
    }
  },
  resolve: {
    alias: {
      '@vue/test-utils': path.resolve(__dirname, './node_modules/@vue/test-utils'),
      vue: path.resolve(__dirname, './node_modules/vue'),
      'vue-router': path.resolve(__dirname, './node_modules/vue-router'),
      // Tests outside this folder mock it (`vi.mock('vue-sonner')`); the alias makes their id the one the app imports.
      // Before `vue-sonner`: the folder alias below would otherwise swallow the package's `./style.css` export.
      'vue-sonner/style.css': path.resolve(__dirname, './node_modules/vue-sonner/lib/index.css'),
      'vue-sonner': path.resolve(__dirname, './node_modules/vue-sonner'),
      '~': path.resolve(__dirname, './app'),
      '@': path.resolve(__dirname, './app'),
      '~~': path.resolve(__dirname, '.'),
      '@@': path.resolve(__dirname, '.')
    }
  },
  test: {
    environment: 'jsdom',
    setupFiles: [path.resolve(__dirname, './vitest.setup.ts')],
    include: ['tests/**/*.test.ts', '../../../tests/frontend/unit/**/*.test.ts'],
    clearMocks: true,
    restoreMocks: true
  }
})
