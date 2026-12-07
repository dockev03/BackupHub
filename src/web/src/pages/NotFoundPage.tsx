import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'

export function NotFoundPage() {
  const { t } = useTranslation()
  return (
    <main className="flex flex-col items-start gap-3">
      <h1 className="text-2xl font-bold tracking-tight">{t('pages.notFound')}</h1>
      <Link to="/" className="text-accent text-sm font-medium">
        {t('pages.backHome')}
      </Link>
    </main>
  )
}
