import { Copy, TriangleAlert } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import type { NewRepository } from './jobsApi'

/**
 * The password of a repository created with the first job of an agent on a destination: shown this once (the server
 * answers `no-store`). It is needed to restore without BackupHub (docs/RESTORE-MANUAL.md); it can be revealed again
 * later from the Destinations page with a TOTP code.
 */
export function RepositoryPasswordDialog({
  repository,
  onClose,
}: {
  repository: NewRepository
  onClose: () => void
}) {
  const { t } = useTranslation()
  const [copied, setCopied] = useState(false)
  const [copyFailed, setCopyFailed] = useState(false)

  function copy() {
    navigator.clipboard.writeText(repository.password).then(
      () => {
        setCopied(true)
        setCopyFailed(false)
      },
      () => {
        setCopyFailed(true)
      },
    )
  }

  return (
    <Dialog title={t('jobs.repository.title')} onClose={onClose}>
      <div className="flex flex-col gap-4">
        <p className="flex items-start gap-2 text-sm">
          <TriangleAlert aria-hidden className="text-warning mt-0.5 size-4 shrink-0" />
          {t('jobs.repository.warning')}
        </p>
        <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
          <dt className="text-muted-foreground">{t('jobs.repository.path')}</dt>
          <dd className="font-mono break-all">{repository.path}</dd>
        </dl>
        <div className="flex flex-col gap-1.5">
          <span className="text-sm font-medium">{t('jobs.repository.password')}</span>
          <code
            data-testid="repository-password"
            className="bg-surface-2 rounded-xl px-3 py-2 font-mono text-sm break-all select-all"
          >
            {repository.password}
          </code>
        </div>
        <p className="text-muted-foreground text-xs">{t('jobs.repository.later')}</p>
        {copyFailed && (
          <p role="alert" className="text-danger text-xs">
            {t('jobs.repository.copyFailed')}
          </p>
        )}
        <div className="flex flex-wrap gap-2">
          <button type="button" className={primaryButtonClass} onClick={copy}>
            <Copy aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t(copied ? 'jobs.repository.copied' : 'jobs.repository.copy')}
          </button>
          <button
            type="button"
            className="bg-surface-2 rounded-pill px-4 py-2 text-sm font-semibold"
            onClick={onClose}
          >
            {t('jobs.repository.saved')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
