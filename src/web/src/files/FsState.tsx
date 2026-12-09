import { Clock, FolderX, Loader, ShieldAlert, TriangleAlert, WifiOff, type LucideIcon } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import type { FsErrorKind } from './filesApi'

const icons: Record<FsErrorKind, LucideIcon> = {
  offline: WifiOff,
  timeout: Clock,
  busy: Loader,
  forbidden: ShieldAlert,
  notFound: FolderX,
  invalid: TriangleAlert,
  unavailable: TriangleAlert,
}

/** What replaces the list when a folder cannot be read, worded from the `code` of the problem details. */
export function FsState({
  kind,
  retrying,
  onRetry,
  onBackToRoots,
  onBackToParent,
}: {
  kind: FsErrorKind
  retrying: boolean
  onRetry: () => void
  onBackToRoots: () => void
  onBackToParent: () => void
}) {
  const { t } = useTranslation()
  const Icon = icons[kind]
  return (
    <div
      role="alert"
      data-fs-state={kind}
      className="bg-surface-2 flex flex-col items-center gap-3 rounded-2xl px-6 py-10 text-center"
    >
      <Icon aria-hidden className="text-muted-foreground size-8" />
      <h3 className="text-base font-bold">{t(`agents.files.states.${kind}.title`)}</h3>
      <p className="text-muted-foreground max-w-md text-sm">{t(`agents.files.states.${kind}.body`)}</p>
      <div className="flex flex-wrap justify-center gap-2">
        {kind === 'forbidden' || kind === 'invalid' ? (
          <button type="button" className={primaryButtonClass} onClick={onBackToRoots}>
            {t('agents.files.backToRoots')}
          </button>
        ) : null}
        {kind === 'notFound' ? (
          <button type="button" className={primaryButtonClass} onClick={onBackToParent}>
            {t('agents.files.backToParent')}
          </button>
        ) : null}
        {kind !== 'forbidden' && kind !== 'notFound' && kind !== 'invalid' ? (
          <button type="button" className={primaryButtonClass} disabled={retrying} onClick={onRetry}>
            {t('agents.files.retry')}
          </button>
        ) : null}
        {kind === 'notFound' ? (
          <button type="button" className={secondaryButtonClass} onClick={onBackToRoots}>
            {t('agents.files.backToRoots')}
          </button>
        ) : null}
      </div>
    </div>
  )
}
