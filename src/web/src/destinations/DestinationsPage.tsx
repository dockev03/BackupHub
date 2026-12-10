import { FlaskConical, HardDrive, KeyRound, Pencil, Plus, Trash2 } from 'lucide-react'
import { useEffect, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { useSearchParams } from 'react-router'
import { useAgents } from '@/agents/agentsApi'
import { primaryButtonClass } from '@/agents/controls'
import { useMe } from '@/auth/session'
import { Card } from '@/components/ui/card'
import { Dialog } from '@/components/ui/dialog'
import { StatusBadge } from '@/components/ui/status-badge'
import { formatRelative } from '@/lib/relativeTime'
import { cn } from '@/lib/utils'
import { CreateDestinationFlow } from './CreateDestinationFlow'
import { useDestinations, useStorage, type Destination, type DestinationStorage } from './destinationsApi'
import { DeleteDialog, ReauthorizeDialog, RenameDialog } from './ManageDialogs'
import { StoragePanel } from './StoragePanel'
import { TestDestinationDialog } from './TestDestinationDialog'

interface Action {
  kind: 'test' | 'reauthorize' | 'rename' | 'delete'
  destination: Destination
}

/** Codes the OAuth callback can put in `?oauth=` (docs/phases/PHASE-04, notes 4a-1). */
const oauthCodes = ['ok', 'state_invalid', 'denied', 'exchange_failed', 'no_refresh_token'] as const

const iconButtonClass =
  'rounded-pill hover:bg-surface-2 text-foreground inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold transition-colors'

/** Pages > Destinations (docs/UI.md): where backups go, with creation, authorization, test, rename and deletion. */
export function DestinationsPage() {
  const { t, i18n } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const destinations = useDestinations()
  const storage = useStorage()
  const agents = useAgents({})
  const agentNames = new Map((agents.data ?? []).map((agent) => [agent.id, agent.name]))
  const [params, setParams] = useSearchParams()
  const [creating, setCreating] = useState(false)
  const [action, setAction] = useState<Action | null>(null)
  // Google sends the browser back with `?oauth=<code>&id=<destination>`: read once when the page opens, then the
  // address is cleaned so a reload does not show the result again.
  const [returned, setReturned] = useState<{ code: string; id: string | null } | null>(() => {
    const code = params.get('oauth')
    return code === null ? null : { code, id: params.get('id') }
  })
  const hasOAuthParams = params.has('oauth')
  useEffect(() => {
    if (!hasOAuthParams) return
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('oauth')
        next.delete('id')
        return next
      },
      { replace: true },
    )
  }, [hasOAuthParams, setParams])

  let body
  if (destinations.isPending) {
    body = <p role="status">{t('destinations.loading')}</p>
  } else if (destinations.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('destinations.failed')}
      </p>
    )
  } else if (destinations.data.length === 0) {
    body = (
      <Card className="flex flex-col items-start gap-3">
        <HardDrive aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">{t('destinations.empty')}</p>
        {isAdmin && (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              setCreating(true)
            }}
          >
            {t('destinations.add')}
          </button>
        )}
      </Card>
    )
  } else {
    const now = new Date()
    body = (
      <ul className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
        {destinations.data.map((destination, index) => (
          <li key={destination.id}>
            <DestinationCard
              destination={destination}
              index={index}
              isAdmin={isAdmin}
              createdText={formatRelative(new Date(destination.createdAt), now, i18n.language)}
              storage={storage.data?.destinations.find((d) => d.destinationId === destination.id)}
              warningPercent={storage.data?.warningPercent ?? 0}
              agentNames={agentNames}
              onAction={(kind) => {
                setAction({ kind, destination })
              }}
            />
          </li>
        ))}
      </ul>
    )
  }

  const closeAction = () => {
    setAction(null)
  }
  // The destination a dialog works on is read from the live list, so a renamed or authorized one shows fresh data.
  const live =
    action === null
      ? undefined
      : (destinations.data?.find((d) => d.id === action.destination.id) ?? action.destination)

  return (
    <main className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-bold tracking-tight">{t('destinations.title')}</h1>
        {isAdmin && (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              setCreating(true)
            }}
          >
            <Plus aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t('destinations.add')}
          </button>
        )}
      </div>
      {returned !== null && (
        <OAuthBanner
          code={returned.code}
          name={destinations.data?.find((d) => d.id === returned.id)?.name ?? null}
          onClose={() => {
            setReturned(null)
          }}
        />
      )}
      {body}
      {creating && (
        <Dialog
          title={t('destinations.create.title')}
          onClose={() => {
            setCreating(false)
          }}
        >
          <CreateDestinationFlow
            cancelLabel={t('destinations.cancel')}
            onCancel={() => {
              setCreating(false)
            }}
            onFinish={() => {
              setCreating(false)
            }}
          />
        </Dialog>
      )}
      {action?.kind === 'test' && live !== undefined && (
        <TestDestinationDialog destination={live} onClose={closeAction} />
      )}
      {action?.kind === 'reauthorize' && live !== undefined && (
        <ReauthorizeDialog destination={live} onClose={closeAction} />
      )}
      {action?.kind === 'rename' && live !== undefined && (
        <RenameDialog destination={live} onClose={closeAction} />
      )}
      {action?.kind === 'delete' && live !== undefined && (
        <DeleteDialog destination={live} onClose={closeAction} />
      )}
    </main>
  )
}

function DestinationCard({
  destination,
  index,
  isAdmin,
  createdText,
  storage,
  warningPercent,
  agentNames,
  onAction,
}: {
  destination: Destination
  index: number
  isAdmin: boolean
  createdText: string
  storage: DestinationStorage | undefined
  warningPercent: number
  agentNames: ReadonlyMap<string, string>
  onAction: (kind: Action['kind']) => void
}) {
  const { t } = useTranslation()
  const connected = destination.status === 'Connected'
  return (
    <Card index={index} className="flex h-full flex-col gap-3" data-testid="destination-card">
      <div className="flex items-start justify-between gap-2">
        <div className="flex min-w-0 items-center gap-2.5">
          <span className="bg-accent-soft text-accent grid size-10 shrink-0 place-items-center rounded-full">
            <HardDrive aria-hidden className="size-5" />
          </span>
          <div className="min-w-0">
            <h2 className="truncate text-base font-semibold tracking-[-0.01em]">{destination.name}</h2>
            <p className="text-muted-foreground text-xs">{t('destinations.type.GoogleDrive')}</p>
          </div>
        </div>
        {connected ? (
          <StatusBadge status="success">{t('destinations.status.Connected')}</StatusBadge>
        ) : (
          <span
            data-status="pending"
            className="bg-surface-2 text-muted-foreground rounded-pill px-2.5 py-1 text-xs font-semibold whitespace-nowrap"
          >
            {t('destinations.status.Pending')}
          </span>
        )}
      </div>
      <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs">
        <dt className="text-muted-foreground">{t('destinations.fields.rootFolder')}</dt>
        <dd className="font-mono break-all">{destination.rootFolder}</dd>
        <dt className="text-muted-foreground">{t('destinations.fields.clientId')}</dt>
        <dd className="font-mono break-all">{destination.clientId}</dd>
        <dt className="text-muted-foreground">{t('destinations.fields.created')}</dt>
        <dd>{createdText}</dd>
      </dl>
      {!connected && <p className="text-muted-foreground text-xs">{t('destinations.pendingHint')}</p>}
      <StoragePanel
        storage={storage}
        warningPercent={warningPercent}
        agentNames={agentNames}
        isAdmin={isAdmin}
      />
      {isAdmin && (
        <div className={cn('mt-auto flex flex-wrap gap-1 border-t pt-3')}>
          {connected && (
            <button
              type="button"
              className={iconButtonClass}
              aria-label={t('destinations.actions.testFor', { name: destination.name })}
              onClick={() => {
                onAction('test')
              }}
            >
              <FlaskConical aria-hidden className="size-3.5" />
              {t('destinations.actions.test')}
            </button>
          )}
          <button
            type="button"
            className={iconButtonClass}
            aria-label={t('destinations.actions.reauthorizeFor', { name: destination.name })}
            onClick={() => {
              onAction('reauthorize')
            }}
          >
            <KeyRound aria-hidden className="size-3.5" />
            {t(connected ? 'destinations.actions.reauthorize' : 'destinations.actions.authorize')}
          </button>
          <button
            type="button"
            className={iconButtonClass}
            aria-label={t('destinations.actions.renameFor', { name: destination.name })}
            onClick={() => {
              onAction('rename')
            }}
          >
            <Pencil aria-hidden className="size-3.5" />
            {t('destinations.actions.rename')}
          </button>
          <button
            type="button"
            className={cn(iconButtonClass, 'text-danger')}
            aria-label={t('destinations.actions.deleteFor', { name: destination.name })}
            onClick={() => {
              onAction('delete')
            }}
          >
            <Trash2 aria-hidden className="size-3.5" />
            {t('destinations.actions.delete')}
          </button>
        </div>
      )}
    </Card>
  )
}

function OAuthBanner({ code, name, onClose }: { code: string; name: string | null; onClose: () => void }) {
  const { t } = useTranslation()
  const known = oauthCodes.find((candidate) => candidate === code)
  const ok = known === 'ok'
  return (
    <div
      role={ok ? 'status' : 'alert'}
      data-testid="oauth-banner"
      data-code={known ?? 'unknown'}
      className={cn(
        'flex items-start justify-between gap-3 rounded-xl px-4 py-3 text-sm',
        ok ? 'bg-success-soft text-success' : 'bg-danger-soft text-danger',
      )}
    >
      <span>
        {t(`destinations.oauth.${known ?? 'unknown'}`, {
          name: name ?? t('destinations.oauth.thisDestination'),
        })}
      </span>
      <button type="button" className="text-xs font-semibold underline" onClick={onClose}>
        {t('destinations.close')}
      </button>
    </div>
  )
}
