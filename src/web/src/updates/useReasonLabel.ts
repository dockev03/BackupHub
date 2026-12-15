import { useTranslation } from 'react-i18next'
import { reasonKey } from './updatesApi'

/** The reason of an end as a sentence, or the code itself when it is not known (never an empty cell). */
export function useReasonLabel() {
  const { t } = useTranslation()
  return (code: string): string => {
    const key = reasonKey(code)
    return key === '' ? code : t(key)
  }
}
