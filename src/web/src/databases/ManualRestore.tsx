import { useTranslation } from 'react-i18next'
import { Card } from '@/components/ui/card'

interface Step {
  text: string
  /** The command to run, shown as code; absent for a step that is only an action. */
  command?: string
}

/**
 * The by-hand restore of Redis and SQLite (docs/DATABASES.md): the API answers 409 `restore_not_supported`, because
 * Redis does not reload an RDB while it runs and a SQLite restore would write a file on the host (phase 07). The
 * commands are shown with the instance's name and are never run from here.
 */
export function ManualRestore({ engine, instance }: { engine: 'redis' | 'sqlite'; instance: string }) {
  const { t } = useTranslation()
  const steps: Step[] =
    engine === 'redis'
      ? [
          {
            text: t('databases.manual.redis.dump.text'),
            command: t('databases.manual.redis.dump.command', { instance }),
          },
          { text: t('databases.manual.redis.stop.text') },
          { text: t('databases.manual.redis.replace.text') },
          { text: t('databases.manual.redis.aof.text'), command: t('databases.manual.redis.aof.command') },
        ]
      : [
          {
            text: t('databases.manual.sqlite.dump.text'),
            command: t('databases.manual.sqlite.dump.command', { instance }),
          },
          {
            text: t('databases.manual.sqlite.check.text'),
            command: t('databases.manual.sqlite.check.command'),
          },
          { text: t('databases.manual.sqlite.replace.text') },
        ]
  return (
    <div className="flex flex-col gap-3" data-testid="manual-restore">
      <p className="text-sm">
        {t(engine === 'redis' ? 'databases.manual.redis.intro' : 'databases.manual.sqlite.intro')}
      </p>
      <ol className="flex flex-col gap-3 text-sm">
        {steps.map((step, index) => (
          <li key={step.text} className="flex gap-3">
            <span
              aria-hidden
              className="bg-surface-2 text-muted-foreground grid size-6 shrink-0 place-items-center rounded-full text-xs font-semibold"
            >
              {index + 1}
            </span>
            <div className="flex min-w-0 flex-1 flex-col gap-1.5">
              <span>{step.text}</span>
              {step.command !== undefined && (
                <Card className="bg-surface-2 overflow-x-auto rounded-xl p-3 shadow-none">
                  <code className="font-mono text-xs whitespace-pre">{step.command}</code>
                </Card>
              )}
            </div>
          </li>
        ))}
      </ol>
      <p className="text-muted-foreground text-xs">{t('databases.manual.footer')}</p>
    </div>
  )
}
