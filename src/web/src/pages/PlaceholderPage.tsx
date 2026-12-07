import { useTranslation } from 'react-i18next'

/** Empty page of the shell: title and a line saying it comes later. The content arrives with its phase. */
export function PlaceholderPage({
  id,
}: {
  id: 'dashboard' | 'agents' | 'jobs' | 'runs' | 'destinations' | 'audit'
}) {
  const { t } = useTranslation()
  return (
    <main className="flex flex-col gap-2">
      <h1 className="text-2xl font-bold tracking-tight">{t(`nav.${id}`)}</h1>
      <p className="text-muted-foreground text-sm">{t('pages.empty')}</p>
    </main>
  )
}
