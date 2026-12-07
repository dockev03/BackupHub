import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiRequest } from '@/api/client'
import { refreshMe, type LoginStatus } from '@/auth/session'

/** GET /api/v1/setup/status: answers while no account exists, 404 afterwards (setup closed). */
export function useSetupStatus() {
  return useQuery({
    queryKey: ['setup', 'status'],
    queryFn: ({ signal }) => apiRequest<{ setupRequired: boolean }>('/api/v1/setup/status', { signal }),
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  })
}

export interface AdminRequest {
  token: string
  userName: string
  password: string
  displayName: string
}

/** POST /api/v1/setup/admin: creates the administrator and opens a session limited to second-factor enrolment. */
export function useCreateAdmin() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (request: AdminRequest) =>
      apiRequest<{ status: LoginStatus }>('/api/v1/setup/admin', {
        method: 'POST',
        json: { ...request, displayName: request.displayName.trim() === '' ? null : request.displayName },
      }),
    onSuccess: () => refreshMe(client),
  })
}

/** GET /api/v1/admin/server: how the server is configured to be reached (read only). */
export function useServerInfo() {
  return useQuery({
    queryKey: ['admin', 'server'],
    queryFn: ({ signal }) => apiRequest<{ publicUrl: string | null }>('/api/v1/admin/server', { signal }),
    retry: false,
  })
}
