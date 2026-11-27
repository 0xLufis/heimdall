# Translating the web app

The web app (`src/frontend/web`) speaks English and Hungarian. The language switch is in the header, in *Settings*
and on the station terminal (kiosk); the choice is kept in the browser (`localStorage` `heimdall_locale`), a
Hungarian browser without a stored choice starts in Hungarian, and `<html lang>` follows the choice. Switching
changes the page in place, without a reload.

Translated so far: the frame (sidebar, breadcrumb, tab titles), tickets (with templates and the monitor), inventory
(with templates, document import and intake), the kiosk, the dashboard home page, escalations, the task board, the
sign-in pages, the landing page and the offline banner, machines (list, station page with its tabs, 3D twin), machine
groups, the plant map, the telemetry live page (without its alert rules tab), the client PC list, the personnel
groups and dedications pages, the delegations page frame (its editor is still English), user settings (without the
security tab) and help, plus the shared page parts they use (page and empty states, tables, confirm dialogs, role
names, backend error messages).

The administrator pages stay English for now, on purpose: Lua scripts, Template Studio, agent plugins, integrations,
users, organisations, security groups, PKI, system settings, Identity Studio, and the telemetry templates designer.
Translating them is a later decision. Terms: [TRANSLATION_GLOSSARY.md](TRANSLATION_GLOSSARY.md).

## How it works

* Messages live in `app/locales/<language>/<area>.json`: `common` (buttons, states, time words), `nav` (sidebar and
  breadcrumb), `tickets`, `inventory`, `kiosk`. The file name is the first part of the key: `tickets.json` holds
  `tickets.*`. Further areas: `dashboard`, `escalations`, `tasks`, `auth`, `machines`, `groups`, `map`, `clients`,
  `telemetry`, `people`, `settings`, `help`. `app/locales/index.ts` lists the files.
* English is the source language. Every key exists in English, and keys are typed against it: a misspelt key fails
  `vue-tsc`.
* `useAppI18n()` (`app/composables/useAppI18n.ts`) is the helper. There is no vue-i18n and no `@nuxtjs/i18n`.
* A key Hungarian lacks shows the English text (a console warning in dev builds).
* Server-provided text (ticket titles, comments, names) is shown as the server sends it. Where the server sends a
  code or a fixed sentence, the UI shows it in the current language instead:
  * **Error messages**: `translatedApiErrorMessage()` in `utils/fetchError.ts` maps the backend's `ErrorCode`
    (`codeName` of the `ApiError` body) to `common.apiError.*`; `fetchErrorMessage` and `backendErrorMessage` use
    it. A code whose server message is often specific is translated only when the server sent its default text, and
    an unknown code keeps the server message. English always shows the server's sentence.
  * **Role names**: `localizedRoleLabel(role)` (`utils/roleDisplay.ts`, `common.roles.*`). `roleLabel` stays the
    English catalogue name for the BFF and policy texts.
  * **Escalation targets**: `localizedTargetLabel()` / `localizedStoredTargetLabel()` (`utils/escalationMatrix.ts`)
    replace a role target's default English label ("Shift leader") with the translated role; level names and custom
    labels are stored names and stay.
  * **Ticket history**: fixed backend notes ("Resolved with closing note", "Handed over", the acknowledgement title)
    are mapped by field and exact text in `utils/ticketHistory.ts`; notes with run-time parts stay as stored.
  * **Ticket text the app generates**: the station terminal's dispatch (title `[ERR-…] <fault label>`, the fault's
    description, `Operator note: …`) and the QR phone page's station check-in (*Technician On-Site Check-In:
    {station}*, *Physical QR scan check-in verified by {name}.*) are stored in English, so a plant's tickets read the
    same in reports, search and Lua whatever language the operator's screen had. `ticketTitleText()` and
    `ticketDescriptionText()` (`utils/ticketGeneratedText.ts`) recognise exactly that text (kiosk tickets by their
    originator `TerminalKiosk`, the check-in as a manual ticket) and show it in the reader's language; the operator's
    typed note, a title edited later and text a Lua script or the machine wrote stay as stored. The kiosk takes the
    English text it sends from `locales/en/kiosk.json`, so a changed English label changes what new tickets store and
    what is recognised together (tickets stored with the old label then show as stored). Use these helpers wherever a
    ticket's title or description is shown.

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
* **Nouns passed into shared sentences** (`PageState` `entity`, `ListEmptyState` `noun`) are translated by the
  caller. English wants the form its sentence needs (a plural for `noun`); the Hungarian sentences are written so the
  noun stays singular nominative (*Még nincs alkatrész.*, *Nem található ilyen beszállító*).
* **Length**: Hungarian is often longer. Check buttons, chips and table headers at the narrowest width the page
  supports (420 px for the kiosk and phone pages).

## Guards

`tests/frontend/unit/LocaleSync.test.ts` fails when

* Hungarian misses an English key or has one English does not, or uses other `{parameters}`;
* a Hungarian text equals the English one without being listed in `same-as-english.json`;
* the code names a key (`t('…')`) that does not exist;
* a converted component has a literal word left in its template (text or a `placeholder`, `title`, `label`,
  `aria-label`, `alt`, `tooltip`, `description`, `caption`, `empty`, `entity`, `noun`, `next-step`, `back-label`,
  `subtitle`, `hint`, `confirm-label`, `cancel-label` attribute) or a literal toast text in its script. A component counts as converted
  once it carries the comment `// i18n: every user-visible text goes through t()`. Abbreviations allowed everywhere
  are listed in the test; a file may allow more with `// i18n-allow: Word, Other`;
* a page or component of a translated area (listed in the test, `TRANSLATED_AREA_FILES`) lost its marker.

Tests run in English (the default locale), so existing tests that assert English text keep working.

## Adding a language

1. Add the code to `SupportedLocale`, `SUPPORTED_LOCALES` and `INTL_LOCALE` in `useAppI18n.ts`.
2. Copy `app/locales/en/` to `app/locales/<code>/`, translate it, and add the files to `app/locales/index.ts`.
3. Extend `LocaleSync.test.ts` to compare the new language with English, and `same-as-english.json` per language.
4. Write a glossary for it next to the Hungarian one.
