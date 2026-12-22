/**
 * Behaviour test for adopting and forgetting Sessions.
 *
 * The Harness owns the list of conversations; the strip must follow it. A Session
 * that exists but has not spoken yet has to appear, one that has been quiet for
 * hours has to stay while the Harness still lists it, and one the Harness dropped
 * has to go.
 *
 *   node test/session-reconcile.test.mjs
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

// What the Harness would answer: one quiet conversation that has never spoken to
// this plugin, one that will be dropped partway through, and one archived
// conversation that the Harness still lists.
let listed = [
  { id: 'session-quiet', title: '安静的会话', meta: { blank: false } },
  { id: 'session-dropped', title: '会被删掉的会话', meta: { blank: false } },
  { id: 'session-archived', title: '已归档的会话', meta: { blank: false } },
]

let archived = ['session-archived']

const ctx = {
  effect(fn) {
    const disposer = fn()
    if (typeof disposer === 'function') disposers.push(disposer)
  },
  on(event, handler) {
    if (!handlers.has(event)) handlers.set(event, [])
    handlers.get(event).push(handler)
  },
  inject(services, callback) {
    const provided = {}
    if (services.includes('sessions')) provided.sessions = { list: () => listed }
    if (services.includes('workspaceRegistry')) {
      provided.workspaceRegistry = {
        get archivedSessionIds() { return archived },
      }
    }
    callback(provided)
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
const ids = () => (posts.at(-1)?.sessions ?? []).map((s) => s.id)

const { apply } = await import('../index.js')
apply(ctx)

// The plugin only pushes on change or on its heartbeat, so something has to
// happen for a snapshot to exist at all.
const driver = { id: 'session-driver', meta: { blank: false } }
const drive = async () => {
  emit('session/event', driver, { type: 'turn/start', data: {} })
  await sleep(350)
}

await drive()

assert.ok(
  ids().includes('session-quiet'),
  `a listed Session must get a light without ever speaking: ${ids().join(', ')}`,
)

const quiet = posts.at(-1)?.sessions?.find((session) => session.id === 'session-quiet')
assert.equal(
  quiet?.title,
  '安静的会话',
  `an adopted Session must carry its title, not its id: ${JSON.stringify(quiet)}`,
)
assert.ok(ids().includes('session-dropped'), `both listed Sessions belong: ${ids().join(', ')}`)
assert.ok(
  !ids().includes('session-archived'),
  `an archived Session must not get a light while it is archived: ${ids().join(', ')}`,
)

// Unarchived: the Harness lists it again and the lane comes back.
archived = []
skew += 4000
await drive()
const restored = posts.at(-1)?.sessions?.find((session) => session.id === 'session-archived')
assert.ok(restored, `unarchiving a Session must bring its light back: ${ids().join(', ')}`)
assert.equal(
  restored?.title,
  '已归档的会话',
  `a lane restored from archive must carry its title: ${JSON.stringify(restored)}`,
)

// Archived again: the lane leaves, even though the Harness still lists it.
archived = ['session-archived']
skew += 4000
await drive()
assert.ok(
  !ids().includes('session-archived'),
  `archiving a Session must remove its light: ${ids().join(', ')}`,
)
archived = []

// Long past every old retention window, the quiet lanes are still there because
// the Harness still lists them.
skew += 6 * 60 * 60 * 1000
await drive()
assert.ok(
  ids().includes('session-quiet'),
  `a listed Session must survive being quiet: ${ids().join(', ')}`,
)
assert.ok(
  ids().includes('session-dropped'),
  `a listed Session must survive being quiet: ${ids().join(', ')}`,
)

// Drop one from the Harness: now the plugin must forget it.
listed = [{ id: 'session-quiet', title: '安静的会话', meta: { blank: false } }]
await drive()
assert.ok(
  !ids().includes('session-dropped'),
  `a Session the Harness dropped must lose its light: ${ids().join(', ')}`,
)
assert.ok(
  ids().includes('session-quiet'),
  `the one still listed stays: ${ids().join(', ')}`,
)

for (const dispose of disposers) dispose()
Date.now = realNow

console.log('ok - listed Sessions are adopted, kept while quiet, and dropped with the Harness')
console.log(`   snapshots observed: ${posts.length}`)
