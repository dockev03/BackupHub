import { useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { supportedLocales } from '@/brand/brand'
import { brandToFormValues, useBrandAdminState, useSaveBrand, type BrandAdminState } from '@/brand/brandAdmin'
import { changeLocale } from '@/i18n'
import { cn } from '@/lib/utils'
import { BrandImageField } from '@/pages/admin/BrandImageField'
import { Field, FormMessage, PrimaryButton } from '@/pages/auth/fields'
import { CreateDestinationFlow } from '@/destinations/CreateDestinationFlow'
import { setupProgress } from './setupStep'
import { useCreateAdmin, useServerInfo } from './setupApi'

/** Step 1: interface language (this browser; the brand's default language is set in the brand step). */
export function LanguageStep({ onNext }: { onNext: () => void }) {
  const { t, i18n } = useTranslation()
  return (
    <div className="flex flex-col gap-4">
      <p className="text-sm">{t('setup.language.help')}</p>
      <div role="group" aria-label={t('language.label')} className="flex gap-2">
        {supportedLocales.map((locale) => (
          <button
            key={locale}
            type="button"
            lang={locale}
            aria-pressed={i18n.language === locale}
            onClick={() => {
              changeLocale(locale)
            }}
            className={cn(
              'rounded-pill flex-1 border px-4 py-3 text-sm font-semibold',
              i18n.language === locale ? 'bg-ink text-ink-foreground' : 'bg-surface',
            )}
          >
            {t(`language.names.${locale}`)}
          </button>
        ))}
      </div>
      <PrimaryButton type="button" onClick={onNext}>
        {t('setup.next')}
      </PrimaryButton>
    </div>
  )
}

/** Step 2: the setup token from the server logs, then the administrator account. The server judges every value. */
export function AdminStep({ onDone }: { onDone: () => void }) {
  const { t } = useTranslation()
  const create = useCreateAdmin()
  const [token, setToken] = useState('')
  const [userName, setUserName] = useState('')
  const [displayName, setDisplayName] = useState('')
  const [password, setPassword] = useState('')
  const [confirm, setConfirm] = useState('')
  const mismatch = confirm.length > 0 && confirm !== password

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    create.mutate({ token: token.trim(), userName, password, displayName }, { onSuccess: onDone })
  }

  const error = create.error
  let message: string | null = null
  if (error instanceof ApiError) {
    if (error.status === 401) {
      message = t('setup.admin.errors.token')
    } else if (error.status === 400 && Object.keys(error.errors).length > 0) {
      // Identity error codes (PasswordTooShort...): translated, with the server's own wording as a fallback.
      message = Object.entries(error.errors)
        .map(([code, details]) => t(`setup.admin.errors.codes.${code}`, { defaultValue: details[0] ?? code }))
        .join(' ')
    } else if (error.status === 429) {
      message = t('auth.errors.tooMany')
    } else if (error.status === 404) {
      message = t('setup.admin.errors.closed')
    } else {
      message = t('auth.errors.generic')
    }
  } else if (error !== null) {
    message = t('auth.errors.generic')
  }

  return (
    <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
      <p className="text-sm">{t('setup.admin.help')}</p>
      <Field
        id="setup-token"
        label={t('setup.admin.token')}
        autoComplete="off"
        autoCapitalize="none"
        spellCheck={false}
        required
        value={token}
        onChange={(event) => {
          setToken(event.target.value)
        }}
      />
      <Field
        id="setup-user"
        label={t('auth.login.userName')}
        autoComplete="username"
        autoCapitalize="none"
        spellCheck={false}
        required
        value={userName}
        onChange={(event) => {
          setUserName(event.target.value)
        }}
      />
      <Field
        id="setup-display"
        label={t('setup.admin.displayName')}
        autoComplete="name"
        value={displayName}
        onChange={(event) => {
          setDisplayName(event.target.value)
        }}
      />
      <Field
        id="setup-password"
        label={t('auth.login.password')}
        type="password"
        autoComplete="new-password"
        required
        value={password}
        onChange={(event) => {
          setPassword(event.target.value)
        }}
      />
      <Field
        id="setup-confirm"
        label={t('setup.admin.confirm')}
        type="password"
        autoComplete="new-password"
        required
        aria-invalid={mismatch}
        value={confirm}
        onChange={(event) => {
          setConfirm(event.target.value)
        }}
      />
      {mismatch && <FormMessage tone="error">{t('setup.admin.mismatch')}</FormMessage>}
      {message !== null && <FormMessage tone="error">{message}</FormMessage>}
      <PrimaryButton
        disabled={
          create.isPending ||
          token.trim() === '' ||
          userName === '' ||
          password === '' ||
          password !== confirm
        }
      >
        {t('setup.admin.submit')}
      </PrimaryButton>
    </form>
  )
}

/** Environment variable of the server configuration (a technical name, not shown as brand text). */
const publicUrlVariable = ['BackupHub', 'PublicUrl'].join('__')

/** Step 4: the public URL, read only (it is set in the server configuration, not from the UI). */
export function UrlStep({ onNext }: { onNext: () => void }) {
  const { t } = useTranslation()
  const info = useServerInfo()
  const current = window.location.origin

  let body
  if (info.isPending) {
    body = <p role="status">{t('auth.loading')}</p>
  } else if (info.isError) {
    body = <FormMessage tone="error">{t('setup.url.failed')}</FormMessage>
  } else {
    const configured = info.data.publicUrl
    let state: 'unset' | 'same' | 'different' = 'unset'
    if (configured !== null) {
      state = new URL(configured).origin === current ? 'same' : 'different'
    }
    body = (
      <>
        <dl className="bg-surface-2 grid gap-1 rounded-xl p-4 text-sm">
          <dt className="text-muted-foreground text-xs">{t('setup.url.configured')}</dt>
          <dd data-testid="configured-url" className="font-mono break-all">
            {configured ?? t('setup.url.none')}
          </dd>
          <dt className="text-muted-foreground mt-2 text-xs">{t('setup.url.current')}</dt>
          <dd className="font-mono break-all">{current}</dd>
        </dl>
        <FormMessage tone={state === 'same' ? 'info' : 'error'}>
          {t(`setup.url.state.${state}`, { variable: publicUrlVariable })}
        </FormMessage>
      </>
    )
  }

  return (
    <div className="flex flex-col gap-4">
      <p className="text-sm">{t('setup.url.help')}</p>
      {body}
      <PrimaryButton type="button" onClick={onNext}>
        {t('setup.next')}
      </PrimaryButton>
    </div>
  )
}

/** Step 5: product name, accent color and logo, through the authenticated administration API of the brand. */
export function BrandStep({ onDone }: { onDone: () => void }) {
  const { t } = useTranslation()
  const query = useBrandAdminState()
  if (query.isPending) {
    return <p role="status">{t('auth.loading')}</p>
  }
  if (query.isError) {
    return <FormMessage tone="error">{t('brandAdmin.errors.generic')}</FormMessage>
  }
  return <BrandStepForm state={query.data} onDone={onDone} />
}

function BrandStepForm({ state, onDone }: { state: BrandAdminState; onDone: () => void }) {
  const { t } = useTranslation()
  const save = useSaveBrand()
  const [productName, setProductName] = useState(state.brand.productName)
  const [accent, setAccent] = useState(state.brand.theme.accent)

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    // Same call as Administration > Brand: the whole form, with these two values changed.
    save.mutate({ ...brandToFormValues(state.brand), productName, accent }, { onSuccess: onDone })
  }

  return (
    <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
      <p className="text-sm">{t('setup.brand.help')}</p>
      <Field
        id="setup-product"
        label={t('brandAdmin.fields.productName')}
        required
        value={productName}
        onChange={(event) => {
          setProductName(event.target.value)
        }}
      />
      <label className="flex items-center justify-between gap-3 text-sm">
        <span>{t('brandAdmin.fields.accent')}</span>
        <input
          type="color"
          value={accent.toLowerCase()}
          onChange={(event) => {
            setAccent(event.target.value.toUpperCase())
          }}
          className="h-9 w-14 cursor-pointer rounded-lg border p-0.5"
        />
      </label>
      <BrandImageField slot="light" state={state} />
      {save.isError && (
        <FormMessage tone="error">
          {save.error instanceof ApiError && save.error.status === 400
            ? t('brandAdmin.errors.invalidValue')
            : t('brandAdmin.errors.saveFailed')}
        </FormMessage>
      )}
      <div className="flex flex-wrap gap-2">
        <PrimaryButton disabled={save.isPending || productName.trim() === ''}>
          {t('setup.brand.save')}
        </PrimaryButton>
        <button type="button" onClick={onDone} className="text-muted-foreground px-3 text-sm">
          {t('setup.brand.skip')}
        </button>
      </div>
    </form>
  )
}

/**
 * Step 6 (optional): the first Google Drive destination, with the same guided flow as Destinations. The integrated OAuth
 * flow leaves the wizard for Google and comes back on the Destinations page, so the wizard's progress is dropped first.
 * No test here: it needs an agent, and none is enrolled yet.
 */
export function DestinationStep({ onDone }: { onDone: () => void }) {
  const { t } = useTranslation()
  return (
    <div className="flex flex-col gap-4">
      <p className="text-sm">{t('setup.destination.help')}</p>
      <CreateDestinationFlow
        cancelLabel={t('setup.destination.skip')}
        onCancel={onDone}
        onFinish={onDone}
        onLeave={() => {
          setupProgress.clear()
        }}
      />
      <p className="text-muted-foreground text-xs">{t('setup.destination.testLater')}</p>
    </div>
  )
}
