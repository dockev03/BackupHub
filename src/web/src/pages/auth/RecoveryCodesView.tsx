import { Copy, Download } from 'lucide-react'
import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { PrimaryButton } from './fields'

/** The recovery codes, shown once: copy, download, then an explicit "I kept them" before going on. */
export function RecoveryCodesView({
  codes,
  onAcknowledge,
}: {
  codes: readonly string[]
  onAcknowledge: () => void
}) {
  const { t } = useTranslation()
  const [kept, setKept] = useState(false)
  const [copied, setCopied] = useState(false)
  const text = codes.join('\n')

  function copy() {
    void navigator.clipboard.writeText(text).then(
      () => {
        setCopied(true)
      },
      () => {
        setCopied(false)
      },
    )
  }

  function download() {
    const url = URL.createObjectURL(new Blob([`${text}\n`], { type: 'text/plain' }))
    const link = document.createElement('a')
    link.href = url
    link.download = 'recovery-codes.txt'
    link.click()
    URL.revokeObjectURL(url)
  }

  return (
    <div className="flex flex-col gap-4">
      <p className="text-sm">{t('auth.codes.help')}</p>
      <p role="alert" className="bg-warning/15 rounded-xl px-3 py-2 text-sm font-medium">
        {t('auth.codes.once')}
      </p>
      <ul
        aria-label={t('auth.codes.list')}
        className="bg-surface-2 grid grid-cols-2 gap-x-4 gap-y-2 rounded-xl p-4 font-mono text-sm"
      >
        {codes.map((code) => (
          <li key={code}>{code}</li>
        ))}
      </ul>
      <div className="flex flex-wrap gap-2">
        <button
          type="button"
          onClick={copy}
          className="bg-surface-2 rounded-pill flex items-center gap-2 px-4 py-2 text-sm font-medium"
        >
          <Copy aria-hidden className="size-4" />
          {copied ? t('auth.codes.copied') : t('auth.codes.copy')}
        </button>
        <button
          type="button"
          onClick={download}
          className="bg-surface-2 rounded-pill flex items-center gap-2 px-4 py-2 text-sm font-medium"
        >
          <Download aria-hidden className="size-4" />
          {t('auth.codes.download')}
        </button>
      </div>
      <label className="flex items-start gap-2 text-sm">
        <input
          type="checkbox"
          checked={kept}
          onChange={(event) => {
            setKept(event.target.checked)
          }}
          className="mt-0.5"
        />
        {t('auth.codes.kept')}
      </label>
      <PrimaryButton type="button" disabled={!kept} onClick={onAcknowledge}>
        {t('auth.codes.continue')}
      </PrimaryButton>
    </div>
  )
}
