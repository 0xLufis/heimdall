/**
 * Calculator and unit conversion of the launcher (Vue-free, unit-tested).
 *
 * `evaluateExpression` is a small recursive-descent parser (no `eval`): numbers, `+ - * / % ^`,
 * parentheses, unary minus, `pi` / `e` and a few functions. `convertUnits` understands
 * "<number> <unit> to|in|-> <unit>" for the units a shop floor uses (pressure, power, torque,
 * flow, length, mass, volume, energy, time, speed, temperature).
 */

const FUNCTIONS: Record<string, (x: number) => number> = {
  sqrt: Math.sqrt,
  abs: Math.abs,
  round: Math.round,
  floor: Math.floor,
  ceil: Math.ceil,
  ln: Math.log,
  log: Math.log10,
  sin: Math.sin,
  cos: Math.cos,
  tan: Math.tan
}

const CONSTANTS: Record<string, number> = { pi: Math.PI, e: Math.E }

type Token = { type: 'num'; value: number } | { type: 'op'; value: string } | { type: 'id'; value: string }

function tokenizeExpression(src: string): Token[] | null {
  const tokens: Token[] = []
  const input = src.replace(/×/g, '*').replace(/÷/g, '/').replace(/\*\*/g, '^')
  let i = 0
  while (i < input.length) {
    const ch = input[i]!
    if (/\s/.test(ch)) { i++; continue }
    const num = /^(\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?/i.exec(input.slice(i))
    if (num) {
      tokens.push({ type: 'num', value: Number(num[0]) })
      i += num[0].length
      continue
    }
    if ('+-*/%^()'.includes(ch)) {
      tokens.push({ type: 'op', value: ch })
      i++
      continue
    }
    const id = /^[a-z]+/i.exec(input.slice(i))
    if (id) {
      tokens.push({ type: 'id', value: id[0].toLowerCase() })
      i += id[0].length
      continue
    }
    return null
  }
  return tokens
}

/** Parses and evaluates an arithmetic expression; null when it is not one (or not finite). */
export function evaluateExpression(src: string): number | null {
  const tokens = tokenizeExpression(src ?? '')
  if (!tokens || tokens.length === 0) return null
  let pos = 0
  const peek = () => tokens[pos]
  const isOp = (value: string) => {
    const t = peek()
    return t?.type === 'op' && t.value === value
  }

  // expr := term (('+' | '-') term)*
  const expr = (): number => {
    let value = term()
    while (isOp('+') || isOp('-')) {
      const op = (tokens[pos++] as { value: string }).value
      const rhs = term()
      value = op === '+' ? value + rhs : value - rhs
    }
    return value
  }
  // term := power (('*' | '/' | '%') power)*
  const term = (): number => {
    let value = power()
    while (isOp('*') || isOp('/') || isOp('%')) {
      const op = (tokens[pos++] as { value: string }).value
      const rhs = power()
      value = op === '*' ? value * rhs : op === '/' ? value / rhs : value % rhs
    }
    return value
  }
  // power := unary ('^' power)?   (right associative)
  const power = (): number => {
    const base = unary()
    if (isOp('^')) {
      pos++
      return Math.pow(base, power())
    }
    return base
  }
  // unary := ('-' | '+') unary | primary
  const unary = (): number => {
    if (isOp('-')) { pos++; return -unary() }
    if (isOp('+')) { pos++; return unary() }
    return primary()
  }
  // primary := number | constant | function '(' expr ')' | '(' expr ')'
  const primary = (): number => {
    const t = tokens[pos++]
    if (!t) throw new Error('unexpected end')
    if (t.type === 'num') return t.value
    if (t.type === 'id') {
      if (t.value in CONSTANTS) return CONSTANTS[t.value]!
      const fn = FUNCTIONS[t.value]
      if (!fn || !isOp('(')) throw new Error('unknown identifier')
      pos++
      const arg = expr()
      if (!isOp(')')) throw new Error('missing )')
      pos++
      return fn(arg)
    }
    if (t.value === '(') {
      const value = expr()
      if (!isOp(')')) throw new Error('missing )')
      pos++
      return value
    }
    throw new Error('unexpected token')
  }

  try {
    const value = expr()
    if (pos !== tokens.length) return null
    return Number.isFinite(value) ? value : null
  } catch {
    return null
  }
}

/**
 * True when the text is worth showing a calculation for in a global (unscoped) query: an
 * arithmetic expression with at least one operator between numbers. Identifiers such as
 * `L01-OP030` or `TKT-000042` contain letters and are left to the search.
 */
export function looksLikeArithmetic(text: string): boolean {
  const t = (text ?? '').trim()
  if (!/\d/.test(t) || !/\d\s*[-+*/%^×÷]\s*[\d(.]|^[(-]|\)/.test(t)) return false
  if (/[a-z]/i.test(t.replace(/\b(pi|e|sqrt|abs|round|floor|ceil|ln|log|sin|cos|tan)\b/gi, ''))) return false
  // Dates (2026-11-13) and similar dash-separated numbers read as identifiers, not subtractions.
  if (/^\d+(-\d+){2,}$/.test(t)) return false
  return evaluateExpression(t) !== null
}

type Dimension = 'length' | 'mass' | 'pressure' | 'power' | 'energy' | 'flow' | 'volume' | 'time' | 'torque' | 'speed' | 'temperature'

interface UnitDef { dimension: Dimension; factor: number; label: string }

/** Factor to the dimension's base unit (m, kg, Pa, W, J, m3/s, m3, s, N*m, m/s). */
const UNITS: Record<string, UnitDef> = {
  um: { dimension: 'length', factor: 1e-6, label: 'µm' },
  'µm': { dimension: 'length', factor: 1e-6, label: 'µm' },
  mm: { dimension: 'length', factor: 1e-3, label: 'mm' },
  cm: { dimension: 'length', factor: 1e-2, label: 'cm' },
  m: { dimension: 'length', factor: 1, label: 'm' },
  km: { dimension: 'length', factor: 1e3, label: 'km' },
  in: { dimension: 'length', factor: 0.0254, label: 'in' },
  inch: { dimension: 'length', factor: 0.0254, label: 'in' },
  ft: { dimension: 'length', factor: 0.3048, label: 'ft' },
  yd: { dimension: 'length', factor: 0.9144, label: 'yd' },
  mi: { dimension: 'length', factor: 1609.344, label: 'mi' },
  mg: { dimension: 'mass', factor: 1e-6, label: 'mg' },
  g: { dimension: 'mass', factor: 1e-3, label: 'g' },
  kg: { dimension: 'mass', factor: 1, label: 'kg' },
  t: { dimension: 'mass', factor: 1e3, label: 't' },
  lb: { dimension: 'mass', factor: 0.45359237, label: 'lb' },
  lbs: { dimension: 'mass', factor: 0.45359237, label: 'lb' },
  oz: { dimension: 'mass', factor: 0.028349523125, label: 'oz' },
  pa: { dimension: 'pressure', factor: 1, label: 'Pa' },
  kpa: { dimension: 'pressure', factor: 1e3, label: 'kPa' },
  mpa: { dimension: 'pressure', factor: 1e6, label: 'MPa' },
  mbar: { dimension: 'pressure', factor: 100, label: 'mbar' },
  bar: { dimension: 'pressure', factor: 1e5, label: 'bar' },
  psi: { dimension: 'pressure', factor: 6894.757293168, label: 'psi' },
  atm: { dimension: 'pressure', factor: 101325, label: 'atm' },
  w: { dimension: 'power', factor: 1, label: 'W' },
  kw: { dimension: 'power', factor: 1e3, label: 'kW' },
  hp: { dimension: 'power', factor: 745.69987158227, label: 'hp' },
  ps: { dimension: 'power', factor: 735.49875, label: 'PS' },
  j: { dimension: 'energy', factor: 1, label: 'J' },
  kj: { dimension: 'energy', factor: 1e3, label: 'kJ' },
  wh: { dimension: 'energy', factor: 3600, label: 'Wh' },
  kwh: { dimension: 'energy', factor: 3.6e6, label: 'kWh' },
  cal: { dimension: 'energy', factor: 4.184, label: 'cal' },
  kcal: { dimension: 'energy', factor: 4184, label: 'kcal' },
  'l/min': { dimension: 'flow', factor: 1e-3 / 60, label: 'l/min' },
  'l/h': { dimension: 'flow', factor: 1e-3 / 3600, label: 'l/h' },
  'm3/h': { dimension: 'flow', factor: 1 / 3600, label: 'm³/h' },
  'm³/h': { dimension: 'flow', factor: 1 / 3600, label: 'm³/h' },
  gpm: { dimension: 'flow', factor: 0.003785411784 / 60, label: 'gpm' },
  ml: { dimension: 'volume', factor: 1e-6, label: 'ml' },
  l: { dimension: 'volume', factor: 1e-3, label: 'l' },
  m3: { dimension: 'volume', factor: 1, label: 'm³' },
  'm³': { dimension: 'volume', factor: 1, label: 'm³' },
  gal: { dimension: 'volume', factor: 0.003785411784, label: 'gal' },
  ms: { dimension: 'time', factor: 1e-3, label: 'ms' },
  s: { dimension: 'time', factor: 1, label: 's' },
  min: { dimension: 'time', factor: 60, label: 'min' },
  h: { dimension: 'time', factor: 3600, label: 'h' },
  d: { dimension: 'time', factor: 86400, label: 'd' },
  nm: { dimension: 'torque', factor: 1, label: 'N·m' },
  'n·m': { dimension: 'torque', factor: 1, label: 'N·m' },
  lbft: { dimension: 'torque', factor: 1.3558179483314, label: 'lbf·ft' },
  'lbf·ft': { dimension: 'torque', factor: 1.3558179483314, label: 'lbf·ft' },
  'm/s': { dimension: 'speed', factor: 1, label: 'm/s' },
  'km/h': { dimension: 'speed', factor: 1 / 3.6, label: 'km/h' },
  mph: { dimension: 'speed', factor: 0.44704, label: 'mph' },
  'm/min': { dimension: 'speed', factor: 1 / 60, label: 'm/min' }
}

const TEMPERATURE: Record<string, { label: string; toK: (v: number) => number; fromK: (k: number) => number }> = {
  c: { label: '°C', toK: v => v + 273.15, fromK: k => k - 273.15 },
  '°c': { label: '°C', toK: v => v + 273.15, fromK: k => k - 273.15 },
  f: { label: '°F', toK: v => (v - 32) * 5 / 9 + 273.15, fromK: k => (k - 273.15) * 9 / 5 + 32 },
  '°f': { label: '°F', toK: v => (v - 32) * 5 / 9 + 273.15, fromK: k => (k - 273.15) * 9 / 5 + 32 },
  k: { label: 'K', toK: v => v, fromK: k => k }
}

export interface UnitConversion {
  value: number
  fromLabel: string
  toLabel: string
  result: number
}

const CONVERSION = /^\s*([-+]?(?:\d+(?:[.,]\d*)?|[.,]\d+))\s*([^\s\d][^\s]*)\s+(?:to|in|->|=>|as)\s+([^\s]+)\s*$/i

/** "10 bar to psi" -> 145.04 psi. Null when the text is no conversion between compatible units. */
export function convertUnits(text: string): UnitConversion | null {
  const match = CONVERSION.exec(text ?? '')
  if (!match) return null
  const value = Number(match[1]!.replace(',', '.'))
  const from = match[2]!.toLowerCase()
  const to = match[3]!.toLowerCase()
  if (!Number.isFinite(value)) return null

  const tFrom = TEMPERATURE[from]
  const tTo = TEMPERATURE[to]
  if (tFrom && tTo) return { value, fromLabel: tFrom.label, toLabel: tTo.label, result: tTo.fromK(tFrom.toK(value)) }

  const uFrom = UNITS[from]
  const uTo = UNITS[to]
  if (!uFrom || !uTo || uFrom.dimension !== uTo.dimension) return null
  return { value, fromLabel: uFrom.label, toLabel: uTo.label, result: (value * uFrom.factor) / uTo.factor }
}

const SIGNIFICANT_DIGITS = 10

/** A result for display and the clipboard: no float noise (0.1+0.2 -> 0.3), no grouping. */
export function formatNumber(value: number): string {
  if (!Number.isFinite(value)) return String(value)
  if (value !== 0 && (Math.abs(value) >= 1e15 || Math.abs(value) < 1e-9)) return value.toExponential(6)
  return String(Number(value.toPrecision(SIGNIFICANT_DIGITS)))
}
