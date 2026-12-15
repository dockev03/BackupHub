import { History } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useAgents } from '@/agents/agentsApi'
import { controlClass } from '@/agents/controls'
import { Card, CardHeader } from '@/components/ui/card'
import { formatRelative } from '@/lib/relativeTime'
import { UpdateStatusBadge } from './UpdateBadges'
import { useReasonLabel } from './useReasonLabel'
import { useAgentUpdates } from './updatesApi'

/** Every update of an agent, latest first, from any source (a rollout or a single request), filterable by agent. */
export function HistoryTab() {
  const { t, i18n } = useTranslation()
  const reason = useReasonLabel()
  const agents = useAgents({})
  const [agentId, setAgentId] = useState('')
  const history = useAgentUpdates(agentId === '' ? undefined : agentId)
  const nameOf = (id: string) => agents.data?.find((a) => a.id === id)?.name ?? id

  let body
  if (history.isPending) {
    body = <p role="status">{t('updates.loading')}</p>
  } else if (history.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('updates.loadError')}
      </p>
    )
  } else if (history.data.length === 0) {
    body = (
      <div className="flex flex-col items-start gap-3">
        <History aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">{t('updates.history.empty')}</p>
      </div>
    )
  } else {
    body = (
      <div className="overflow-x-auto">
        <table className="w-full text-left text-sm">
          <thead className="text-muted-foreground text-xs">
            <tr>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.history.agent')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.history.versions')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.history.status')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.history.reason')}
              </th>
              <th scope="col" className="py-2 font-semibold">
                {t('updates.history.requestedAt')}
              </th>
            </tr>
          </thead>
          <tbody>
            {history.data.map((update) => (
              <tr key={update.id} className="border-t">
                <td className="py-2.5 pr-4 font-medium">{nameOf(update.agentId)}</td>
                <td className="py-2.5 pr-4 font-mono text-xs">
                  {update.fromVersion} → {update.toVersion}
                </td>
                <td className="py-2.5 pr-4">
                  <UpdateStatusBadge status={update.status} />
                </td>
                <td className="text-muted-foreground py-2.5 pr-4 text-xs">
                  {update.reason === null ? '' : reason(update.reason)}
                </td>
                <td className="text-muted-foreground py-2.5">
                  {formatRelative(new Date(update.requestedAt), new Date(), i18n.language)}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    )
  }

  return (
    <Card>
      <CardHeader
        title={t('updates.history.title')}
        action={
          <select
            aria-label={t('updates.history.filter')}
            className={controlClass}
            value={agentId}
            onChange={(event) => {
              setAgentId(event.target.value)
            }}
          >
            <option value="">{t('updates.history.allAgents')}</option>
            {(agents.data ?? []).map((agent) => (
              <option key={agent.id} value={agent.id}>
                {agent.name}
              </option>
            ))}
          </select>
        }
      />
      {body}
    </Card>
  )
}
