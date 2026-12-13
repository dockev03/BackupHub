import { useTranslation } from 'react-i18next'
import { FormMessage } from '@/pages/auth/fields'
import { notificationFailureOf, validationMessagesOf } from './notificationsApi'

/** A refused or failed call of the notification API, worded from the `code` of the problem (nothing without an error). */
export function NotificationError({ error }: { error: unknown }) {
  const { t } = useTranslation()
  const failure = notificationFailureOf(error)
  if (failure === null) return null
  const details = validationMessagesOf(error)
  return (
    <FormMessage tone="error">
      {t(`notifications.errors.${failure}`)}
      {details.length > 0 && (
        <span className="mt-1 block text-xs">
          {details.map((message) => (
            <span key={message} className="block">
              {message}
            </span>
          ))}
        </span>
      )}
    </FormMessage>
  )
}
