import { useTranslation } from 'react-i18next'
import { cn } from '@/lib/utils'
import type { AgentPresence } from './agentsApi'

const styles: Record<AgentPresence, string> = {
  Online: 'bg-success-soft text-success',
  Offline: 'bg-surface-2 text-muted-foreground',
  Revoked: 'bg-danger-soft text-danger',
}

/** Online, offline or revoked, as a tinted pill with a dot (the text says it too: colour is not the only cue). */
export function PresenceBadge({ presence }: { presence: AgentPresence }) {
  const { t } = useTranslation()
  return (
    <span
      data-presence={presence}
      className={cn(
        'rounded-pill inline-flex items-center gap-1.5 px-2.5 py-1 text-xs font-semibold whitespace-nowrap',
        styles[presence],
      )}
    >
      <span aria-hidden className="size-1.5 rounded-full bg-current" />
      {t(`agents.presence.${presence}`)}
    </span>
  )
}
