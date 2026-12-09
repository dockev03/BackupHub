import { ChevronRight, HardDrive } from 'lucide-react'
import { Fragment } from 'react'
import { useTranslation } from 'react-i18next'
import { breadcrumb, pathStyle } from './paths'

/** The trail from the list of roots down to the current folder; every part but the last is a link back up. */
export function Breadcrumb({
  path,
  roots,
  os,
  onNavigate,
}: {
  path: string
  roots: readonly string[]
  os: string
  onNavigate: (path: string) => void
}) {
  const { t } = useTranslation()
  const crumbs = breadcrumb(path, roots, pathStyle(os))
  const link = 'hover:text-accent rounded px-1 py-0.5 font-medium'
  return (
    <nav aria-label={t('agents.files.breadcrumbLabel')}>
      <ol className="text-muted-foreground flex flex-wrap items-center gap-1 text-sm">
        <li className="flex items-center gap-1">
          {path === '' ? (
            <span
              aria-current="page"
              className="text-foreground flex items-center gap-1.5 px-1 font-semibold"
            >
              <HardDrive aria-hidden className="size-4" />
              {t('agents.files.rootsHome')}
            </span>
          ) : (
            <button
              type="button"
              className={`${link} flex items-center gap-1.5`}
              onClick={() => {
                onNavigate('')
              }}
            >
              <HardDrive aria-hidden className="size-4" />
              {t('agents.files.rootsHome')}
            </button>
          )}
        </li>
        {crumbs.map((crumb, index) => {
          const last = index === crumbs.length - 1
          return (
            <Fragment key={crumb.path}>
              <li aria-hidden>
                <ChevronRight className="size-4" />
              </li>
              <li className="min-w-0">
                {last ? (
                  <span aria-current="page" className="text-foreground px-1 font-semibold break-all">
                    {crumb.label}
                  </span>
                ) : (
                  <button
                    type="button"
                    className={`${link} break-all`}
                    onClick={() => {
                      onNavigate(crumb.path)
                    }}
                  >
                    {crumb.label}
                  </button>
                )}
              </li>
            </Fragment>
          )
        })}
      </ol>
    </nav>
  )
}
