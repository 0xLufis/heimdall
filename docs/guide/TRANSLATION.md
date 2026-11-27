# Translating the web app

The web app (`src/frontend/web`) speaks English and Hungarian. The language switch is in the header, in *Settings*
and on the station terminal (kiosk); the choice is kept in the browser (`localStorage` `heimdall_locale`), a
Hungarian browser without a stored choice starts in Hungarian, and `<html lang>` follows the choice. Switching
changes the page in place, without a reload.

Translated so far: the frame (sidebar, breadcrumb, tab titles), tickets, inventory and the kiosk. Other pages are
still English. Terms: [TRANSLATION_GLOSSARY.md](TRANSLATION_GLOSSARY.md).

## How it works

* Messages live in `app/locales/<language>/<area>.json`: `common` (buttons, states, time words), `nav` (sidebar and
  breadcrumb), `tickets`, `inventory`, `kiosk`. The file name is the first part of the key: `tickets.json` holds
  `tickets.*`. `app/locales/index.ts` lists the files.
* English is the source language. Every key exists in English, and keys are typed against it: a misspelt key fails
  `vue-tsc`.
* `useAppI18n()` (`app/composables/useAppI18n.ts`) is the helper. There is no vue-i18n and no `@nuxtjs/i18n`.
* A key Hungarian lacks shows the English text (a console warning in dev builds).
* Server-provided text (ticket titles, comments, names, most error messages) is shown as the server sends it.

## Adding a string

1. Add the key with its English text to `app/locales/en/<area>.json` and its Hungarian text to
   `app/locales/hu/<area>.json`, using the glossary's terms.
2. Use it in the component:

   ```vue
   <script setup lang="ts">
   import { useAppI18n } from '~/composables/useAppI18n'
   const { t, tEnum } = useAppI18n()
   </script>

   <template>
     <h1>{{ t('tickets.page.title') }}</h1>
     <Button :aria-label="t('common.actions.close')">…</Button>
     <span>{{ tEnum('tickets.status', ticket.status) }}</span>
   </template>
   ```

3. Text built in the script must be computed where it is used (a `computed`, or a function the template calls), not
   once at setup: otherwise it keeps the language it was built in.

Rules:

* **Parameters** are named: `"Acknowledged by {name}"` with `t('…', { name })`. Hungarian may move them.
* **Counts**: a message with a count is an object of plural forms, chosen by `count`:
  `{ "one": "{count} ticket", "other": "{count} tickets" }` in English, `{ "other": "{count} hibajegy" }` in
  Hungarian (no plural after a numeral).
* **Enum values** from the API (status, priority, condition, ...) get a label map in the area's file
  (`"status": { "InProgress": "In progress" }`) and are shown with `tEnum(prefix, value)`; a value without a label
  falls back to the generic English label. The value sent to the API never changes.
* **Dates** use `utils/dateFormat.ts` (one format for every language; its weekdays and relative times are
  translated). Numbers and currency: `formatNumber`, `formatCurrency` of the composable.
* **Same text in both languages** (an abbreviation, a product name): list the key in
  `app/locales/same-as-english.json`, or the guard test fails.
* **Length**: Hungarian is often longer. Check buttons, chips and table headers at the narrowest width the page
  supports (420 px for the kiosk and phone pages).

## Guards

`tests/frontend/unit/LocaleSync.test.ts` fails when

* Hungarian misses an English key or has one English does not, or uses other `{parameters}`;
* a Hungarian text equals the English one without being listed in `same-as-english.json`;
* the code names a key (`t('…')`) that does not exist;
* a converted component has a literal word left in its template (text or a `placeholder`, `title`, `label`,
  `aria-label`, `alt`, `tooltip` attribute) or a literal toast text in its script. A component counts as converted
  once it carries the comment `// i18n: every user-visible text goes through t()`. Abbreviations allowed everywhere
  are listed in the test; a file may allow more with `// i18n-allow: Word, Other`.

Tests run in English (the default locale), so existing tests that assert English text keep working.

## Adding a language

1. Add the code to `SupportedLocale`, `SUPPORTED_LOCALES` and `INTL_LOCALE` in `useAppI18n.ts`.
2. Copy `app/locales/en/` to `app/locales/<code>/`, translate it, and add the files to `app/locales/index.ts`.
3. Extend `LocaleSync.test.ts` to compare the new language with English, and `same-as-english.json` per language.
4. Write a glossary for it next to the Hungarian one.
