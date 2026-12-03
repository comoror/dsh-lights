/**
 * Host half of dsh-status-bridge.
 *
 * Watches the Session log feed and the live Agent status, folds both into one
 * state per top-level Session, and pushes the whole snapshot to the status
 * strip on 127.0.0.1. The strip is a renderer only: it keeps no history, so a
 * missed frame costs nothing and a restarted strip resynchronizes on the next
 * push.
 *
 * States: running (a turn is open) · waiting (a human decision is owed) ·
 * done (the last turn closed) · error (the last turn failed) · idle (nothing
 * observed yet in this process).
 */

const ENDPOINT = 'http://127.0.0.1:17800'

/** Services read by this plugin; titles are cosmetic, so a missing one is contained below. */
export const inject = ['sessionProjections', 'sessionTitle']
const PUSH_INTERVAL = 200
const HEARTBEAT = 3000
const IDLE_RETENTION = 10 * 60 * 1000
/** Finished work stays available far longer: green means "not looked at yet". */
const DONE_RETENTION = 2 * 60 * 60 * 1000

/** Tools whose open call means the human owes an answer. */
const WAITING_TOOLS = new Set(['ask_user_question', 'plan_review'])

/** An open call older than this is treated as lost, not as still waiting. */
const CALL_STALE = 10 * 60 * 1000

/** @type {Map<string, Entry>} */
const sessions = new Map()
let dirty = false
let lastPush = 0

function post(path, body) {
  try {
    void fetch(ENDPOINT + path, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(1500),
    }).catch(() => {})
  } catch {
    /* the bridge must never disturb the agent run */
  }
}

function entryOf(session) {
  const id = session?.id
  if (typeof id !== 'string') return undefined
  // Subagent children are folded into their parent by the strip; they never own
  // a light of their own.
  if (session.origin === 'subagent') return undefined
  let entry = sessions.get(id)
  if (entry === undefined) {
    entry = {
      id,
      raw: session,
      title: '',
      state: 'idle',
      since: Date.now(),
      lastSeen: Date.now(),
      turnOpen: false,
      waiting: 0,
      calls: new Map(),
      reason: '',
    }
    sessions.set(id, entry)
  }
  entry.lastSeen = Date.now()
  return entry
}

function owesDecision(entry) {
  if (entry.waiting > 0) return true
  const now = Date.now()
  for (const [callId, call] of entry.calls) {
    // A result that never arrived (cancelled abort, missed event) must not pin
    // the light to amber forever.
    if (now - call.at > CALL_STALE) {
      entry.calls.delete(callId)
      continue
    }
    if (WAITING_TOOLS.has(call.name)) return true
  }
  return false
}

function settle(entry) {
  if (entry.state === 'error') return
  if (owesDecision(entry)) {
    if (entry.state !== 'waiting') {
      entry.state = 'waiting'
      entry.since = Date.now()
    }
    return
  }
  // An open call is activity even when this process joined after the turn
  // started: the mount-time log replay does not exist, so `turnOpen` is false
  // for a turn already in flight and the first tool event is the only evidence.
  if (entry.turnOpen || (entry.state === 'idle' && entry.calls.size > 0)) {
    entry.turnOpen = true
    if (entry.state !== 'running') {
      entry.state = 'running'
      entry.since = Date.now()
    }
    return
  }
  if (entry.state === 'waiting' || entry.state === 'running') {
    entry.state = 'done'
    entry.since = Date.now()
  }
}

function snapshot() {
  const now = Date.now()
  const order = { waiting: 0, running: 1, error: 2, done: 3, idle: 4 }
  const list = []
  for (const entry of sessions.values()) {
    // A quiet Session nobody has looked at is still information; only the ones
    // the strip reports as "seen" should age out quickly.
    const ttl = entry.state === 'idle' ? IDLE_RETENTION : DONE_RETENTION
    if (now - entry.lastSeen > ttl && entry.state !== 'running' && entry.state !== 'waiting') {
      sessions.delete(entry.id)
      continue
    }
    list.push({
      id: entry.id,
      title: entry.title,
      state: entry.state,
      since: entry.since,
      age: now - entry.since,
      reason: entry.reason,
      openCalls: entry.calls.size,
    })
  }
  list.sort((a, b) => (order[a.state] ?? 9) - (order[b.state] ?? 9) || a.since - b.since)
  return { v: 1, at: now, sessions: list }
}

export function apply(ctx) {
  post('/host-ready', { pid: process.pid, node: process.version })

  let probed = false
  /** One-shot capability probe: which title source this profile actually mounts. */
  const probe = (session) => {
    const info = {}
    try { info.titleService = typeof ctx.sessionTitle } catch { info.titleService = 'throw' }
    try { info.titleGet = typeof ctx.sessionTitle?.get } catch { info.titleGet = 'throw' }
    try { info.projService = typeof ctx.sessionProjections?.snapshot } catch { info.projService = 'throw' }
    try {
      const snap = ctx.sessionProjections?.snapshot?.(session)
      info.snapKeys = snap === undefined || snap === null ? null : Object.keys(snap)
      info.valueKeys = snap?.values === undefined || snap?.values === null ? null : Object.keys(snap.values)
    } catch (error) { info.snapError = String(error?.message ?? error) }
    try { info.getType = typeof ctx.sessionTitle?.get?.(session) } catch (error) { info.getError = String(error?.message ?? error) }
    post('/host-ready', { probe: info })
  }

  ctx.effect(() => {
    const timer = setTimeout(() => {
      if (probed) return
      const first = sessions.values().next().value
      if (first?.raw === undefined) return
      probed = true
      probe(first.raw)
    }, 4000)
    return () => clearTimeout(timer)
  }, 'status-bridge.probe')

  /**
   * Session titles are durable log events, so a Session already running when
   * this process mounts has one that this plugin never saw. Read the folded
   * title from the service instead of waiting for the next revision.
   */
  const track = (session) => {
    const entry = entryOf(session)
    if (entry !== undefined && entry.title === '') {
      let title
      try {
        title = ctx.sessionTitle?.get?.(session)
      } catch {
        title = undefined
      }
      if (typeof title !== 'string' || title === '') {
        try {
          title = ctx.sessionProjections?.snapshot?.(session)?.values?.title
        } catch {
          title = undefined
        }
      }
      if (typeof title === 'string' && title !== '') entry.title = title
    }
    return entry
  }

  ctx.effect(() => {
    const pushTimer = setInterval(() => {
      if (!dirty) return
      dirty = false
      lastPush = Date.now()
      post('/snapshot', snapshot())
    }, PUSH_INTERVAL)
    const beatTimer = setInterval(() => {
      if (Date.now() - lastPush < HEARTBEAT) return
      lastPush = Date.now()
      post('/snapshot', snapshot())
    }, HEARTBEAT)
    return () => {
      clearInterval(pushTimer)
      clearInterval(beatTimer)
    }
  }, 'status-bridge.push')

  ctx.on('session/event', (session, event) => {
    const entry = track(session)
    if (entry === undefined) return
    const data = event?.data ?? {}
    switch (event?.type) {
      case 'turn/start':
        entry.turnOpen = true
        entry.reason = ''
        settle(entry)
        break
      case 'turn/end': {
        entry.turnOpen = false
        const reason = data.reason
        entry.reason = typeof reason === 'string' ? reason : (reason?.kind ?? '')
        entry.calls.clear()
        entry.waiting = 0
        entry.state = /error|fail/i.test(entry.reason) ? 'error' : 'done'
        entry.since = Date.now()
        break
      }
      case 'tool/call':
        if (typeof data.callId === 'string') {
          entry.calls.set(data.callId, { name: String(data.name ?? ''), at: Date.now() })
        }
        settle(entry)
        break
      case 'tool/result': {
        // ToolResultMessage carries `toolCallId`, not `callId`.
        const callId = data?.message?.toolCallId ?? data?.message?.callId ?? data?.callId
        if (typeof callId === 'string') entry.calls.delete(callId)
        settle(entry)
        break
      }
      case 'approval/asked':
        entry.waiting += 1
        settle(entry)
        break
      case 'approval/decided':
        entry.waiting = Math.max(0, entry.waiting - 1)
        settle(entry)
        break
      case 'session/title':
        if (typeof data.title === 'string') entry.title = data.title
        break
      default:
        return
    }
    dirty = true
  })

  ctx.on('agent/status', (payload) => {
    const entry = track(payload?.agent?.session)
    if (entry === undefined) return
    if (payload.status === 'running') {
      entry.turnOpen = true
      settle(entry)
    } else {
      entry.turnOpen = false
      settle(entry)
    }
    dirty = true
  })

  ctx.on('agent/error', (payload) => {
    const entry = track(payload?.agent?.session)
    if (entry === undefined) return
    entry.state = 'error'
    entry.since = Date.now()
    entry.reason = String(payload?.error?.message ?? payload?.error ?? 'error')
    dirty = true
  })
}

