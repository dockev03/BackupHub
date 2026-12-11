import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiError, apiRequest } from '@/api/client'
import type { DatabaseEngine } from '@/databases/engines'

/** A container of a database engine found by the agent (F02). Never the value of a variable, only whether usable credentials exist. */
export interface DockerContainer {
  containerId: string
  name: string
  image: string
  engine: Exclude<DatabaseEngine, 'sqlite'>
  engineVersion: string | null
  composeProject: string | null
  port: number
  hasCredentials: boolean
}

/** A Docker Compose project and its folder on the agent (null when Docker did not report one). */
export interface DockerProject {
  name: string
  workingDir: string | null
  runningContainers: number
}

/** GET /api/v1/agents/{id}/docker. */
export interface DockerDiscovery {
  agentId: string
  collectedAt: string
  dockerVersion: string
  truncated: boolean
  containers: DockerContainer[]
  projects: DockerProject[]
}

export const dockerKey = (agentId: string) => ['docker', agentId] as const

/** The last discovery of an agent; a 404 `not_discovered` means none was asked yet (the query ends in that error). */
export function useDockerDiscovery(agentId: string | undefined, enabled = true) {
  return useQuery({
    queryKey: dockerKey(agentId ?? ''),
    queryFn: ({ signal }) =>
      apiRequest<DockerDiscovery>(`/api/v1/agents/${agentId ?? ''}/docker`, { signal }),
    enabled: agentId !== undefined && enabled,
    retry: false,
  })
}

/** True when the error says the agent was never asked for a discovery. */
export function isNotDiscovered(error: unknown): boolean {
  return error instanceof ApiError && error.status === 404 && error.code === 'not_discovered'
}

/** POST /api/v1/agents/{id}/docker/discover: asks the agent now (it can take minutes). */
export function useDiscoverDocker(agentId: string) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: () =>
      apiRequest<DockerDiscovery>(`/api/v1/agents/${agentId}/docker/discover`, { method: 'POST' }),
    onSuccess: (discovery) => {
      client.setQueryData(dockerKey(agentId), discovery)
    },
  })
}
