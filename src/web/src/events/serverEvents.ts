import { useQueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { reportUnauthorized } from '@/api/client'
import { refreshMe } from '@/auth/session'

/** GET /api/v1/events: Server-Sent Events of the session's tenant (ADR-0015). */
export const serverEventsPath = '/api/v1/events'

/** Queries showing agents (page Agents, 2d): refreshed when an agent changes state. */
export const agentsQueryKey = ['agents'] as const

export type AgentPresenceState = 'online' | 'offline' | 'revoked'

/** `event: agent`. */
export interface AgentPresenceEvent {
  agentId: string
  state: AgentPresenceState
  /** ISO 8601. */
  at: string
}

const states: readonly string[] = ['online', 'offline', 'revoked'] satisfies AgentPresenceState[]

/** Delays before reopening a stream the server refused while the session is still valid. */
export const reopenDelayMs = { initial: 5_000, max: 60_000 } as const

/** The event, or `undefined` when the data is not a well-formed agent event (ignored). */
export function parseAgentEvent(data: string): AgentPresenceEvent | undefined {
  let value: unknown
  try {
    value = JSON.parse(data)
  } catch {
    return undefined
  }
  if (typeof value !== 'object' || value === null) {
    return undefined
  }
  const { agentId, state, at } = value as Record<string, unknown>
  if (
    typeof agentId !== 'string' ||
    typeof state !== 'string' ||
    typeof at !== 'string' ||
    !states.includes(state)
  ) {
    return undefined
  }
  return { agentId, state: state as AgentPresenceState, at }
}

/**
 * Keeps the event stream open while the signed-in shell is shown. The server ends each stream after a few minutes;
 * the browser then reopens it on its own, which checks the session again. A stream refused outright (session gone,
 * too many tabs, server restarting) is closed by the browser: the session is read again, an expired one goes through
 * the usual "session expired" path, otherwise the stream is reopened with a growing delay.
 */
export function useServerEvents(): void {
  const client = useQueryClient()
  useEffect(() => {
    if (typeof EventSource === 'undefined') {
      return undefined
    }
    let source: EventSource | undefined
    let reopen: ReturnType<typeof setTimeout> | undefined
    let delay: number = reopenDelayMs.initial
    let disposed = false

    const onAgent = (event: MessageEvent<string>) => {
      if (parseAgentEvent(event.data) !== undefined) {
        void client.invalidateQueries({ queryKey: agentsQueryKey })
      }
    }

    const scheduleReopen = () => {
      if (disposed) {
        return
      }
      reopen = setTimeout(open, delay)
      delay = Math.min(delay * 2, reopenDelayMs.max)
    }

    function open() {
      const current = new EventSource(serverEventsPath)
      source = current
      current.addEventListener('agent', onAgent)
      current.addEventListener('ping', () => {
        delay = reopenDelayMs.initial
      })
      current.onerror = () => {
        // While CONNECTING, the browser retries by itself (stream ended by the server, network blip).
        if (current.readyState !== EventSource.CLOSED) {
          return
        }
        current.close()
        refreshMe(client).then((me) => {
          if (disposed) {
            return
          }
          if (me === null) {
            reportUnauthorized()
            return
          }
          scheduleReopen()
        }, scheduleReopen)
      }
    }

    open()
    return () => {
      disposed = true
      clearTimeout(reopen)
      source?.close()
    }
  }, [client])
}
