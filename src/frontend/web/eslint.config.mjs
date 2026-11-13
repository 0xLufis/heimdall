// ESLint flat config for the Nuxt app and the BFF (`bun run lint`, `just lint-frontend`).
// Built on @nuxt/eslint-config (the rule set behind the @nuxt/eslint module) without the module itself,
// so `nuxt dev` and `nuxi prepare` never depend on the linter. Correctness rules only: no stylistic preset,
// no formatter, and the formatting-only Vue / import rules of the recommended sets are switched off.
import { createConfigForNuxt } from '@nuxt/eslint-config/flat'

export default createConfigForNuxt({
  features: { stylistic: false, typescript: true },
  dirs: { src: ['./app'] },
})
  .append({
    ignores: ['.nuxt/**', '.output/**', 'node_modules/**', 'test-results/**', 'playwright-report/**', 'public/**'],
  })
  .append({
    name: 'heimdall/conservative',
    rules: {
      // Formatting / ordering only: not worth the churn.
      'vue/attributes-order': 'off',
      'vue/html-self-closing': 'off',
      'vue/first-attribute-linebreak': 'off',
      'vue/attribute-hyphenation': 'off',
      'vue/v-on-event-hyphenation': 'off',
      'import/first': 'off',
      '@typescript-eslint/unified-signatures': 'off',
      // Vue 3 allows several roots and comments around them.
      'vue/no-multiple-template-root': 'off',
      // Optional props without a default are `undefined`, which the code handles.
      'vue/require-default-prop': 'off',
      // `delete record[key]` on Record<string, T> maps is the idiom used throughout.
      '@typescript-eslint/no-dynamic-delete': 'off',
      // A swallowed error says why (a comment) or is logged.
      'no-empty': 'error',
      // console.warn / error / info carry a `[Tag]` prefix; console.log is debugging left behind.
      'no-console': ['error', { allow: ['warn', 'error', 'info', 'trace'] }],
      // Tracked, not blocking: the count only goes down (see CHANGELOG).
      '@typescript-eslint/no-explicit-any': 'warn',
      '@typescript-eslint/no-unused-vars': ['error', {
        args: 'after-used',
        argsIgnorePattern: '^_',
        varsIgnorePattern: '^_',
        caughtErrors: 'none',
        ignoreRestSiblings: true,
      }],
    },
  })
