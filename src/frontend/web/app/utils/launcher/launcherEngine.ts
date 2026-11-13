import type { LauncherGroup, LauncherMatchContext, LauncherProvider, LauncherQuery, LauncherResult } from '~/types/launcher'
import { GLOBAL_GROUP_LIMIT, SCOPED_GROUP_LIMIT, orderGroups, rankResult } from './launcherRanking'

/**
 * Query runner of the launcher (Vue-free, unit-tested).
 *
 * On every query change: the previous run is aborted (its AbortController), local providers answer
 * at once, remote providers run after a short debounce (~120 ms) with the new run's abort signal
 * and stream in as each one answers. Until a remote provider has answered, its results for the
 * previous query stay visible when they still match the new text (re-ranked, without the server's
 * own score), so typing does not make the list flicker. A scope change starts from scratch.
 *
 * The engine owns no reactive state: it reports every new state through `onChange`, and the
 * composable puts that into one shallow ref.
 */

export const REMOTE_DEBOUNCE_MS = 120

export interface LauncherEngineState {
  query: LauncherQuery
  groups: LauncherGroup[]
  /** Remote providers of the current query that have not answered yet. */
  pending: number
  /** Labels of providers that failed for the current query. */
  failed: string[]
}

export interface LauncherEngineOptions {
  providers: () => readonly LauncherProvider[]
  /** Match context of the current run (frecency, current page ...), without `scoped`. */
  context: () => Omit<LauncherMatchContext, 'scoped'>
  onChange: (state: LauncherEngineState) => void
  debounceMs?: number
  setTimer?: (fn: () => void, ms: number) => unknown
  clearTimer?: (handle: unknown) => void
}

interface ProviderAnswer {
  results: LauncherResult[]
  /** Results of an earlier query, shown until the provider answers the current one. */
  stale: boolean
}

export function providerAnswers(provider: LauncherProvider, query: LauncherQuery): boolean {
  if (query.scope) return provider.scope === query.scope
  if (provider.scopedOnly) return false
  return query.text.length >= (provider.minQueryLength ?? 0)
}

export function createLauncherEngine(options: LauncherEngineOptions) {
  const debounceMs = options.debounceMs ?? REMOTE_DEBOUNCE_MS
  const setTimer = options.setTimer ?? ((fn, ms) => setTimeout(fn, ms))
  const clearTimer = options.clearTimer ?? (handle => clearTimeout(handle as ReturnType<typeof setTimeout>))

  let controller: AbortController | null = null
  let timer: unknown = null
  let query: LauncherQuery = { raw: '', text: '', scope: null }
  let answers = new Map<string, ProviderAnswer>()
  let pending = 0
  let failed: string[] = []
  let disposed = false

  const matchContext = (): LauncherMatchContext => ({ ...options.context(), scoped: !!query.scope })

  const emit = () => {
    if (disposed) return
    const context = matchContext()
    const providers = options.providers()
    const groups: Array<LauncherGroup & { order: number }> = []
    for (const provider of providers) {
      const answer = answers.get(provider.id)
      if (!answer) continue
      const ranked: LauncherResult[] = []
      for (const result of answer.results) {
        const r = rankResult(result, provider, { text: query.text, requireTextMatch: answer.stale, frecency: context.frecency })
        if (r) ranked.push(r)
      }
      if (ranked.length === 0) continue
      groups.push({
        providerId: provider.id,
        label: provider.label,
        results: ranked,
        order: provider.order,
        showAllRoute: query.text ? provider.showAllRoute?.(query) : undefined
      })
    }
    const limit = query.scope ? SCOPED_GROUP_LIMIT : GLOBAL_GROUP_LIMIT
    options.onChange({ query, groups: orderGroups(groups, limit), pending, failed: [...failed] })
  }

  const runEmptyState = () => {
    const context = matchContext()
    const next = new Map<string, ProviderAnswer>()
    for (const provider of options.providers()) {
      // Scope-only providers (help) stay out; unscoped empty-state providers (recent) are in.
      if ((provider.scopedOnly && provider.scope) || !provider.emptyState) continue
      try {
        next.set(provider.id, { results: provider.emptyState(context), stale: false })
      } catch {
        // A broken provider must not take the launcher down.
      }
    }
    answers = next
  }

  const isPromise = (value: unknown): value is Promise<LauncherResult[]> =>
    !!value && typeof (value as Promise<unknown>).then === 'function'

  /** Calls one provider; a synchronous answer is stored at once, a promise streams in later. */
  const callProvider = (provider: LauncherProvider, run: LauncherQuery, signal: AbortSignal) => {
    let answer: LauncherResult[] | Promise<LauncherResult[]>
    try {
      answer = provider.match(run, signal, matchContext())
    } catch {
      answers.delete(provider.id)
      failed.push(provider.label)
      return
    }
    if (!isPromise(answer)) {
      answers.set(provider.id, { results: answer, stale: false })
      return
    }
    pending++
    answer.then(
      (results) => {
        if (signal.aborted) return
        answers.set(provider.id, { results: Array.isArray(results) ? results : [], stale: false })
      },
      () => {
        if (signal.aborted) return
        answers.delete(provider.id)
        failed.push(provider.label)
      }
    ).finally(() => {
      if (signal.aborted) return
      pending--
      emit()
    })
  }

  const setQuery = (next: LauncherQuery) => {
    if (disposed) return
    const scopeChanged = next.scope !== query.scope
    const wasEmpty = !query.text
    query = next
    controller?.abort()
    if (timer !== null) clearTimer(timer)
    timer = null
    controller = new AbortController()
    const signal = controller.signal
    pending = 0
    failed = []

    if (!next.scope && !next.text) {
      runEmptyState()
      emit()
      return
    }

    const providers = options.providers().filter(p => providerAnswers(p, next))
    const keep = new Map<string, ProviderAnswer>()
    if (!scopeChanged && !wasEmpty) {
      // Remote results of the previous query stay until their provider answers again.
      for (const provider of providers) {
        const previous = answers.get(provider.id)
        if (provider.remote && previous) keep.set(provider.id, { results: previous.results, stale: true })
      }
    }
    answers = keep

    const remote: LauncherProvider[] = []
    for (const provider of providers) {
      // A remote provider with nothing to search for answers locally (recent items) at once.
      if (provider.remote && next.text) remote.push(provider)
      else callProvider(provider, next, signal)
    }
    // Waiting for the debounce counts as pending, so the spinner shows from the first keystroke.
    pending += remote.length
    emit()

    if (remote.length === 0) return
    const start = () => {
      timer = null
      if (signal.aborted) return
      pending -= remote.length
      for (const provider of remote) callProvider(provider, next, signal)
      emit()
    }
    timer = setTimer(start, debounceMs)
  }

  /** Re-ranks the current answers (e.g. after the frecency store loaded) without asking again. */
  const refresh = () => emit()

  const dispose = () => {
    disposed = true
    controller?.abort()
    if (timer !== null) clearTimer(timer)
    timer = null
  }

  return { setQuery, refresh, dispose, getQuery: () => query }
}

export type LauncherEngine = ReturnType<typeof createLauncherEngine>
