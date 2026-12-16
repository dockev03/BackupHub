import { ShieldAlert } from 'lucide-react'
import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { MaintenanceError } from '@/maintenance/MaintenanceError'
import {
  protectionDefaults,
  useProtection,
  useSaveProtection,
  type ProtectionSettings,
} from '@/maintenance/maintenanceApi'
import { codeOf, isCodeComplete } from '@/lib/totpCode'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Field, FormMessage } from '@/pages/auth/fields'

const inRange = (value: string, min: number, max: number) => {
  const n = Number(value)
  return value.trim() !== '' && Number.isInteger(n) && n >= min && n <= max
}

/** Settings > Deletion protection (F26, S15): minimum age of a snapshot and grace period of a deletion. */
export function ProtectionCard({ canEdit }: { canEdit: boolean }) {
  const { t } = useTranslation()
  const query = useProtection()
  if (query.isPending) return <p role="status">{t('protection.loading')}</p>
  if (query.isError) {
    return (
      <p role="alert" className="text-danger text-sm">
        {t('protection.loadError')}
      </p>
    )
  }
  return <ProtectionForm settings={query.data} canEdit={canEdit} />
}

function ProtectionForm({ settings, canEdit }: { settings: ProtectionSettings; canEdit: boolean }) {
  const { t } = useTranslation()
  const ids = { age: useId(), grace: useId() }
  const save = useSaveProtection()
  const [age, setAge] = useState(String(settings.effectiveMinimumRetentionDays))
  const [grace, setGrace] = useState(String(settings.effectiveDeletionGraceHours))
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const issues = { age: !inRange(age, 1, 365), grace: !inRange(grace, 1, 720), code: !isCodeComplete(code) }
  // Going under a default is the unlock of S15: said before the code is asked, and audited by the server.
  const lowering =
    inRange(age, 1, 365) &&
    inRange(grace, 1, 720) &&
    (Number(age) < protectionDefaults.minimumRetentionDays ||
      Number(grace) < protectionDefaults.deletionGraceHours)

  function send(minimumRetentionDays: number | null, deletionGraceHours: number | null) {
    save.mutate(
      { minimumRetentionDays, deletionGraceHours, code: codeOf(code) },
      {
        onSuccess: (next) => {
          setAge(String(next.effectiveMinimumRetentionDays))
          setGrace(String(next.effectiveDeletionGraceHours))
          setSubmitted(false)
          setCode('')
        },
        // A wrong code must be typed again: never kept for the next try.
        onError: () => {
          setCode('')
        },
      },
    )
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.age || issues.grace || issues.code) return
    send(Number(age), Number(grace))
  }

  return (
    <form
      noValidate
      aria-labelledby="protection-title"
      onSubmit={onSubmit}
      className="bg-card rounded-card shadow-card flex max-w-xl flex-col gap-4 px-[22px] py-5"
    >
      <h2 id="protection-title" className="text-sm font-semibold">
        {t('protection.title')}
      </h2>
      <p
        className="bg-warning/15 flex items-start gap-2 rounded-xl px-3 py-2 text-sm"
        data-testid="drive-warning"
      >
        <ShieldAlert aria-hidden className="text-warning mt-0.5 size-4 shrink-0" />
        {t('protection.driveWarning')}
      </p>
      <div>
        <Field
          id={ids.age}
          label={t('protection.minimumAge')}
          type="number"
          min={1}
          max={365}
          value={age}
          disabled={!canEdit}
          aria-invalid={submitted && issues.age}
          onChange={(event) => {
            setAge(event.target.value)
          }}
        />
        <p className="text-muted-foreground mt-1 text-xs">
          {t('protection.minimumAgeHelp', { value: protectionDefaults.minimumRetentionDays })}
        </p>
        {submitted && issues.age && (
          <p role="alert" className="text-danger mt-1 text-xs">
            {t('protection.minimumAgeInvalid')}
          </p>
        )}
      </div>
      <div>
        <Field
          id={ids.grace}
          label={t('protection.grace')}
          type="number"
          min={1}
          max={720}
          value={grace}
          disabled={!canEdit}
          aria-invalid={submitted && issues.grace}
          onChange={(event) => {
            setGrace(event.target.value)
          }}
        />
        <p className="text-muted-foreground mt-1 text-xs">
          {t('protection.graceHelp', { value: protectionDefaults.deletionGraceHours })}
        </p>
        {submitted && issues.grace && (
          <p role="alert" className="text-danger mt-1 text-xs">
            {t('protection.graceInvalid')}
          </p>
        )}
      </div>
      {canEdit ? (
        <>
          {lowering && (
            <p
              role="alert"
              className="bg-danger-soft text-danger rounded-xl px-3 py-2 text-sm"
              data-testid="unlock-warning"
            >
              {t('protection.unlockWarning')}
            </p>
          )}
          <ReauthCodeField
            value={code}
            onChange={setCode}
            invalid={submitted && issues.code}
            help={t('maintenance.code.help')}
          />
          <MaintenanceError error={save.error} />
          <div className="flex flex-wrap items-center gap-3">
            <button type="submit" className={primaryButtonClass} disabled={save.isPending}>
              {t('protection.save')}
            </button>
            <button
              type="button"
              className={secondaryButtonClass}
              disabled={save.isPending}
              onClick={() => {
                setSubmitted(true)
                if (issues.code) return
                send(null, null)
              }}
            >
              {t('protection.reset')}
            </button>
            {save.isSuccess && <FormMessage tone="info">{t('protection.saved')}</FormMessage>}
          </div>
        </>
      ) : (
        <p className="text-muted-foreground text-xs">{t('protection.readOnly')}</p>
      )}
    </form>
  )
}
