import { Download, TriangleAlert } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass } from '@/agents/controls'
import { Card, CardHeader } from '@/components/ui/card'
import { codeOf, isCodeComplete } from '@/lib/totpCode'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Field, FormMessage } from '@/pages/auth/fields'
import {
  configurationErrorKey,
  configurationLimits,
  saveFile,
  useExportConfiguration,
} from './configurationApi'
import { passphraseIssue } from './passphrase'

/** Administration > Configuration, export: an encrypted file, with or without the secrets (TOTP code with them). */
export function ExportCard() {
  const { t } = useTranslation()
  const ids = { pass: useId(), confirm: useId(), secrets: useId() }
  const exporting = useExportConfiguration()
  const [passphrase, setPassphrase] = useState('')
  const [confirmation, setConfirmation] = useState('')
  const [includeSecrets, setIncludeSecrets] = useState(false)
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const [done, setDone] = useState<string | null>(null)

  const issue = passphraseIssue(passphrase)
  const mismatch = passphrase !== confirmation
  const codeMissing = includeSecrets && !isCodeComplete(code)
  const failure = exporting.isError ? configurationErrorKey(exporting.error) : null

  function submit() {
    setSubmitted(true)
    setDone(null)
    if (issue !== null || mismatch || codeMissing) return
    exporting.mutate(
      { passphrase, includeSecrets, ...(includeSecrets ? { code: codeOf(code) } : {}) },
      {
        onSuccess: (file) => {
          saveFile(file, 'configuration.bhcfg')
          setDone(file.filename ?? 'configuration.bhcfg')
          setPassphrase('')
          setConfirmation('')
          setCode('')
          setSubmitted(false)
        },
        onError: () => {
          // A refused code is never kept: the next one is typed again.
          setCode('')
        },
      },
    )
  }

  return (
    <Card>
      <CardHeader title={t('configuration.export.title')} />
      <p className="text-muted-foreground mb-4 text-sm">{t('configuration.export.intro')}</p>
      <form
        noValidate
        className="flex flex-col gap-4"
        onSubmit={(event) => {
          event.preventDefault()
          submit()
        }}
      >
        <Field
          id={ids.pass}
          label={t('configuration.passphrase.label')}
          type="password"
          autoComplete="new-password"
          value={passphrase}
          aria-invalid={submitted && issue !== null}
          onChange={(event) => {
            setPassphrase(event.target.value)
          }}
        />
        <p className="text-muted-foreground -mt-2 text-xs">
          {t('configuration.passphrase.help', { min: configurationLimits.passphraseMin })}
        </p>
        {submitted && issue !== null && (
          <p role="alert" className="text-danger -mt-2 text-xs">
            {t(`configuration.passphrase.issues.${issue}`, {
              min: configurationLimits.passphraseMin,
              max: configurationLimits.passphraseMax,
            })}
          </p>
        )}
        <Field
          id={ids.confirm}
          label={t('configuration.passphrase.confirm')}
          type="password"
          autoComplete="new-password"
          value={confirmation}
          aria-invalid={submitted && mismatch}
          onChange={(event) => {
            setConfirmation(event.target.value)
          }}
        />
        {submitted && mismatch && (
          <p role="alert" className="text-danger -mt-2 text-xs">
            {t('configuration.passphrase.mismatch')}
          </p>
        )}
        <div className="flex flex-col gap-2">
          <label htmlFor={ids.secrets} className="flex items-center gap-2 text-sm font-medium">
            <input
              id={ids.secrets}
              type="checkbox"
              checked={includeSecrets}
              onChange={(event) => {
                setIncludeSecrets(event.target.checked)
              }}
            />
            {t('configuration.export.includeSecrets')}
          </label>
          <p className="text-muted-foreground text-xs">{t('configuration.export.secretsHelp')}</p>
        </div>
        {includeSecrets && (
          <>
            <p
              className="bg-surface-2 flex items-start gap-2 rounded-xl px-3 py-2 text-sm"
              data-testid="secrets-warning"
            >
              <TriangleAlert aria-hidden className="text-warning mt-0.5 size-4 shrink-0" />
              {t('configuration.export.secretsWarning')}
            </p>
            <ReauthCodeField
              value={code}
              onChange={setCode}
              invalid={submitted && codeMissing}
              help={t('configuration.export.codeHelp')}
            />
          </>
        )}
        {failure !== null && <FormMessage tone="error">{t(`configuration.errors.${failure}`)}</FormMessage>}
        {done !== null && (
          <FormMessage tone="info">{t('configuration.export.done', { name: done })}</FormMessage>
        )}
        <div>
          <button type="submit" className={primaryButtonClass} disabled={exporting.isPending}>
            <Download aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t(exporting.isPending ? 'configuration.export.working' : 'configuration.export.submit')}
          </button>
        </div>
      </form>
    </Card>
  )
}
