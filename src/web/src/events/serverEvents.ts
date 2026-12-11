import { useQueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { reportUnauthorized } from '@/api/client'
import { refreshMe } from '@/auth/session'
import { dashboardKey } from '@/dashboard/dashboardApi'
import { jobsKey } from '@/jobs/jobsApi'
import { runProgressKey, runsKey, type RunProgress } from '@/runs/runsApi'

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

/** `event: run` (04e): a run started, progressed or ended. Numbers and identifiers only. */
export interface RunLiveEvent {
  runId: string
  jobId: string
  agentId: string
  kind: 'started' | 'progress' | 'finished'
  status: string | null
  at: string
  progress: RunProgress | null
}

const runKinds: readonly string[] = ['started', 'progress', 'finished']

/** The event, or `undefined` when the data is not a well-formed run event (ignored). */
export function parseRunEvent(data: string): RunLiveEvent | undefined {
  let value: unknown
  try {
    value = JSON.parse(data)
  } catch {
    return undefined
  }
  if (typeof value !== 'object' || value === null) {
    return undefined
  }
  const { runId, jobId, agentId, kind, status, at, progress } = value as Record<string, unknown>
  if (
    typeof runId !== 'string' ||
    typeof jobId !== 'string' ||
    typeof agentId !== 'string' ||
    typeof kind !== 'string' ||
    !runKinds.includes(kind) ||
    typeof at !== 'string'
  ) {
    return undefined
  }
  const numbers = (progress ?? null) as Record<string, unknown> | null
  const valid =
    numbers !== null &&
    typeof numbers === 'object' &&
    [
      'percentDone',
      'filesDone',
      'totalFiles',
      'bytesDone',
      'totalBytes',
      'errorCount',
      'secondsElapsed',
      'secondsRemaining',
    ].every((key) => typeof numbers[key] === 'number')
  return {
    runId,
    jobId,
    agentId,
    kind: kind as RunLiveEvent['kind'],
    status: typeof status === 'string' ? status : null,
    at,
    progress: valid ? (numbers as unknown as RunProgress) : null,
  }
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
        void client.invalidateQueries({ queryKey: dashboardKey })
      }
    }

    const onRun = (event: MessageEvent<string>) => {
      const run = parseRunEvent(event.data)
      if (run === undefined) {
        return
      }
      if (run.kind === 'progress') {
        if (run.progress !== null) {
          client.setQueryData(runProgressKey(run.runId), run.progress)
        }
        return
      }
      if (run.kind === 'finished') {
        client.removeQueries({ queryKey: runProgressKey(run.runId) })
      }
      // The API stays the source of truth: a start or an end changes the lists, so they are read again.
      void client.invalidateQueries({ queryKey: runsKey })
      void client.invalidateQueries({ queryKey: jobsKey })
      void client.invalidateQueries({ queryKey: dashboardKey })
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
      current.addEventListener('run', onRun)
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
