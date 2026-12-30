/**
 * Unread work is not retained by a timer.
 *
 * With no live-session service available, idle lanes still use the fallback
 * retention, but done/error/waiting must survive any amount of quiet time.
 *
 *   node test/unread-retention.test.mjs
 */

import assert from 'node:assert/strict'

const posts = []
globalThis.fetch = async (url, init) => {
  if (String(url).endsWith('/snapshot')) posts.push(JSON.parse(init.body))
  return { ok: true, status: 200, json: async () => ({}), text: async () => '' }
}

const realNow = Date.now
let skew = 0
Date.now = () => realNow() + skew

const handlers = new Map()
const disposers = []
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
  sessionTitle: { get: (session) => session?.title ?? '' },
}

const emit = (event, ...args) => {
  for (const handler of handlers.get(event) ?? []) handler(...args)
}
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms))
const sessionOf = (id, title = '') => ({ id, title, meta: { blank: false } })
const last = () => posts.at(-1)
const ids = () => (last()?.sessions ?? []).map((session) => session.id)

const { apply } = await import('../index.js')
apply(ctx)

const done = sessionOf('session-done', '未读完成')
// Neither process saw turn/start, and neither projection knows `blank`.
// The blank-session rule must not erase these meaningful unread states.
const failed = { id: 'session-error', title: '未读错误' }
const waiting = { id: 'session-waiting', title: '未读等待' }

emit('session/event', done, { type: 'turn/start', data: {} })
emit('session/event', done, { type: 'turn/end', data: { reason: 'end_turn' } })
emit('agent/error', { agent: { session: failed }, error: new Error('failed') })
emit('session/event', waiting, { type: 'turn/start', data: {} })
emit('session/event', waiting, { type: 'approval/asked', data: {} })
await sleep(400)

assert.ok(ids().includes('session-done'), `done lane exists: ${ids().join(', ')}`)
assert.ok(ids().includes('session-error'), `error lane exists: ${ids().join(', ')}`)
assert.ok(ids().includes('session-waiting'), `waiting lane exists: ${ids().join(', ')}`)

const idle = sessionOf('session-idle', '安静会话')
emit('session/event', idle, { type: 'session/title', data: { title: '安静会话' } })
await sleep(400)
assert.ok(ids().includes('session-idle'), `idle lane exists before its fallback TTL: ${ids().join(', ')}`)

// Far beyond the old two-hour done TTL and ten-minute idle TTL.
skew += 6 * 60 * 60 * 1000
emit('session/event', done, { type: 'tool/result', data: {} })
await sleep(400)

assert.ok(ids().includes('session-done'), `unread done must survive: ${ids().join(', ')}`)
assert.ok(ids().includes('session-error'), `unread error must survive: ${ids().join(', ')}`)
assert.ok(ids().includes('session-waiting'), `unread waiting must survive: ${ids().join(', ')}`)
assert.ok(!ids().includes('session-idle'), `only idle lanes use fallback TTL: ${ids().join(', ')}`)

for (const dispose of disposers) dispose()
Date.now = realNow

console.log('ok - unread done/error/waiting survive six hours; idle still expires')
console.log(`   snapshots observed: ${posts.length}`)
