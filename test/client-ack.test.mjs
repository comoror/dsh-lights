/**
 * The client half must echo the strip's open-request id in /ack. Without it,
 * the strip cannot distinguish a real response from a stale or duplicate one.
 *
 *   node test/client-ack.test.mjs
 */

import assert from 'node:assert/strict'

let definition
globalThis.window = {
  __ModuleLoader__: {
    load(value) { definition = value },
  },
}

let pending = { sessionId: 'session-a', requestId: '41' }
let openError
const opens = []
const acknowledgements = []
globalThis.fetch = async (url, init = {}) => {
  if (String(url).endsWith('/pending')) {
    return { json: async () => pending }
  }
  if (String(url).endsWith('/ack')) {
    acknowledgements.push(JSON.parse(init.body))
    return { json: async () => ({ ok: true }) }
  }
  throw new Error(`unexpected fetch ${url}`)
}

const timers = []
globalThis.setTimeout = (fn, ms) => {
  timers.push({ fn, ms })
  return timers.length
}
globalThis.clearTimeout = () => {}

await import('../client.js')
const plugin = definition.factory(() => ({}))
const dispose = plugin.apply({
  uiWorkspace: {
    async openSession(id) {
      opens.push(id)
      if (openError) throw openError
    },
  },
})

const initial = timers.shift()
assert.equal(initial.ms, 1200)
await initial.fn()
assert.deepEqual(opens, ['session-a'])
assert.deepEqual(acknowledgements, [
  { sessionId: 'session-a', requestId: '41', result: 'ok' },
])

pending = { sessionId: 'session-b', requestId: '42' }
openError = new Error('not found')
const second = timers.shift()
assert.equal(second.ms, 250)
await second.fn()
assert.deepEqual(opens, ['session-a', 'session-b'])
assert.equal(acknowledgements[1].sessionId, 'session-b')
assert.equal(acknowledgements[1].requestId, '42')
assert.match(acknowledgements[1].result, /^failed: /)

pending = { sessionId: null }
const third = timers.shift()
await third.fn()
assert.equal(acknowledgements.length, 2)

dispose()
console.log('ok - client echoes the current open-request id for success and failure')
