// ESLint flat config for the Nuxt app and the BFF (`bun run lint`, `just lint-frontend`).
// Built on @nuxt/eslint-config (the rule set behind the @nuxt/eslint module) without the module itself,
// so `nuxt dev` and `nuxi prepare` never depend on the linter.
//
// ESLint is also the formatter (`bun run format`, `just fmt`; docs/guide/LINT_AND_FORMAT.md): the stylistic preset
// fixes indentation, quotes, semicolons, commas and spacing. It does not reflow code: the rules that would break a
// packed literal, a one-line `case` or a multi-attribute tag over several lines are off, because the code base
// is written densely on purpose (a Prettier trial rewrote 814 files). There is no Prettier configuration.
import { createConfigForNuxt } from '@nuxt/eslint-config/flat'

export default createConfigForNuxt({
  features: { stylistic: { semi: false, quotes: 'single', indent: 2, commaDangle: 'never', braceStyle: '1tbs', arrowParens: false }, typescript: true },
  dirs: { src: ['./app'] }
})
  .append({
    ignores: ['.nuxt/**', '.output/**', 'node_modules/**', 'test-results/**', 'playwright-report/**', 'public/**']
  })
  .append({
    name: 'heimdall/conservative',
    rules: {
      // Ordering and line-breaking rules: they reflow dense code (see the header).
      'vue/attributes-order': 'off',
      'vue/html-self-closing': 'off',
      'vue/first-attribute-linebreak': 'off',
      'vue/max-attributes-per-line': 'off',
      'vue/singleline-html-element-content-newline': 'off',
      'vue/multiline-html-element-content-newline': 'off',
      'vue/html-closing-bracket-newline': 'off',
      '@stylistic/max-statements-per-line': 'off',
      '@stylistic/operator-linebreak': 'off',
      '@stylistic/multiline-ternary': 'off',
      '@stylistic/indent-binary-ops': 'off',
      // Opinionated rewrites with no gain here: quoting every key once one needs quotes, and commas between the
      // members of inline types.
      '@stylistic/quote-props': 'off',
      '@stylistic/member-delimiter-style': 'off',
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
        ignoreRestSiblings: true
      }]
    }
  })
