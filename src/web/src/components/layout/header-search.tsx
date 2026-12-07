import { Search } from 'lucide-react'
import { useTranslation } from 'react-i18next'

/** Large underlined search field with a round magnifier button. Command palette comes later. */
export function HeaderSearch() {
  const { t } = useTranslation()
  return (
    <label className="flex max-w-[440px] items-center justify-between border-b pb-2.5">
      <input
        type="search"
        placeholder={t('search.placeholder')}
        aria-label={t('search.label')}
        className="placeholder:text-foreground w-full border-0 bg-transparent text-[32px] leading-[1.1] font-medium tracking-[-0.02em] outline-none max-[720px]:text-[26px]"
      />
      <span className="bg-surface grid size-[38px] flex-none place-items-center rounded-full">
        <Search aria-hidden className="size-4" />
      </span>
    </label>
  )
}
