/**
 * Behaviour test for the blank-Session rule.
 *
 * Runs the real plugin against a fake Cordis context: no Harness, no network,
 * no timers beyond the module's own. Verifies that a conversation which was
 * created and never prompted disappears, and that a real one does not.
 *
 *   node plugin/test/blank-session.test.mjs
 */

import assert from 'node:assert/strict'

const posts = []
globalThis.fetch = async (url, init) => {
  if (String(url).endsWith('/snapshot')) posts.push(JSON.parse(init.body))
  return { ok: true, status: 200, json: async () => ({}), text: async () => '' }
}

// Time is the variable under test, so it is ours to move.
const realNow = Date.now
let skew = 0
Date.now = () => realNow() + skew

const handlers = new Map()
const disposers = []
const sessionOf = (id, meta) => ({ id, meta })

const ctx = {
  effect(fn) {
    const disposer = fn()
    if (typeof disposer === 'function') disposers.push(disposer)
  },
  on(event, handler) {
    if (!handlers.has(event)) handlers.set(event, [])
    handlers.get(event).push(handler)
  },
  sessionProjections: {
    snapshot: (session) => ({ values: { sessionListMetadata: session?.meta } }),
  },
  sessionTitle: { get: () => '' },
}

const emit = (event, ...args) => {
  for (const handler of handlers.get(event) ?? []) handler(...args)
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))

const { apply } = await import('../index.js')
apply(ctx)

const blanks = sessionOf('session-blank', { blank: true, lastPromptAt: null })
const reals = sessionOf('session-real', { blank: false, lastPromptAt: 1 })

// Both appear; only one of them had a turn.
emit('agent/status', { agent: { session: blanks }, status: 'idle' })
emit('session/event', reals, { type: 'turn/start', data: {} })
emit('session/event', reals, { type: 'turn/end', data: { reason: 'end_turn' } })

const lastSnapshot = () => posts.at(-1)
const ids = () => (lastSnapshot()?.sessions ?? []).map((s) => s.id)

await sleep(50)
emit('session/event', reals, { type: 'tool/result', data: {} })
await sleep(400)

assert.ok(ids().includes('session-blank'), 'a fresh blank session may still get a light')
assert.ok(ids().includes('session-real'), 'a real session keeps its light')

// Past the blank retention window, the blank one must be forgotten while the
// real one stays.
skew += 31_000
emit('session/event', reals, { type: 'tool/result', data: {} })
await sleep(400)

assert.ok(
  !ids().includes('session-blank'),
  `blank session should be pruned, snapshot still had: ${ids().join(', ')}`,
)
assert.ok(
  ids().includes('session-real'),
  `real session must survive: ${ids().join(', ')}`,
)

for (const dispose of disposers) dispose()
Date.now = realNow

console.log('ok - blank session pruned after 30s, real session kept')
console.log(`   snapshots observed: ${posts.length}`)
