import { TriangleAlert } from 'lucide-react'
import { useTranslation } from 'react-i18next'
import { useMe } from '@/auth/session'

/**
 * Warning shown when the server runs in plain HTTP mode (AllowInsecureHttp): passwords and codes travel in clear text.
 * The server says so in `GET /auth/me`; before sign-in the answer is a 401 and the banner stays out.
 */
export function InsecureHttpBanner() {
  const { t } = useTranslation()
  const me = useMe()
  if (me.data?.insecureHttp !== true) {
    return null
  }
  return (
    <div
      role="alert"
      className="bg-warning/15 text-foreground rounded-card mb-4 flex items-start gap-3 px-4 py-3 text-sm"
    >
      <TriangleAlert aria-hidden className="text-warning mt-0.5 size-5 flex-none" />
      <p>
        <strong className="font-semibold">{t('banner.insecureHttp.title')}</strong>{' '}
        {t('banner.insecureHttp.text')}
      </p>
    </div>
  )
}
