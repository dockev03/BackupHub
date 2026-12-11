import { useState, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import {
  useEmailSettings,
  useOutbox,
  useSaveEmailSettings,
  useSendTestEmail,
  type EmailSettings,
  type SmtpSecurity,
} from '@/alerts/alertsApi'
import { FormMessage, inputClass } from '@/pages/auth/fields'

const securityModes: readonly SmtpSecurity[] = ['startTls', 'sslOnConnect', 'none']
const defaultPorts: Record<SmtpSecurity, number> = { none: 25, startTls: 587, sslOnConnect: 465 }

/** Administration > E-mail (F36): the SMTP server used for the alerts, a test message and the send queue. */
export function EmailAdminPage() {
  const { t } = useTranslation()
  const query = useEmailSettings()
  let content: ReactNode
  if (query.isPending) {
    content = <p role="status">{t('emailAdmin.loading')}</p>
  } else if (query.isError) {
    content = <p role="alert">{t('emailAdmin.errors.load')}</p>
  } else {
    content = (
      <>
        <SmtpForm settings={query.data} />
        <TestCard configured={query.data.configured} />
        <OutboxCard />
      </>
    )
  }
  return (
    <main className="mx-auto flex max-w-3xl flex-col gap-6 p-6">
      <header>
        <h1 className="text-2xl font-bold tracking-tight">{t('emailAdmin.title')}</h1>
        <p className="text-muted-foreground text-sm">{t('emailAdmin.subtitle')}</p>
      </header>
      {content}
    </main>
  )
}

function Card({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="bg-surface rounded-card flex flex-col gap-3 border p-5">
      <h2 className="text-sm font-semibold">{title}</h2>
      {children}
    </section>
  )
}

function SmtpForm({ settings }: { settings: EmailSettings }) {
  const { t } = useTranslation()
  const save = useSaveEmailSettings()
  const [host, setHost] = useState(settings.host)
  const [port, setPort] = useState(String(settings.port))
  const [security, setSecurity] = useState<SmtpSecurity>(settings.security)
  const [username, setUsername] = useState(settings.username ?? '')
  const [password, setPassword] = useState('')
  const [clearPassword, setClearPassword] = useState(false)
  const [fromAddress, setFromAddress] = useState(settings.fromAddress)
  const [fromName, setFromName] = useState(settings.fromName ?? '')
  const [saved, setSaved] = useState(false)
  const fieldErrors = save.error instanceof ApiError ? save.error.errors : {}
  const failed = save.isError && Object.keys(fieldErrors).length === 0

  return (
    <form
      noValidate
      onSubmit={(event) => {
        event.preventDefault()
        setSaved(false)
        save.mutate(
          {
            host: host.trim(),
            port: Number.parseInt(port, 10) || 0,
            security,
            username: username.trim() === '' ? null : username.trim(),
            ...(password === '' ? {} : { password }),
            clearPassword,
            fromAddress: fromAddress.trim(),
            fromName: fromName.trim() === '' ? null : fromName.trim(),
          },
          {
            onSuccess: () => {
              setPassword('')
              setClearPassword(false)
              setSaved(true)
            },
          },
        )
      }}
    >
      <Card title={t('emailAdmin.smtp.title')}>
        <div className="grid gap-4 sm:grid-cols-2">
          <TextField
            id="smtp-host"
            label={t('emailAdmin.smtp.host')}
            value={host}
            error={fieldErrors['host']}
            onChange={setHost}
          />
          <TextField
            id="smtp-port"
            label={t('emailAdmin.smtp.port')}
            type="number"
            value={port}
            error={fieldErrors['port']}
            onChange={setPort}
          />
          <div className="flex flex-col gap-1.5">
            <label htmlFor="smtp-security" className="text-sm font-medium">
              {t('emailAdmin.smtp.security')}
            </label>
            <select
              id="smtp-security"
              className={inputClass}
              value={security}
              onChange={(event) => {
                const next = event.target.value as SmtpSecurity
                // Follow the usual port while it is still the one of the previous mode.
                if (port === String(defaultPorts[security])) setPort(String(defaultPorts[next]))
                setSecurity(next)
              }}
            >
              {securityModes.map((value) => (
                <option key={value} value={value}>
                  {t(`emailAdmin.security.${value}`)}
                </option>
              ))}
            </select>
          </div>
          <TextField
            id="smtp-username"
            label={t('emailAdmin.smtp.username')}
            value={username}
            onChange={setUsername}
          />
          <TextField
            id="smtp-password"
            label={t('emailAdmin.smtp.password')}
            type="password"
            value={password}
            autoComplete="new-password"
            placeholder={settings.hasPassword && !clearPassword ? t('emailAdmin.smtp.passwordKept') : ''}
            onChange={setPassword}
          />
          {settings.hasPassword && (
            <label className="flex items-center gap-2 self-end pb-2 text-sm">
              <input
                type="checkbox"
                checked={clearPassword}
                onChange={(event) => {
                  setClearPassword(event.target.checked)
                }}
              />
              {t('emailAdmin.smtp.clearPassword')}
            </label>
          )}
          <TextField
            id="smtp-from"
            label={t('emailAdmin.smtp.fromAddress')}
            type="email"
            value={fromAddress}
            error={fieldErrors['fromAddress']}
            onChange={setFromAddress}
          />
          <TextField
            id="smtp-from-name"
            label={t('emailAdmin.smtp.fromName')}
            value={fromName}
            onChange={setFromName}
          />
        </div>
        <p className="text-muted-foreground text-xs">{t('emailAdmin.smtp.help')}</p>
        <div className="flex flex-wrap items-center gap-3">
          <button
            type="submit"
            disabled={save.isPending}
            className="bg-accent text-accent-foreground rounded-pill px-5 py-2.5 text-sm font-semibold disabled:opacity-60"
          >
            {t('emailAdmin.smtp.save')}
          </button>
          {saved && <FormMessage tone="info">{t('emailAdmin.smtp.saved')}</FormMessage>}
          {failed && <FormMessage tone="error">{t('emailAdmin.errors.save')}</FormMessage>}
        </div>
      </Card>
    </form>
  )
}

function TextField({
  id,
  label,
  value,
  error,
  onChange,
  ...rest
}: {
  id: string
  label: string
  value: string
  error?: readonly string[] | undefined
  onChange: (value: string) => void
  type?: string
  autoComplete?: string
  placeholder?: string
}) {
  return (
    <div className="flex flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <input
        id={id}
        className={inputClass}
        value={value}
        aria-invalid={error !== undefined}
        onChange={(event) => {
          onChange(event.target.value)
        }}
        {...rest}
      />
      {error !== undefined && (
        <p role="alert" className="text-danger text-xs">
          {error.join(' ')}
        </p>
      )}
    </div>
  )
}

function TestCard({ configured }: { configured: boolean }) {
  const { t } = useTranslation()
  const [recipient, setRecipient] = useState('')
  const test = useSendTestEmail()
  const code = test.error instanceof ApiError ? test.error.code : undefined
  return (
    <Card title={t('emailAdmin.test.title')}>
      <form
        className="flex flex-wrap items-end gap-3"
        noValidate
        onSubmit={(event) => {
          event.preventDefault()
          test.mutate(recipient.trim())
        }}
      >
        <div className="min-w-[240px] flex-1">
          <TextField
            id="test-recipient"
            label={t('emailAdmin.test.recipient')}
            type="email"
            value={recipient}
            onChange={setRecipient}
          />
        </div>
        <button
          type="submit"
          disabled={!configured || recipient.trim() === '' || test.isPending}
          className="rounded-pill border px-5 py-2.5 text-sm font-semibold disabled:opacity-50"
        >
          {t('emailAdmin.test.send')}
        </button>
      </form>
      {!configured && <p className="text-muted-foreground text-xs">{t('emailAdmin.test.notConfigured')}</p>}
      {test.isSuccess && <FormMessage tone="info">{t('emailAdmin.test.sent')}</FormMessage>}
      {test.isError && (
        <FormMessage tone="error">
          {t(code === 'invalid_recipient' ? 'emailAdmin.test.invalidRecipient' : 'emailAdmin.test.failed')}
          {test.error instanceof ApiError &&
            test.error.detail !== undefined &&
            code !== 'invalid_recipient' && <> {test.error.detail}</>}
        </FormMessage>
      )}
    </Card>
  )
}

function OutboxCard() {
  const { t, i18n } = useTranslation()
  const dateTime = (iso: string) =>
    new Intl.DateTimeFormat(i18n.language, { dateStyle: 'short', timeStyle: 'short' }).format(new Date(iso))
  const outbox = useOutbox()
  return (
    <Card title={t('emailAdmin.outbox.title')}>
      {outbox.isPending && <p role="status">{t('emailAdmin.loading')}</p>}
      {outbox.isError && <p role="alert">{t('emailAdmin.errors.load')}</p>}
      {outbox.isSuccess && outbox.data.length === 0 && (
        <p className="text-muted-foreground text-sm">{t('emailAdmin.outbox.empty')}</p>
      )}
      {outbox.isSuccess && outbox.data.length > 0 && (
        <div className="overflow-x-auto">
          <table className="w-full text-left text-sm">
            <thead className="text-muted-foreground text-xs">
              <tr>
                <th className="py-1 pr-3 font-medium">{t('emailAdmin.outbox.date')}</th>
                <th className="py-1 pr-3 font-medium">{t('emailAdmin.outbox.kind')}</th>
                <th className="py-1 pr-3 font-medium">{t('emailAdmin.outbox.recipients')}</th>
                <th className="py-1 pr-3 font-medium">{t('emailAdmin.outbox.status')}</th>
              </tr>
            </thead>
            <tbody>
              {outbox.data.map((mail) => (
                <tr key={mail.id} className="border-t align-top">
                  <td className="py-2 pr-3 whitespace-nowrap">{dateTime(mail.createdAt)}</td>
                  <td className="py-2 pr-3">
                    {t(`emailAdmin.kinds.${mail.kind}`, { defaultValue: mail.kind })}
                    {mail.jobName !== null && (
                      <span className="text-muted-foreground block text-xs">{mail.jobName}</span>
                    )}
                  </td>
                  <td className="py-2 pr-3">{mail.recipients.join(', ')}</td>
                  <td className="py-2 pr-3">
                    <span
                      className={
                        mail.status === 'failed'
                          ? 'text-danger'
                          : mail.status === 'sent'
                            ? 'text-success'
                            : 'text-muted-foreground'
                      }
                    >
                      {t(`emailAdmin.status.${mail.status}`)}
                    </span>
                    {mail.lastError !== null && mail.status !== 'sent' && (
                      <span className="text-muted-foreground block text-xs">{mail.lastError}</span>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </Card>
  )
}
