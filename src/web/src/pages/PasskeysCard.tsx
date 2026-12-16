import { KeyRound } from 'lucide-react'
import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import {
  passkeyFailureOf,
  useAddPasskey,
  usePasskeys,
  useRemovePasskey,
  useRenamePasskey,
  type Passkey,
} from '@/auth/passkeysApi'
import { isWebAuthnSupported } from '@/auth/webauthn'
import { codeOf, isCodeComplete } from '@/lib/totpCode'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Field, FormMessage } from '@/pages/auth/fields'

const nameMaxLength = 64

function PasskeyError({ error }: { error: unknown }) {
  const { t } = useTranslation()
  const failure = passkeyFailureOf(error)
  return failure === null ? null : <FormMessage tone="error">{t(`passkeys.errors.${failure}`)}</FormMessage>
}

/**
 * Settings > Passkeys (10c-1, ADR-0018): passkeys of the signed-in account, used after the password in place of the
 * TOTP code. Adding or removing one asks for the current TOTP code. Any role manages its own passkeys.
 */
export function PasskeysCard() {
  const { t } = useTranslation()
  const query = usePasskeys()
  return (
    <section
      aria-labelledby="passkeys-title"
      className="bg-card rounded-card shadow-card flex max-w-xl flex-col gap-4 px-[22px] py-5"
    >
      <h2 id="passkeys-title" className="flex items-center gap-2 text-sm font-semibold">
        <KeyRound aria-hidden className="size-4" />
        {t('passkeys.title')}
      </h2>
      <p className="text-muted-foreground text-sm">{t('passkeys.help')}</p>
      {query.isPending && <p role="status">{t('passkeys.loading')}</p>}
      {query.isError && (
        <p role="alert" className="text-danger text-sm">
          {t('passkeys.loadError')}
        </p>
      )}
      {query.isSuccess && (
        <>
          {query.data.items.length === 0 ? (
            <p className="text-muted-foreground text-sm">{t('passkeys.empty')}</p>
          ) : (
            <ul className="flex flex-col gap-2" aria-label={t('passkeys.list')}>
              {query.data.items.map((passkey) => (
                <PasskeyRow key={passkey.id} passkey={passkey} />
              ))}
            </ul>
          )}
          {!query.data.available || !isWebAuthnSupported() ? (
            <FormMessage tone="info">{t('passkeys.unavailable')}</FormMessage>
          ) : query.data.items.length >= query.data.max ? (
            <FormMessage tone="info">{t('passkeys.limit', { max: query.data.max })}</FormMessage>
          ) : (
            <AddPasskeyForm />
          )}
        </>
      )}
    </section>
  )
}

function AddPasskeyForm() {
  const { t } = useTranslation()
  const nameId = useId()
  const add = useAddPasskey()
  const [name, setName] = useState('')
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const issues = { name: name.trim().length === 0, code: !isCodeComplete(code) }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.name || issues.code) return
    add.mutate(
      { name: name.trim(), code: codeOf(code) },
      {
        onSuccess: () => {
          setName('')
          setSubmitted(false)
        },
        // A code is never kept for another try.
        onSettled: () => {
          setCode('')
        },
      },
    )
  }

  return (
    <form noValidate onSubmit={onSubmit} className="flex flex-col gap-3" aria-label={t('passkeys.add')}>
      <div>
        <Field
          id={nameId}
          label={t('passkeys.name')}
          value={name}
          maxLength={nameMaxLength}
          placeholder={t('passkeys.namePlaceholder')}
          aria-invalid={submitted && issues.name}
          onChange={(event) => {
            setName(event.target.value)
          }}
        />
        {submitted && issues.name && (
          <p role="alert" className="text-danger mt-1 text-xs">
            {t('passkeys.nameRequired')}
          </p>
        )}
      </div>
      <ReauthCodeField
        value={code}
        onChange={setCode}
        invalid={submitted && issues.code}
        help={t('passkeys.codeHelp')}
      />
      <PasskeyError error={add.error} />
      <div className="flex flex-wrap items-center gap-3">
        <button type="submit" className={primaryButtonClass} disabled={add.isPending}>
          {t('passkeys.add')}
        </button>
        {add.isSuccess && <FormMessage tone="info">{t('passkeys.added')}</FormMessage>}
      </div>
    </form>
  )
}

function PasskeyRow({ passkey }: { passkey: Passkey }) {
  const { t, i18n } = useTranslation()
  const nameId = useId()
  const rename = useRenamePasskey()
  const remove = useRemovePasskey()
  const [mode, setMode] = useState<'view' | 'rename' | 'remove'>('view')
  const [name, setName] = useState(passkey.name)
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const created = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium' }).format(
    new Date(passkey.createdAt),
  )

  function back() {
    setMode('view')
    setSubmitted(false)
    setCode('')
    setName(passkey.name)
    rename.reset()
    remove.reset()
  }

  function onRename(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (name.trim().length === 0) return
    rename.mutate({ id: passkey.id, name: name.trim() }, { onSuccess: back })
  }

  function onRemove(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (!isCodeComplete(code)) return
    remove.mutate(
      { id: passkey.id, code: codeOf(code) },
      {
        onError: () => {
          setCode('')
        },
      },
    )
  }

  return (
    <li className="bg-surface-2 flex flex-col gap-3 rounded-xl px-3 py-2.5" data-testid="passkey-row">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <p className="truncate text-sm font-medium">{passkey.name}</p>
          <p className="text-muted-foreground text-xs">
            {t('passkeys.createdAt', { date: created })}
            {passkey.backedUp ? ` · ${t('passkeys.synced')}` : ''}
          </p>
        </div>
        {mode === 'view' && (
          <div className="flex gap-2">
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setMode('rename')
              }}
              aria-label={t('passkeys.renameOf', { name: passkey.name })}
            >
              {t('passkeys.rename')}
            </button>
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setMode('remove')
              }}
              aria-label={t('passkeys.removeOf', { name: passkey.name })}
            >
              {t('passkeys.remove')}
            </button>
          </div>
        )}
      </div>
      {mode === 'rename' && (
        <form noValidate onSubmit={onRename} className="flex flex-col gap-3">
          <Field
            id={nameId}
            label={t('passkeys.name')}
            value={name}
            maxLength={nameMaxLength}
            aria-invalid={submitted && name.trim().length === 0}
            onChange={(event) => {
              setName(event.target.value)
            }}
          />
          <PasskeyError error={rename.error} />
          <div className="flex gap-2">
            <button type="submit" className={primaryButtonClass} disabled={rename.isPending}>
              {t('passkeys.save')}
            </button>
            <button type="button" className={secondaryButtonClass} onClick={back}>
              {t('passkeys.cancel')}
            </button>
          </div>
        </form>
      )}
      {mode === 'remove' && (
        <form noValidate onSubmit={onRemove} className="flex flex-col gap-3">
          <p className="text-sm">{t('passkeys.removeConfirm', { name: passkey.name })}</p>
          <ReauthCodeField
            value={code}
            onChange={setCode}
            invalid={submitted && !isCodeComplete(code)}
            help={t('passkeys.codeHelp')}
          />
          <PasskeyError error={remove.error} />
          <div className="flex gap-2">
            <button type="submit" className={dangerButtonClass} disabled={remove.isPending}>
              {t('passkeys.remove')}
            </button>
            <button type="button" className={secondaryButtonClass} onClick={back}>
              {t('passkeys.cancel')}
            </button>
          </div>
        </form>
      )}
    </li>
  )
}
