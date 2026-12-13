import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Dialog } from '@/components/ui/dialog'
import { Field } from '@/pages/auth/fields'
import { NotificationError } from './NotificationError'
import {
  channelTypes,
  maxRecipients,
  parseRecipients,
  useSaveChannel,
  type ChannelInput,
  type ChannelType,
  type NotificationChannel,
} from './notificationsApi'

const emailPattern = /^[^\s@]+@[^\s@]+\.[^\s@]+$/
const telegramToken = /^\d+:[A-Za-z0-9_-]{20,}$/
const telegramChat = /^(-?\d+|@[A-Za-z0-9_]{3,})$/
const maxName = 100

function isHttpUrl(value: string) {
  try {
    const url = new URL(value)
    return (url.protocol === 'http:' || url.protocol === 'https:') && value.length <= 2048
  } catch {
    return false
  }
}

type FieldName = 'name' | 'recipients' | 'url' | 'token' | 'chatId'

/**
 * Creates or edits a channel (F30, F31). The URL and the token are write-only: an edit never shows them, and leaving
 * the box empty keeps the stored value.
 */
export function ChannelDialog({
  channel,
  onClose,
}: {
  channel: NotificationChannel | null
  onClose: () => void
}) {
  const { t } = useTranslation()
  const save = useSaveChannel()
  const ids = {
    type: useId(),
    enabled: useId(),
    recipients: useId(),
    clear: useId(),
    name: useId(),
    url: useId(),
    chatId: useId(),
    botToken: useId(),
    ntfyToken: useId(),
  }
  const creating = channel === null
  const [type, setType] = useState<ChannelType>(channel?.type ?? 'email')
  const [name, setName] = useState(channel?.name ?? '')
  const [enabled, setEnabled] = useState(channel?.enabled ?? true)
  const [recipients, setRecipients] = useState((channel?.recipients ?? []).join('\n'))
  const [chatId, setChatId] = useState(channel?.chatId ?? '')
  const [url, setUrl] = useState('')
  const [token, setToken] = useState('')
  const [clearToken, setClearToken] = useState(false)
  const [submitted, setSubmitted] = useState(false)

  const addresses = parseRecipients(recipients)
  const needsUrl = type !== 'email' && type !== 'telegram'
  const hasUrl = channel?.hasUrl === true
  const hasToken = channel?.hasToken === true && !clearToken
  const issues: Record<FieldName, boolean> = {
    name: name.trim() === '' || name.trim().length > maxName,
    recipients:
      type === 'email' && (addresses.length > maxRecipients || addresses.some((a) => !emailPattern.test(a))),
    url: needsUrl && (url.trim() === '' ? !hasUrl : !isHttpUrl(url.trim())),
    token:
      type === 'telegram' ? (token.trim() === '' ? !hasToken : !telegramToken.test(token.trim())) : false,
    chatId: type === 'telegram' && !telegramChat.test(chatId.trim()),
  }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (Object.values(issues).some(Boolean)) return
    const input: ChannelInput = { type, name: name.trim(), enabled }
    if (type === 'email') input.recipients = addresses
    if (type === 'telegram') input.chatId = chatId.trim()
    if (needsUrl && url.trim() !== '') input.url = url.trim()
    if ((type === 'telegram' || type === 'ntfy') && token.trim() !== '') input.token = token.trim()
    if (type === 'ntfy' && clearToken) input.clearToken = true
    save.mutate({ id: channel?.id ?? null, input }, { onSuccess: onClose })
  }

  const invalid = (field: FieldName) => submitted && issues[field]
  const secretPlaceholder = (stored: boolean) => (stored ? t('notifications.channel.secretKept') : undefined)

  return (
    <Dialog
      title={creating ? t('notifications.channel.createTitle') : t('notifications.channel.editTitle')}
      onClose={onClose}
      busy={save.isPending}
      className="max-w-[560px]"
    >
      <form onSubmit={onSubmit} className="flex flex-col gap-4" noValidate>
        <div className="flex flex-col gap-1.5">
          <label htmlFor={ids.type} className="text-sm font-medium">
            {t('notifications.channel.type')}
          </label>
          <select
            id={ids.type}
            value={type}
            disabled={!creating}
            className="bg-surface text-foreground focus-visible:ring-ring rounded-xl border px-3 py-2.5 text-base outline-none focus-visible:ring-2 disabled:opacity-60 sm:text-sm"
            onChange={(event) => {
              setType(event.target.value as ChannelType)
            }}
          >
            {channelTypes.map((value) => (
              <option key={value} value={value}>
                {t(`notifications.types.${value}`)}
              </option>
            ))}
          </select>
          <p className="text-muted-foreground text-xs">{t(`notifications.channel.typeHelp.${type}`)}</p>
        </div>

        <div>
          <Field
            id={ids.name}
            label={t('notifications.channel.name')}
            value={name}
            maxLength={maxName}
            aria-invalid={invalid('name')}
            onChange={(event) => {
              setName(event.target.value)
            }}
          />
          {invalid('name') && <FieldError>{t('notifications.channel.nameInvalid')}</FieldError>}
        </div>

        {type === 'email' && (
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.recipients} className="text-sm font-medium">
              {t('notifications.channel.recipients')}
            </label>
            <textarea
              id={ids.recipients}
              rows={3}
              value={recipients}
              aria-invalid={invalid('recipients')}
              className="bg-surface text-foreground focus-visible:ring-ring w-full rounded-xl border px-3 py-2.5 font-mono text-base outline-none focus-visible:ring-2 sm:text-sm"
              onChange={(event) => {
                setRecipients(event.target.value)
              }}
            />
            <p className="text-muted-foreground text-xs">
              {t('notifications.channel.recipientsHelp', { max: maxRecipients })}
            </p>
            {invalid('recipients') && (
              <FieldError>{t('notifications.channel.recipientsInvalid', { max: maxRecipients })}</FieldError>
            )}
          </div>
        )}

        {needsUrl && (
          <div>
            <Field
              id={ids.url}
              label={t(`notifications.channel.urlLabel.${type}`)}
              type="url"
              autoComplete="off"
              spellCheck={false}
              value={url}
              placeholder={secretPlaceholder(hasUrl)}
              aria-invalid={invalid('url')}
              onChange={(event) => {
                setUrl(event.target.value)
              }}
            />
            {hasUrl && channel.urlHost !== null && (
              <p className="text-muted-foreground mt-1 text-xs">
                {t('notifications.channel.urlStored', { host: channel.urlHost })}
              </p>
            )}
            {invalid('url') && <FieldError>{t('notifications.channel.urlInvalid')}</FieldError>}
          </div>
        )}

        {type === 'telegram' && (
          <>
            <div>
              <Field
                id={ids.chatId}
                label={t('notifications.channel.chatId')}
                autoComplete="off"
                value={chatId}
                aria-invalid={invalid('chatId')}
                onChange={(event) => {
                  setChatId(event.target.value)
                }}
              />
              {invalid('chatId') && <FieldError>{t('notifications.channel.chatIdInvalid')}</FieldError>}
            </div>
            <div>
              <Field
                id={ids.botToken}
                label={t('notifications.channel.botToken')}
                type="password"
                autoComplete="off"
                spellCheck={false}
                value={token}
                placeholder={secretPlaceholder(hasToken)}
                aria-invalid={invalid('token')}
                onChange={(event) => {
                  setToken(event.target.value)
                }}
              />
              {invalid('token') && <FieldError>{t('notifications.channel.botTokenInvalid')}</FieldError>}
            </div>
          </>
        )}

        {type === 'ntfy' && (
          <div>
            <Field
              id={ids.ntfyToken}
              label={t('notifications.channel.ntfyToken')}
              type="password"
              autoComplete="off"
              spellCheck={false}
              value={token}
              disabled={clearToken}
              placeholder={secretPlaceholder(hasToken)}
              onChange={(event) => {
                setToken(event.target.value)
              }}
            />
            {channel?.hasToken === true && (
              <label htmlFor={ids.clear} className="mt-2 flex items-center gap-2 text-sm">
                <input
                  id={ids.clear}
                  type="checkbox"
                  checked={clearToken}
                  onChange={(event) => {
                    setClearToken(event.target.checked)
                    if (event.target.checked) setToken('')
                  }}
                />
                {t('notifications.channel.clearToken')}
              </label>
            )}
          </div>
        )}

        <label htmlFor={ids.enabled} className="flex items-center gap-2 text-sm">
          <input
            id={ids.enabled}
            type="checkbox"
            checked={enabled}
            onChange={(event) => {
              setEnabled(event.target.checked)
            }}
          />
          {t('notifications.channel.enabled')}
        </label>

        <NotificationError error={save.error} />
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={save.isPending}>
            {t('notifications.channel.save')}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={save.isPending} onClick={onClose}>
            {t('notifications.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

function FieldError({ children }: { children: string }) {
  return (
    <p role="alert" className="text-danger mt-1 text-xs">
      {children}
    </p>
  )
}
