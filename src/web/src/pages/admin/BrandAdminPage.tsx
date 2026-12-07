import { useState, type ReactNode } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { useDraft } from '@/auth/useDraft'
import {
  applyFormValues,
  brandSlots,
  brandToFormValues,
  useBrandAdminState,
  useResetBrand,
  useSaveBrand,
  type BrandAdminState,
  type BrandFieldKey,
  type BrandFormValues,
} from '@/brand/brandAdmin'
import { BrandImageField } from './BrandImageField'
import { BrandPreview } from './BrandPreview'

const inputTypes = { url: 'url', email: 'email' } as const

const inputClass =
  'bg-surface text-foreground focus-visible:ring-ring w-full rounded-xl border px-3 py-2 text-sm outline-none focus-visible:ring-2'

/** Administration > Marque (W01, W02): texts, colors and images of the instance, with a live preview. */
export function BrandAdminPage() {
  const { t } = useTranslation()
  const query = useBrandAdminState()

  let content: ReactNode
  if (query.isPending) {
    content = <p role="status">{t('brandAdmin.loading')}</p>
  } else if (query.isError) {
    const denied =
      query.error instanceof ApiError && (query.error.status === 401 || query.error.status === 403)
    content = (
      <p role="alert">{denied ? t('brandAdmin.errors.unauthorized') : t('brandAdmin.errors.generic')}</p>
    )
  } else {
    // No key on the version: an upload or a save must not rebuild the form and lose a draft.
    content = <BrandForm state={query.data} />
  }

  return (
    <main className="mx-auto flex max-w-6xl flex-col gap-6 p-6">
      <header>
        <h1 className="text-2xl font-bold tracking-tight">{t('brandAdmin.title')}</h1>
        <p className="text-muted-foreground text-sm">{t('brandAdmin.subtitle')}</p>
      </header>
      {content}
    </main>
  )
}

function BrandForm({ state }: { state: BrandAdminState }) {
  const { t } = useTranslation()
  const saved = brandToFormValues(state.brand)
  // The draft survives a session that expires mid-edit: it comes back after signing in again.
  const draft = useDraft<BrandFormValues>('admin-brand', saved)
  const values = draft.value
  const setValues = draft.setValue
  const [confirmReset, setConfirmReset] = useState(false)
  const [fieldErrors, setFieldErrors] = useState<Partial<Record<BrandFieldKey, string>>>({})
  const [message, setMessage] = useState<{ kind: 'saved' | 'error'; text: string } | null>(null)
  const save = useSaveBrand()
  const reset = useResetBrand()

  const dirty = (Object.keys(saved) as BrandFieldKey[]).some((key) => values[key] !== saved[key])
  const previewBrand = applyFormValues(state.brand, values)

  function set(key: BrandFieldKey, value: string) {
    setValues((current) => ({ ...current, [key]: value }))
    setFieldErrors((current) => ({ ...current, [key]: undefined }))
    setMessage(null)
  }

  function onSave() {
    setMessage(null)
    save.mutate(values, {
      onSuccess: () => {
        draft.clear()
        setFieldErrors({})
        setMessage({ kind: 'saved', text: t('brandAdmin.saved') })
      },
      onError: (error) => {
        if (error instanceof ApiError && error.status === 400) {
          const errors: Partial<Record<BrandFieldKey, string>> = {}
          for (const key of Object.keys(error.errors)) {
            errors[key as BrandFieldKey] = t('brandAdmin.errors.invalidValue')
          }
          setFieldErrors(errors)
        }
        setMessage({ kind: 'error', text: t('brandAdmin.errors.saveFailed') })
      },
    })
  }

  function onReset() {
    setMessage(null)
    reset.mutate(undefined, {
      onSuccess: (next) => {
        // The draft goes back to the restored brand.
        setValues(brandToFormValues(next.brand))
        draft.clear()
        setFieldErrors({})
        setConfirmReset(false)
        setMessage({ kind: 'saved', text: t('brandAdmin.resetDone') })
      },
      onError: () => {
        setMessage({ kind: 'error', text: t('brandAdmin.errors.generic') })
      },
    })
  }

  const field = (key: BrandFieldKey, extra: { type?: string; maxLength?: number } = {}) => (
    <TextField
      key={key}
      id={`brand-${key}`}
      label={t(`brandAdmin.fields.${key}`)}
      value={values[key]}
      error={fieldErrors[key]}
      type={extra.type}
      maxLength={extra.maxLength}
      onChange={(value) => {
        set(key, value)
      }}
    />
  )

  const color = (key: 'accent' | 'accentSecondary' | 'accentSoft' | 'accentForeground') => (
    <label key={key} className="flex items-center justify-between gap-3 text-sm">
      <span>{t(`brandAdmin.fields.${key}`)}</span>
      <input
        type="color"
        value={values[key].toLowerCase()}
        onChange={(event) => {
          set(key, event.target.value.toUpperCase())
        }}
        className="h-9 w-14 cursor-pointer rounded-lg border p-0.5"
      />
    </label>
  )

  return (
    <div className="grid items-start gap-6 lg:grid-cols-[minmax(0,1fr)_380px]">
      <form
        className="flex flex-col gap-6"
        onSubmit={(event) => {
          event.preventDefault()
          onSave()
        }}
      >
        <Section title={t('brandAdmin.sections.identity')}>
          {field('productName', { maxLength: 60 })}
          {field('tagline', { maxLength: 120 })}
          <SelectField
            id="brand-defaultLocale"
            label={t('brandAdmin.fields.defaultLocale')}
            value={values.defaultLocale}
            onChange={(value) => {
              set('defaultLocale', value)
            }}
            options={[
              { value: 'fr', label: t('language.names.fr') },
              { value: 'en', label: t('language.names.en') },
            ]}
          />
          {field('footer', { maxLength: 200 })}
        </Section>

        <Section title={t('brandAdmin.sections.appearance')}>
          {color('accent')}
          {color('accentSecondary')}
          {color('accentSoft')}
          {color('accentForeground')}
          <SelectField
            id="brand-defaultTheme"
            label={t('brandAdmin.fields.defaultTheme')}
            value={values.defaultTheme}
            onChange={(value) => {
              set('defaultTheme', value)
            }}
            options={[
              { value: 'light', label: t('theme.light') },
              { value: 'dark', label: t('theme.dark') },
            ]}
          />
          <label className="flex flex-col gap-1 text-sm" htmlFor="brand-radius">
            <span className="flex justify-between">
              {t('brandAdmin.fields.radius')}
              <output htmlFor="brand-radius">
                {t('brandAdmin.radiusValue', { value: Number.parseInt(values.radius, 10) })}
              </output>
            </span>
            <input
              id="brand-radius"
              type="range"
              min={0}
              max={60}
              value={Number.parseInt(values.radius, 10)}
              onChange={(event) => {
                set('radius', `${event.target.value}px`)
              }}
            />
          </label>
          {field('fontSans', { maxLength: 64 })}
          {field('fontMono', { maxLength: 64 })}
          <p className="text-muted-foreground text-xs">{t('brandAdmin.fontHint')}</p>
        </Section>

        <Section title={t('brandAdmin.sections.links')}>
          {field('supportLink', { type: inputTypes.url })}
          {field('legalLink', { type: inputTypes.url })}
          {field('documentationLink', { type: inputTypes.url })}
          {field('supportEmail', { type: inputTypes.email })}
        </Section>

        <div className="flex flex-wrap items-center gap-3">
          <button
            type="submit"
            disabled={!dirty || save.isPending}
            className="bg-accent text-accent-foreground rounded-pill px-5 py-2.5 text-sm font-semibold disabled:opacity-50"
          >
            {save.isPending ? t('brandAdmin.saving') : t('brandAdmin.save')}
          </button>
          <button
            type="button"
            disabled={!dirty}
            onClick={() => {
              setValues(saved)
              setFieldErrors({})
              setMessage(null)
            }}
            className="text-muted-foreground rounded-pill border px-4 py-2 text-sm disabled:opacity-50"
          >
            {t('brandAdmin.discard')}
          </button>
          {message !== null && (
            <p role={message.kind === 'error' ? 'alert' : 'status'} className="text-sm">
              {message.text}
            </p>
          )}
        </div>

        <Section title={t('brandAdmin.sections.images')}>
          {brandSlots.map((slot) => (
            <BrandImageField key={slot} slot={slot} state={state} />
          ))}
        </Section>

        <div className="flex items-center gap-3 border-t pt-4">
          {confirmReset ? (
            <>
              <button
                type="button"
                disabled={reset.isPending}
                onClick={onReset}
                className="bg-danger text-on-status rounded-pill px-4 py-2 text-sm font-semibold disabled:opacity-50"
              >
                {t('brandAdmin.resetConfirm')}
              </button>
              <button
                type="button"
                onClick={() => {
                  setConfirmReset(false)
                }}
                className="text-muted-foreground rounded-pill border px-4 py-2 text-sm"
              >
                {t('brandAdmin.resetCancel')}
              </button>
            </>
          ) : (
            <button
              type="button"
              onClick={() => {
                setConfirmReset(true)
              }}
              className="text-muted-foreground rounded-pill border px-4 py-2 text-sm"
            >
              {t('brandAdmin.reset')}
            </button>
          )}
        </div>
      </form>

      <div className="lg:sticky lg:top-6">
        <BrandPreview brand={previewBrand} />
        <p className="text-muted-foreground mt-3 text-xs">{t('brandAdmin.preview.note')}</p>
      </div>
    </div>
  )
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <fieldset className="bg-surface flex flex-col gap-3 rounded-card border p-5">
      <legend className="px-1 text-sm font-semibold">{title}</legend>
      {children}
    </fieldset>
  )
}

function TextField({
  id,
  label,
  value,
  error,
  type = 'text',
  maxLength,
  onChange,
}: {
  id: string
  label: string
  value: string
  error?: string | undefined
  type?: string | undefined
  maxLength?: number | undefined
  onChange: (value: string) => void
}) {
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm">
        {label}
      </label>
      <input
        id={id}
        type={type}
        value={value}
        maxLength={maxLength}
        aria-invalid={error !== undefined}
        aria-describedby={error === undefined ? undefined : `${id}-error`}
        onChange={(event) => {
          onChange(event.target.value)
        }}
        className={inputClass}
      />
      {error !== undefined && (
        <p id={`${id}-error`} role="alert" className="text-danger text-xs">
          {error}
        </p>
      )}
    </div>
  )
}

function SelectField({
  id,
  label,
  value,
  options,
  onChange,
}: {
  id: string
  label: string
  value: string
  options: { value: string; label: string }[]
  onChange: (value: string) => void
}) {
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm">
        {label}
      </label>
      <select
        id={id}
        value={value}
        onChange={(event) => {
          onChange(event.target.value)
        }}
        className={inputClass}
      >
        {options.map((option) => (
          <option key={option.value} value={option.value}>
            {option.label}
          </option>
        ))}
      </select>
    </div>
  )
}
