import { useTranslation } from 'react-i18next'
import { FormMessage } from '@/pages/auth/fields'
import { maintenanceDetailOf, maintenanceFailureOf } from './maintenanceApi'

/** A refused or failed maintenance call, worded from the `code` of the problem details (nothing when there is no error). */
export function MaintenanceError({ error }: { error: unknown }) {
  const { t } = useTranslation()
  const failure = maintenanceFailureOf(error)
  if (failure === null) return null
  const detail = maintenanceDetailOf(error)
  return (
    <FormMessage tone="error">
      {t(`maintenance.errors.${failure}`)}
      {detail !== undefined && detail !== '' && (
        <span className="mt-1 block font-mono text-xs break-all">{detail}</span>
      )}
    </FormMessage>
  )
}
