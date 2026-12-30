/**
 * Host half of dsh-status-bridge.
 *
 * Watches the Session log feed and the live Agent status, folds both into one
 * state per top-level Session, and pushes the whole snapshot to the status
 * strip on 127.0.0.1. The strip is a renderer only: it keeps no history, so a
 * missed frame costs nothing and a restarted strip resynchronizes on the next
 * push.
 *
 * It also owns the strip's installation on Windows: if nothing answers on the
 * port, it fetches the newest build into the user's local app data and starts
 * it. Installing the plugin is therefore enough; there is no second download.
 *
 * States: running (a turn is open) · waiting (a human decision is owed) ·
 * done (the last turn closed) · error (the last turn failed) · idle (nothing
 * observed yet in this process).
 */

import { spawn } from 'node:child_process'
import { createHash } from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'

const ENDPOINT = 'http://127.0.0.1:17800'

/** Where the strip's own update manifest lives; it names the current build. */
const MANIFEST_URL = 'https://update.0310298.com/dsh-lights/version.json'
/** The plugin owns the copy it launches, so updates arrive here, not in Downloads. */
const STRIP_DIR = path.join(process.env.LOCALAPPDATA ?? process.env.HOME ?? '.', 'dsh-lights')
const STRIP_EXE = path.join(STRIP_DIR, 'dsh-lights.exe')
const STRIP_VERSION_FILE = path.join(STRIP_DIR, 'version.txt')

/** A download that hangs must not outlive the launch attempt. */
const DOWNLOAD_TIMEOUT = 60_000

/** Services read by this plugin; titles are cosmetic, so a missing one is contained below. */
export const inject = ['sessionProjections', 'sessionTitle']
const PUSH_INTERVAL = 200
const HEARTBEAT = 3000
const IDLE_RETENTION = 10 * 60 * 1000
// Unread terminal states have no time-based retention. The strip persists them
// until the human successfully opens the Session; deleting them here would make
// "unread" disappear after a restart or a missing live-session service.
const UNREAD_STATES = new Set(['done', 'error', 'waiting'])

/**
 * A conversation created and never used is blank: the Harness drops it from the
 * session list, so a light for it would be a ghost. Give the human a moment to
 * actually type something, then forget it.
 */
const BLANK_RETENTION = 30 * 1000
const PRUNE_INTERVAL = 3000

/** Tools whose open call means the human owes an answer. */
const WAITING_TOOLS = new Set(['ask_user_question', 'plan_review'])

/** An open call older than this is treated as lost, not as still waiting. */
const CALL_STALE = 10 * 60 * 1000

/** @type {Map<string, Entry>} */
const sessions = new Map()
let dirty = false
let lastPush = 0
let ctxRef
let lastPrune = 0

/**
 * The Harness session store, resolved through an optional injection. A Cordis
 * context only resolves the services it declared, so `sessions` has to arrive
 * through inject(); reading ctx.get('sessions') alone comes back undefined.
 */
let sessionsService

/**
 * The workspace registry, which owns the archive list. Optional: a Harness
 * without it keeps showing archived conversations, since nothing else knows.
 */
let workspaceService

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
      hadTurn: false,
      /** undefined = unknown, true = blank conversation (never prompted). */
      blank: undefined,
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

function isUnreadState(state) {
  return UNREAD_STATES.has(state)
}

/**
 * The conversations the Harness still has, keyed by id, or undefined when the
 * service cannot be reached. Reaching it is what lets the strip show a Session
 * that has been quiet for hours instead of forgetting it.
 */
/**
 * Track one Session and give it a title. A Session already running when this
 * plugin mounts has a durable title event this process never saw, so the title is
 * read from the services rather than waited for; an adopted lane would otherwise
 * be the only one on the strip labelled with its id.
 */
function trackSession(session) {
  const entry = entryOf(session)
  if (entry === undefined || entry.title !== '') return entry

  let title
  try {
    title = ctxRef?.sessionTitle?.get?.(session)
  } catch {
    title = undefined
  }
  if (typeof title !== 'string' || title === '') {
    try {
      title = ctxRef?.sessionProjections?.snapshot?.(session)?.values?.title
    } catch {
      title = undefined
    }
  }
  if (typeof title === 'string' && title !== '') entry.title = title
  return entry
}

let notedFallback = false

function liveSessions() {
  try {
    // A Cordis context only resolves the services it declared, so `sessions`
    // has to arrive through inject(); ctx.get() alone comes back undefined.
    const service = sessionsService ?? ctxRef?.get?.('sessions') ?? ctxRef?.sessions
    if (service?.list === undefined && !notedFallback) {
      notedFallback = true
      note('no sessions service on this Harness; falling back to time-based retention')
    }
    const list = service?.list?.()
    if (!Array.isArray(list)) return undefined
    const archived = archivedSessionIds()
    const byId = new Map()
    for (const session of list) {
      // An archived conversation still exists and still answers list(); the
      // Harness hides it from every view instead of deleting it. Treat it as
      // gone so the light goes away with it.
      if (typeof session?.id === 'string' && !archived?.has(session.id)) byId.set(session.id, session)
    }
    return byId
  } catch {
    return undefined
  }
}

/** Session ids the Harness has archived, or undefined when the registry is unavailable. */
function archivedSessionIds() {
  try {
    const registry = workspaceService ?? ctxRef?.get?.('workspaceRegistry') ?? ctxRef?.workspaceRegistry
    const ids = registry?.archivedSessionIds
    if (!Array.isArray(ids)) return undefined
    return new Set(ids)
  } catch {
    return undefined
  }
}

function snapshot() {
  const now = Date.now()

  // `blank` comes from the projection, which is cheap but not free: refresh it
  // on a slow cadence instead of on every 200ms push.
  if (now - lastPrune >= PRUNE_INTERVAL) {
    lastPrune = now
    for (const entry of sessions.values()) {
      try {
        const meta = ctxRef?.sessionProjections?.snapshot?.(entry.raw)?.values?.sessionListMetadata
        entry.blank = meta === undefined || meta === null ? undefined : meta.blank === true
      } catch {
        entry.blank = undefined
      }
    }

    // Adopt conversations that existed before this plugin mounted. Without this
    // they stay invisible until they happen to speak, which is the whole reason a
    // running Session could have no light.
    const live = liveSessions()
    if (live !== undefined) {
      let adopted = 0
      for (const [id, session] of live) {
        if (sessions.has(id)) continue
        // track(), not entryOf(): an adopted lane needs its title read from the
        // services, or it is the one lane labelled with a raw id.
        const entry = trackSession(session)
        if (entry === undefined) continue

        // The blank flag decides whether a never-prompted conversation is a ghost.
        // Read it now rather than next pass: an adopted lane has no history, and
        // the blank rule would otherwise drop it before it is ever plotted.
        let meta
        try {
          meta = ctxRef?.sessionProjections?.snapshot?.(session)?.values?.sessionListMetadata
        } catch {
          meta = undefined
        }
        entry.blank = meta === undefined || meta === null ? undefined : meta.blank === true

        // Listed means real. The Harness keeps blank conversations out of this list
        // already, so an adopted Session has been used whether or not the
        // projection says so - and treating it as unused made the blank rule drop
        // it on the very next pass, which is what turned adoption into a loop.
        entry.hadTurn = true
        entry.state = 'idle'

        // Age from the projection when it says when the conversation was last
        // prompted: ranking three lanes by age needs an age. Without one the lane
        // sorts oldest, which is wrong but harmless - it only loses its place.
        const promptedAt = Number(meta?.lastPromptAt)
        const known = Number.isFinite(promptedAt) && promptedAt > 0 ? promptedAt : 0
        entry.since = known
        entry.lastSeen = known
        adopted += 1
      }
      if (adopted > 0) note(`adopted ${adopted} existing session(s) from the Harness`)
    }
  }

  const live = liveSessions()
  const order = { waiting: 0, running: 1, error: 2, done: 3, idle: 4 }
  const list = []
  for (const entry of sessions.values()) {
    const idleFor = now - entry.lastSeen

    // Never-used conversation: the Harness does not list it, so neither do we.
    // The blank rule is for conversations nobody used. An error or a decision
    // request is already meaningful even when this process never saw turn/start.
    if (!isUnreadState(entry.state) && !entry.hadTurn && entry.blank !== false && idleFor > BLANK_RETENTION) {
      sessions.delete(entry.id)
      continue
    }

    if (live !== undefined) {
      // The Harness is the source of truth for existence: a conversation it has
      // dropped is gone, and one it still has stays however long it has been quiet.
      if (!live.has(entry.id)) {
        sessions.delete(entry.id)
        continue
      }
    } else {
      // No way to ask, so only an idle lane gets the old fallback retention.
      // done/error/waiting are unread work and must not expire by themselves.
      if (entry.state === 'idle' && idleFor > IDLE_RETENTION) {
        sessions.delete(entry.id)
        continue
      }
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

// --------------------------------------------------------------- the strip

const note = (message) => {
  // The DSH log is not always reachable, and "the strip did not update" is
  // exactly the kind of thing a user needs to read afterwards, so this also
  // lands next to the strip it is talking about.
  const line = `${new Date().toISOString()} ${message}`
  console.log(`[dsh-lights] ${message}`)
  try {
    fs.mkdirSync(STRIP_DIR, { recursive: true })
    fs.appendFileSync(path.join(STRIP_DIR, 'plugin.log'), `${line}\n`)
  } catch {
    // Best effort only.
  }
}

async function fetchManifest() {
  const response = await fetch(MANIFEST_URL, { signal: AbortSignal.timeout(10_000) })
  if (!response.ok) throw new Error(`manifest ${response.status}`)
  const manifest = await response.json()
  if (typeof manifest?.download_url !== 'string' || !manifest.download_url.endsWith('.exe')) {
    throw new Error('manifest has no .exe download_url')
  }
  return manifest
}

function installedVersion() {
  try {
    return fs.readFileSync(STRIP_VERSION_FILE, 'utf8').trim()
  } catch {
    return ''
  }
}

async function downloadStrip(manifest, destination = STRIP_EXE) {
  const response = await fetch(manifest.download_url, { signal: AbortSignal.timeout(DOWNLOAD_TIMEOUT) })
  if (!response.ok) throw new Error(`download ${response.status}`)
  const bytes = Buffer.from(await response.arrayBuffer())

  if (typeof manifest.sha256 === 'string' && manifest.sha256.length > 0) {
    const actual = createHash('sha256').update(bytes).digest('hex')
    if (actual !== manifest.sha256.trim().toLowerCase()) {
      throw new Error('checksum mismatch, refusing to run it')
    }
  }

  fs.mkdirSync(STRIP_DIR, { recursive: true })
  const partial = `${destination}.part`
  fs.writeFileSync(partial, bytes)
  try {
    fs.renameSync(partial, destination)
  } catch (error) {
    // Overwriting the image of a running process is refused by Windows; keep
    // the bytes and let the caller swap them in once it has stopped.
    if (destination !== STRIP_EXE || !error?.code?.includes('EPERM')) throw error
    fs.rmSync(destination, { force: true })
    fs.renameSync(partial, destination)
  }
  return bytes.length
}

/** `/state` of a running strip, or null when nothing answers. */
async function runningStrip() {
  try {
    const response = await fetch(`${ENDPOINT}/state`, { signal: AbortSignal.timeout(1200) })
    if (!response.ok) return null
    const state = await response.json()
    return { version: String(state?.version ?? ''), pid: Number(state?.pid ?? 0) }
  } catch {
    return null
  }
}

/** Numeric comparison of dotted versions; suffixes are ignored. */
function isNewer(candidate, reference) {
  const parse = (value) => String(value).trim().replace(/^v/i, '').split('-')[0]
    .split('.').map((part) => Number.parseInt(part, 10) || 0)
  const left = parse(candidate)
  const right = parse(reference)
  for (let i = 0; i < Math.max(left.length, right.length); i += 1) {
    const a = left[i] ?? 0
    const b = right[i] ?? 0
    if (a !== b) return a > b
  }
  return false
}

/**
 * Decides whether to keep, start, replace, or download the strip. A stale remote
 * manifest is never allowed to replace a newer local build, even when an older
 * executable from that directory is currently running.
 */
export function stripUpdatePlan({ runningVersion = '', localVersion = '', localExists = false, remoteVersion = '' }) {
  const remoteIsNewerThanLocal = localExists
    && localVersion !== ''
    && isNewer(remoteVersion, localVersion)
  if (localExists && !remoteIsNewerThanLocal) {
    if (runningVersion && localVersion !== '' && isNewer(localVersion, runningVersion)) {
      return 'replace-with-local'
    }
    if (!runningVersion) return 'start-local'
    return 'keep-running'
  }
  if (runningVersion && !isNewer(remoteVersion, runningVersion)) return 'keep-running'
  return 'download-remote'
}

/** Stops the copy at STRIP_EXE when it is too old to offer /quit or its pid. */
async function stopByImagePath() {
  const escaped = STRIP_EXE.replace(/'/g, "''")
  const script = [
    "$p = Get-Process -Name dsh-lights -ErrorAction SilentlyContinue",
    `$p | Where-Object { $_.Path -eq '${escaped}' } | Stop-Process -Force`,
  ].join('; ')
  // Absolute path: a spawn that cannot find "powershell" fails asynchronously,
  // and a silent failure here leaves the old build running forever.
  const shell = path.join(process.env.SystemRoot ?? 'C:\\Windows',
    'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
  try {
    const child = spawn(shell, ['-NoProfile', '-NonInteractive', '-Command', script], {
      stdio: 'ignore',
      windowsHide: true,
    })
    child.on('error', (error) => note(`stop helper failed to start: ${error?.message ?? error}`))
    // Starting PowerShell costs about a second, so poll rather than assume one
    // fixed delay was enough.
    for (let i = 0; i < 30; i += 1) {
      await new Promise((resolve) => setTimeout(resolve, 200))
      if ((await runningStrip()) === null) return true
    }
    note('stop helper ran but the strip is still answering')
    return false
  } catch (error) {
    note(`stop helper threw: ${error?.message ?? error}`)
    return false
  }
}

/** Asks a running strip to exit, then makes sure it actually did. */
async function stopStrip(running) {
  try {
    await fetch(`${ENDPOINT}/quit`, { method: 'POST', signal: AbortSignal.timeout(2000) })
  } catch {
    // Builds before 0.3.2 have no /quit; the fallbacks below cover them.
  }
  for (let i = 0; i < 20; i += 1) {
    await new Promise((resolve) => setTimeout(resolve, 150))
    if ((await runningStrip()) === null) return true
  }

  if (running.pid > 0) {
    try {
      spawn('taskkill', ['/PID', String(running.pid), '/F'], { stdio: 'ignore' }).unref()
      await new Promise((resolve) => setTimeout(resolve, 800))
      if ((await runningStrip()) === null) return true
    } catch {
      // Fall through to the path-based kill.
    }
  }

  if (await stopByImagePath()) return true
  note('the running strip would not exit; leaving it alone')
  return false
}

/**
 * Starts the installed executable and leaves it running after this Host exits.
 */
function launchManagedStrip(version) {
  const child = spawn(STRIP_EXE, ['--managed'], {
    detached: true,
    stdio: 'ignore',
    windowsHide: false,
    cwd: STRIP_DIR,
  })
  child.unref()
  note(`started strip ${version} (pid ${child.pid})`)
}

/**
 * Makes sure the strip is running. It installs a missing strip and replaces a
 * running older one, but never downgrades a newer local build to the release
 * named by a stale manifest. Failures are reported and never break the agent run.
 */
async function ensureStrip() {
  if (process.platform !== 'win32') {
    note('the strip is Windows-only; tracking Sessions without it')
    return
  }

  try {
    const running = await runningStrip()
    let manifest
    try {
      manifest = await fetchManifest()
    } catch (error) {
      // A local build is better than no strip when the update service is down.
      if (!running && fs.existsSync(STRIP_EXE)) {
        launchManagedStrip(installedVersion() || 'unknown')
        return
      }
      throw error
    }

    const remote = String(manifest.version ?? '')
    const localVersion = installedVersion()
    const localExists = fs.existsSync(STRIP_EXE)
    const plan = stripUpdatePlan({
      runningVersion: running?.version ?? '',
      localVersion,
      localExists,
      remoteVersion: remote,
    })
    if (plan === 'keep-running') return
    if (plan === 'start-local') {
      launchManagedStrip(localVersion || 'unknown')
      return
    }
    if (plan === 'replace-with-local') {
      if (!running || !(await stopStrip(running))) return
      launchManagedStrip(localVersion)
      return
    }

    if (!fs.existsSync(STRIP_EXE) || installedVersion() !== remote) {
      const staged = running ? `${STRIP_EXE}.new` : STRIP_EXE
      const size = await downloadStrip(manifest, staged)
      note(`downloaded strip ${remote} (${size} bytes) to ${STRIP_DIR}`)
    }

    if (running) {
      if (!(await stopStrip(running))) return
      if (fs.existsSync(`${STRIP_EXE}.new`)) {
        fs.rmSync(STRIP_EXE, { force: true })
        fs.renameSync(`${STRIP_EXE}.new`, STRIP_EXE)
      }
      note(`replaced strip ${running.version} with ${remote}`)
    }

    fs.writeFileSync(STRIP_VERSION_FILE, remote, 'utf8')
    launchManagedStrip(remote)
  } catch (error) {
    note(`could not start the strip: ${error?.message ?? error}`)
  }
}

export function apply(ctx) {
  ctxRef = ctx
  note('mounted dsh-lights-bridge with persistent unread retention')

  // Optional injection: a Harness that does not offer the store keeps the timer
  // fallback below instead of failing to mount.
  try {
    ctx.inject(['sessions'], (live) => {
      sessionsService = live.sessions
    })
  } catch {
    sessionsService = undefined
  }

  // Optional injection too: without the workspace registry archived Sessions
  // cannot be told apart from ordinary ones.
  try {
    ctx.inject(['workspaceRegistry'], (live) => {
      workspaceService = live.workspaceRegistry
    })
  } catch {
    workspaceService = undefined
  }

  post('/host-ready', { pid: process.pid, node: process.version })

  // Wait a moment so a DSH start is not competing with an exe launch for the
  // disk and the profile lock, then make sure the strip exists and runs.
  ctx.effect(() => {
    const timer = setTimeout(() => { void ensureStrip() }, 1500)
    return () => clearTimeout(timer)
  }, 'status-bridge.strip')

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
    // `blank` is what tells a fresh, never-prompted conversation apart from a
    // real one: the Harness omits blank Sessions from the session list.
    try {
      const meta = ctx.sessionProjections?.snapshot?.(session)?.values?.sessionListMetadata
      info.listMeta = meta === undefined ? null : { blank: meta?.blank, keys: Object.keys(meta ?? {}) }
    } catch (error) { info.listMetaError = String(error?.message ?? error) }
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
  const track = (session) => trackSession(session)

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
        entry.hadTurn = true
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
        entry.hadTurn = true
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
      entry.hadTurn = true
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
