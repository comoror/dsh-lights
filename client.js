/**
 * Client half of dsh-status-bridge: the activation follower.
 *
 * The status strip keeps one pending request in memory: "the human clicked the
 * light for session X". This module polls that one value and asks the client
 * runtime to open the Session, which is the same path the subagent catalog and
 * the schedule page use. Rendering happens in the strip, not here.
 */
window.__ModuleLoader__.load({
  id: 'dsh-lights-bridge',
  factory(require) {
    const ENDPOINT = 'http://127.0.0.1:17800'

    return {
      inject: ['uiWorkspace'],
      apply(ctx) {
        let stopped = false
        let timer = null
        let delay = 250

        const schedule = (next) => {
          if (stopped) return
          timer = setTimeout(tick, next)
        }

        const acknowledge = (sessionId, requestId, result) => {
          try {
            void fetch(ENDPOINT + '/ack', {
              method: 'POST',
              headers: { 'content-type': 'application/json' },
              body: JSON.stringify({ sessionId, requestId, result }),
            }).catch(() => {})
          } catch { /* the follower never breaks the page */ }
        }

        const tick = async () => {
          if (stopped) return
          try {
            const response = await fetch(ENDPOINT + '/pending', { cache: 'no-store' })
            const payload = await response.json()
            delay = 250
            const sessionId = payload?.sessionId
            const requestId = payload?.requestId
            if (typeof sessionId === 'string' && sessionId !== '') {
              let result = 'ok'
              try {
                await ctx.uiWorkspace.openSession(sessionId)
              } catch (error) {
                result = 'failed: ' + String(error)
              }
              acknowledge(sessionId, requestId, result)
            }
          } catch {
            // The strip is not running (or was restarted): back off quietly.
            delay = Math.min(delay * 2, 5000)
          }
          schedule(delay)
        }

        schedule(1200)

        return () => {
          stopped = true
          if (timer !== null) clearTimeout(timer)
        }
      },
    }
  },
})
