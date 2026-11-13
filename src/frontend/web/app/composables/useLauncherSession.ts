import { computed, onScopeDispose, ref, shallowRef, watch, type Ref } from 'vue'
import type {
  LauncherAction, LauncherGroup, LauncherMatchContext, LauncherProvider, LauncherResult, LauncherRunContext, LauncherScopeId
} from '~/types/launcher'
import { createLauncherEngine, type LauncherEngineState } from '~/utils/launcher/launcherEngine'
import { completeKeyword, detectScopeKeyword, parseLauncherQuery, scopeById } from '~/utils/launcher/launcherQuery'
import { flattenGroups } from '~/utils/launcher/launcherRanking'

/**
 * One open launcher: the input, its scope chip, the streamed result groups, the selection, the
 * action panel and the keyboard model. The panel component renders it; everything that leaves the
 * launcher (navigation, clipboard, requests, closing) comes in through `effects`, so the session
 * runs the same in the app and in component tests.
 *
 * Results live in one shallow ref and are replaced as a whole when an answer streams in; nothing
 * per result is reactive, so live traffic elsewhere on the page never re-renders the list.
 */

/** Visible results Alt+1..9 can pick. */
export const MAX_QUICK_PICK = 9

export interface LauncherEffects {
  navigate: LauncherRunContext['navigate']
  copy: LauncherRunContext['copy']
  notify: LauncherRunContext['notify']
  request: LauncherRunContext['request']
  close: () => void
  /** A result was acted on (frecency). */
  picked?: (result: LauncherResult) => void
}

export interface LauncherSessionOptions {
  providers: Ref<readonly LauncherProvider[]>
  context: () => Omit<LauncherMatchContext, 'scoped'>
  effects: LauncherEffects
  debounceMs?: number
}

/** "Pick a station, then run its action X" (commands that need an argument). */
export interface LauncherPick {
  scope: LauncherScopeId
  actionId: string
  label: string
}

export function useLauncherSession(options: LauncherSessionOptions) {
  const raw = ref('')
  const scope = ref<LauncherScopeId | null>(null)
  const pick = ref<LauncherPick | null>(null)
  const state = shallowRef<LauncherEngineState>({ query: { raw: '', text: '', scope: null }, groups: [], pending: 0, failed: [] })
  const activeIndex = ref(0)
  const actionPanelOpen = ref(false)
  const actionIndex = ref(0)
  const qr = shallowRef<{ text: string; title: string } | null>(null)
  /** The user moved the selection since the query changed: streamed results keep it on its row. */
  let userMoved = false
  let activeId: string | null = null

  const groups = computed<LauncherGroup[]>(() => state.value.groups)
  const results = computed(() => flattenGroups(state.value.groups))
  const active = computed<LauncherResult | null>(() => results.value[activeIndex.value] ?? null)
  const activeGroup = computed(() => (active.value ? groups.value.find(g => g.results.includes(active.value!)) ?? null : null))
  const loading = computed(() => state.value.pending > 0)
  const scopeInfo = computed(() => scopeById(scope.value))

  /** Entries of the action panel: the result's actions, plus "Show all" of its group. */
  const panelActions = computed<LauncherAction[]>(() => {
    const result = active.value
    if (!result) return []
    const showAll = activeGroup.value?.showAllRoute
    return showAll
      ? [...result.actions, { id: 'show-all', label: `Show all ${activeGroup.value!.label.toLowerCase()} results`, icon: 'i-lucide-list', route: showAll }]
      : result.actions
  })

  const engine = createLauncherEngine({
    providers: () => options.providers.value,
    context: options.context,
    debounceMs: options.debounceMs,
    onChange: (next) => {
      state.value = next
      const list = flattenGroups(next.groups)
      if (userMoved && activeId) {
        const index = list.findIndex(r => r.id === activeId)
        activeIndex.value = index >= 0 ? index : Math.min(activeIndex.value, Math.max(0, list.length - 1))
      } else {
        // The best hit stays pre-selected while results stream in.
        activeIndex.value = 0
      }
      activeId = list[activeIndex.value]?.id ?? null
      if (actionPanelOpen.value && !list.some(r => r.id === activeId)) actionPanelOpen.value = false
    }
  })
  onScopeDispose(() => engine.dispose())

  const runQuery = () => {
    userMoved = false
    actionPanelOpen.value = false
    qr.value = null
    engine.setQuery(parseLauncherQuery(raw.value, scope.value))
  }

  // A typed keyword (`t `, `>`, `=` ...) becomes the scope chip.
  watch(raw, (value) => {
    if (!scope.value) {
      const detected = detectScopeKeyword(value)
      if (detected) {
        scope.value = detected.scope
        raw.value = detected.rest
        return
      }
    }
    runQuery()
  })
  watch(scope, runQuery)

  /** Replaces input and scope (re-runs the query). */
  const setQuery = (value: string, nextScope: LauncherScopeId | null = scope.value) => {
    if (nextScope !== scope.value) {
      scope.value = nextScope
      // The scope watcher runs the query; make sure the raw value is in place first.
      raw.value = value
      return
    }
    if (raw.value === value) runQuery()
    else raw.value = value
  }

  const reset = (initialRaw = '', initialScope: LauncherScopeId | null = null) => {
    pick.value = null
    qr.value = null
    actionPanelOpen.value = false
    const unchanged = initialScope === scope.value && initialRaw === raw.value
    scope.value = initialScope
    raw.value = initialRaw
    // Neither watcher fires when nothing changed (reopening the empty launcher): run it here.
    if (unchanged) runQuery()
  }

  const select = (index: number) => {
    const count = results.value.length
    if (count === 0) return
    activeIndex.value = ((index % count) + count) % count
    activeId = results.value[activeIndex.value]?.id ?? null
    userMoved = true
  }

  const move = (delta: number) => {
    if (actionPanelOpen.value) {
      const count = panelActions.value.length
      if (count > 0) actionIndex.value = ((actionIndex.value + delta) % count + count) % count
      return
    }
    select(activeIndex.value + delta)
  }

  const runContext = (): LauncherRunContext => ({
    navigate: options.effects.navigate,
    copy: options.effects.copy,
    notify: options.effects.notify,
    request: options.effects.request,
    setQuery: (value, nextScope) => {
      pick.value = null
      setQuery(value, nextScope === undefined ? scope.value : nextScope)
    },
    pickEntity: (pickScope, actionId, label) => {
      pick.value = { scope: pickScope, actionId, label }
      setQuery('', pickScope)
    },
    showQr: (text, title) => {
      qr.value = { text, title }
      actionPanelOpen.value = false
    },
    close: options.effects.close
  })

  /** Runs one action of a result; closes the launcher unless the action keeps it open. */
  const runAction = async (result: LauncherResult, action: LauncherAction | undefined, how: { newTab?: boolean } = {}) => {
    if (!action) return
    const ctx = runContext()
    if (action.route) await ctx.navigate(action.route, { newTab: how.newTab || action.newTab })
    else if (action.copy !== undefined) await ctx.copy(action.copy, action.label)
    if (action.run) await action.run(ctx)
    if (!action.keepOpen) {
      options.effects.picked?.(result)
      pick.value = null
      options.effects.close()
    }
  }

  /** Enter: the primary action, or the picked command's action while asking for an argument. */
  const runPrimary = (result: LauncherResult | null = active.value, how: { newTab?: boolean } = {}) => {
    if (!result) return
    const pending = pick.value
    const action = pending && result.kind !== 'help' ? result.actions.find(a => a.id === pending.actionId) ?? result.actions[0] : result.actions[0]
    if (how.newTab) {
      const routed = action?.route ? action : result.actions.find(a => a.route)
      return routed ? runAction(result, routed, { newTab: true }) : undefined
    }
    return runAction(result, action)
  }

  const runSecondary = () => {
    const result = active.value
    if (result) return runAction(result, result.actions[1] ?? result.actions[0])
  }

  const openActionPanel = () => {
    if (!active.value || panelActions.value.length === 0) return
    actionIndex.value = 0
    actionPanelOpen.value = true
    qr.value = null
  }

  const closeActionPanel = () => {
    actionPanelOpen.value = false
  }

  const runPanelAction = (index = actionIndex.value) => {
    const result = active.value
    const action = panelActions.value[index]
    if (result && action) return runAction(result, action)
  }

  /** Tab: complete a keyword, then a help row's completion, else open the action panel. */
  const tab = () => {
    if (!scope.value) {
      const completed = completeKeyword(raw.value)
      if (completed) {
        scope.value = completed
        raw.value = ''
        return
      }
    }
    const completion = active.value?.completion
    if (completion !== undefined) {
      if (scope.value === 'help') scope.value = null
      raw.value = completion
      return
    }
    if (actionPanelOpen.value) closeActionPanel()
    else openActionPanel()
  }

  /** Backspace in an empty input: leave the argument pick, then the scope. Returns true when handled. */
  const backspaceOnEmpty = (): boolean => {
    if (raw.value !== '') return false
    if (pick.value) {
      pick.value = null
      scope.value = null
      return true
    }
    if (scope.value) {
      scope.value = null
      return true
    }
    return false
  }

  /** Esc: closes the action panel or the QR code first. True when it was consumed. */
  const escape = (): boolean => {
    if (actionPanelOpen.value) {
      closeActionPanel()
      return true
    }
    if (qr.value) {
      qr.value = null
      return true
    }
    return false
  }

  /** The keyboard model of the input. Returns true when the key was handled. */
  const handleKey = (e: KeyboardEvent): boolean => {
    const mod = e.ctrlKey || e.metaKey
    switch (e.key) {
      case 'ArrowDown':
        move(1)
        return true
      case 'ArrowUp':
        move(-1)
        return true
      case 'PageDown':
        if (!actionPanelOpen.value) select(Math.min(results.value.length - 1, activeIndex.value + 5))
        return true
      case 'PageUp':
        if (!actionPanelOpen.value) select(Math.max(0, activeIndex.value - 5))
        return true
      case 'Enter':
        if (e.isComposing) return false
        if (actionPanelOpen.value) void runPanelAction()
        else if (mod) void runPrimary(active.value, { newTab: true })
        else if (e.shiftKey) void runSecondary()
        else void runPrimary()
        return true
      case 'Tab':
        if (e.shiftKey) {
          if (actionPanelOpen.value) closeActionPanel()
          return true
        }
        tab()
        return true
      case 'Backspace':
        return !mod && backspaceOnEmpty()
      case 'Escape':
        return escape()
    }
    if (e.ctrlKey && !e.metaKey && (e.key === 'n' || e.key === 'p')) {
      move(e.key === 'n' ? 1 : -1)
      return true
    }
    if (mod && e.key === '.') {
      if (actionPanelOpen.value) closeActionPanel()
      else openActionPanel()
      return true
    }
    // Alt+1..9 (by code: Alt changes the produced character on some layouts).
    const digit = /^Digit([1-9])$/.exec(e.code)
    if (e.altKey && !mod && digit) {
      const result = results.value[Number(digit[1]) - 1]
      if (result) void runPrimary(result)
      return true
    }
    return false
  }

  return {
    raw, scope, scopeInfo, pick, state, groups, results, active, activeIndex, loading, qr,
    actionPanelOpen, actionIndex, panelActions,
    setQuery, reset, select, move, runAction, runPrimary, runSecondary, openActionPanel, closeActionPanel,
    runPanelAction, tab, backspaceOnEmpty, escape, handleKey,
    refresh: () => engine.refresh()
  }
}

export type LauncherSession = ReturnType<typeof useLauncherSession>
