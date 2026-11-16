/**
 * Ring buffer of the latest samples of one signal: values in a Float32Array and, in parallel, the
 * time each sample was pushed (epoch ms), so a trend can place samples where they happened instead
 * of spacing them evenly. Pushing allocates nothing.
 */
export class CircularBuffer {
  private buffer: Float32Array
  private stamps: Float64Array
  private head: number = 0
  private count: number = 0
  private writes: number = 0
  readonly capacity: number

  constructor(capacity: number = 120) {
    if (capacity <= 0) {
      throw new Error('Capacity must be greater than 0')
    }
    this.capacity = capacity
    this.buffer = new Float32Array(capacity)
    this.stamps = new Float64Array(capacity)
  }

  /**
   * Push a new sample into the buffer. O(1), zero allocation. `time` is when the sample was
   * taken or received (epoch ms); it defaults to now.
   */
  push(value: number, time: number = Date.now()): void {
    this.buffer[this.head] = value
    this.stamps[this.head] = time
    this.head = (this.head + 1) % this.capacity
    this.writes++
    if (this.count < this.capacity) {
      this.count++
    }
  }

  /**
   * Monotonic change counter (pushes and clears). Lets renderers skip frames when nothing changed.
   */
  get version(): number {
    return this.writes
  }

  /**
   * Current number of populated items.
   */
  get length(): number {
    return this.count
  }

  /**
   * Get the most recently pushed value.
   */
  last(): number {
    if (this.count === 0) return 0
    const lastIndex = (this.head - 1 + this.capacity) % this.capacity
    return this.buffer[lastIndex]! // index is always < capacity
  }

  /**
   * Returns elements ordered chronologically from oldest to newest.
   */
  toArray(): Float32Array {
    const out = new Float32Array(this.count)
    const start = (this.head - this.count + this.capacity) % this.capacity
    for (let i = 0; i < this.count; i++) {
      out[i] = this.buffer[(start + i) % this.capacity]!
    }
    return out
  }

  /**
   * Push times (epoch ms) of the elements of {@link toArray}, in the same order.
   */
  timesArray(): Float64Array {
    const out = new Float64Array(this.count)
    const start = (this.head - this.count + this.capacity) % this.capacity
    for (let i = 0; i < this.count; i++) {
      out[i] = this.stamps[(start + i) % this.capacity]!
    }
    return out
  }

  /**
   * Minimum value currently in the buffer.
   */
  min(): number {
    if (this.count === 0) return 0
    let m = Infinity
    for (let i = 0; i < this.count; i++) {
      const v = this.buffer[i]!
      if (v < m) m = v
    }
    return m === Infinity ? 0 : m
  }

  /**
   * Maximum value currently in the buffer.
   */
  max(): number {
    if (this.count === 0) return 0
    let m = -Infinity
    for (let i = 0; i < this.count; i++) {
      const v = this.buffer[i]!
      if (v > m) m = v
    }
    return m === -Infinity ? 0 : m
  }

  /**
   * Average of values currently in the buffer.
   */
  avg(): number {
    if (this.count === 0) return 0
    let sum = 0
    for (let i = 0; i < this.count; i++) {
      sum += this.buffer[i]!
    }
    return sum / this.count
  }

  /**
   * Reset the buffer count and pointer.
   */
  clear(): void {
    this.head = 0
    this.count = 0
    this.writes++
    this.buffer.fill(0)
    this.stamps.fill(0)
  }
}
