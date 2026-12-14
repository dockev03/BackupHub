import { Check, Copy, Loader2 } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Link } from 'react-router'
import { ApiError } from '@/api/client'
import { Dialog } from '@/components/ui/dialog'
import { cn } from '@/lib/utils'
import {
  useAgent,
  useCreateEnrollmentToken,
  useEnrollmentTokens,
  useServerInfo,
  type CreatedEnrollmentToken,
} from './agentsApi'
import { controlClass, primaryButtonClass, secondaryButtonClass } from './controls'
import {
  buildInstallCommand,
  isValidHost,
  isValidRoot,
  parseRoots,
  type InstallPlatform,
} from './installCommands'
import { PresenceBadge } from './PresenceBadge'

/** Example paths, the same in every language. */
const rootsPlaceholder = '/srv\n/home'

const platforms: readonly InstallPlatform[] = ['linux', 'windows']

/** Host of the public URL when the server has one, else the host the page was opened on. */
function defaultHost(publicUrl: string | null | undefined): string {
  if (publicUrl !== null && publicUrl !== undefined) {
    try {
      return new URL(publicUrl).hostname
    } catch {
      // Not a URL: fall through to the page's own host.
    }
  }
  return window.location.hostname
}

interface WizardValues {
  label: string
  /** `undefined` until typed: the default host may still be loading. */
  host: string | undefined
  rootsText: string
}

/**
 * "Add an agent" wizard: creates an enrollment token and shows the installation command once. The clear token lives
 * in this component only (the mutation is not cached, nothing is stored) and goes with it when the dialog closes.
 */
export function AddAgentDialog({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation()
  const create = useCreateEnrollmentToken()
  const server = useServerInfo()
  const [values, setValues] = useState<WizardValues>({ label: '', host: undefined, rootsText: '' })
  const host = (values.host ?? defaultHost(server.data?.publicUrl)).trim()
  const issued = create.data
  return (
    <Dialog title={t('agents.add')} onClose={onClose} busy={create.isPending}>
      {issued === undefined ? (
        <IssueForm values={values} host={host} onChange={setValues} create={create} onClose={onClose} />
      ) : (
        <Issued issued={issued} host={host} roots={parseRoots(values.rootsText)} onClose={onClose} />
      )}
    </Dialog>
  )
}

function IssueForm({
  values,
  host,
  onChange,
  create,
  onClose,
}: {
  values: WizardValues
  host: string
  onChange: (values: WizardValues) => void
  create: ReturnType<typeof useCreateEnrollmentToken>
  onClose: () => void
}) {
  const { t } = useTranslation()
  const [submitted, setSubmitted] = useState(false)
  const ids = { label: useId(), host: useId(), roots: useId() }
  const roots = parseRoots(values.rootsText)
  const hostError = !isValidHost(host)
  const rootsError = roots.length > 64 || !roots.every(isValidRoot)

  return (
    <form
      className="flex flex-col gap-4"
      onSubmit={(event) => {
        event.preventDefault()
        setSubmitted(true)
        if (hostError || rootsError) return
        create.mutate(values.label.trim())
      }}
    >
      <p className="text-muted-foreground text-sm">{t('agents.wizard.intro')}</p>
      <label htmlFor={ids.label} className="flex flex-col gap-1 text-xs">
        {t('agents.wizard.label')}
        <input
          id={ids.label}
          className={controlClass}
          maxLength={128}
          value={values.label}
          onChange={(event) => {
            onChange({ ...values, label: event.target.value })
          }}
        />
        <span className="text-muted-foreground">{t('agents.wizard.labelHelp')}</span>
      </label>
      <label htmlFor={ids.host} className="flex flex-col gap-1 text-xs">
        {t('agents.wizard.host')}
        <input
          id={ids.host}
          className={controlClass}
          autoComplete="off"
          spellCheck={false}
          value={values.host ?? host}
          aria-invalid={submitted && hostError}
          onChange={(event) => {
            onChange({ ...values, host: event.target.value })
          }}
        />
        <span className="text-muted-foreground">{t('agents.wizard.hostHelp')}</span>
        {submitted && hostError && (
          <span role="alert" className="text-danger">
            {t('agents.wizard.hostInvalid')}
          </span>
        )}
      </label>
      <label htmlFor={ids.roots} className="flex flex-col gap-1 text-xs">
        {t('agents.wizard.roots')}
        <textarea
          id={ids.roots}
          className={cn(controlClass, 'min-h-[72px] font-mono')}
          spellCheck={false}
          placeholder={rootsPlaceholder}
          value={values.rootsText}
          aria-invalid={submitted && rootsError}
          onChange={(event) => {
            onChange({ ...values, rootsText: event.target.value })
          }}
        />
        <span className="text-muted-foreground">{t('agents.wizard.rootsHelp')}</span>
        {submitted && rootsError && (
          <span role="alert" className="text-danger">
            {t('agents.wizard.rootsInvalid')}
          </span>
        )}
      </label>
      {create.isError && (
        <p role="alert" className="text-danger text-sm">
          {create.error instanceof ApiError && create.error.status === 403
            ? t('agents.wizard.denied')
            : t('agents.wizard.failed')}
        </p>
      )}
      <div className="flex justify-end gap-2">
        <button type="button" className={secondaryButtonClass} onClick={onClose} disabled={create.isPending}>
          {t('agents.wizard.cancel')}
        </button>
        <button type="submit" className={primaryButtonClass} disabled={create.isPending}>
          {create.isPending ? t('agents.wizard.generating') : t('agents.wizard.generate')}
        </button>
      </div>
    </form>
  )
}

function Issued({
  issued,
  host,
  roots,
  onClose,
}: {
  issued: CreatedEnrollmentToken
  host: string
  roots: string[]
  onClose: () => void
}) {
  const { t, i18n } = useTranslation()
  const [platform, setPlatform] = useState<InstallPlatform>('linux')
  const [copy, setCopy] = useState<'idle' | 'done' | 'failed'>('idle')
  const tokens = useEnrollmentTokens(true)
  const state = tokens.data?.find((token) => token.id === issued.id)
  const agentId = state?.consumedByAgentId ?? undefined

  const command = buildInstallCommand({
    platform,
    token: issued.token,
    host,
    port: issued.agentsPort,
    caFingerprint: issued.caFingerprint,
    allowedRoots: roots,
  })
  const expires = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'short' }).format(
    new Date(issued.expiresAt),
  )

  async function copyCommand() {
    if (command === undefined) return
    try {
      await navigator.clipboard.writeText(command)
      setCopy('done')
    } catch {
      setCopy('failed')
    }
  }

  return (
    <div className="flex flex-col gap-4">
      <p role="alert" className="bg-accent-soft rounded-2xl px-4 py-3 text-sm">
        {t('agents.wizard.onceWarning', { date: expires })}
      </p>
      <div role="tablist" aria-label={t('agents.wizard.platform')} className="flex gap-2">
        {platforms.map((candidate) => (
          <button
            key={candidate}
            type="button"
            role="tab"
            aria-selected={platform === candidate}
            className={cn(
              'rounded-pill px-4 py-1.5 text-sm font-semibold',
              platform === candidate ? 'bg-ink text-ink-foreground' : 'bg-surface-2',
            )}
            onClick={() => {
              setPlatform(candidate)
              setCopy('idle')
            }}
          >
            {t(`agents.os.${candidate}`)}
          </button>
        ))}
      </div>
      <ol className="text-muted-foreground list-decimal space-y-1 pl-5 text-sm">
        <li>{t(platform === 'linux' ? 'agents.wizard.stepArchive' : 'agents.wizard.stepArchiveWindows')}</li>
        <li>{t(platform === 'linux' ? 'agents.wizard.stepRunLinux' : 'agents.wizard.stepRunWindows')}</li>
      </ol>
      {command === undefined ? (
        <p role="alert" className="text-danger text-sm">
          {t('agents.wizard.commandUnavailable')}
        </p>
      ) : (
        <div className="relative">
          <pre
            data-testid="install-command"
            tabIndex={0}
            className="bg-surface-fixed-dark text-ink-foreground overflow-x-auto rounded-2xl p-4 pr-12 font-mono text-xs leading-relaxed break-all whitespace-pre-wrap"
          >
            {command}
          </pre>
          <button
            type="button"
            aria-label={t('agents.wizard.copy')}
            title={t('agents.wizard.copy')}
            className="bg-ink text-ink-foreground absolute top-2 right-2 grid size-8 place-items-center rounded-full"
            onClick={() => {
              void copyCommand()
            }}
          >
            {copy === 'done' ? (
              <Check aria-hidden className="size-4" />
            ) : (
              <Copy aria-hidden className="size-4" />
            )}
          </button>
        </div>
      )}
      <p role="status" className="text-xs">
        {copy === 'done' && t('agents.wizard.copied')}
        {copy === 'failed' && <span className="text-danger">{t('agents.wizard.copyFailed')}</span>}
      </p>
      <p className="text-muted-foreground text-xs">
        {t(platform === 'linux' ? 'agents.wizard.archiveHint' : 'agents.wizard.packageHint')}
      </p>
      <p className="text-muted-foreground text-xs">
        {t(platform === 'linux' ? 'agents.wizard.stdinNote' : 'agents.wizard.msiNote')}{' '}
        {t('agents.wizard.historyNote')}
      </p>
      <Progress agentId={agentId} expired={state?.state === 'Expired'} />
      <div className="flex justify-end">
        <button type="button" className={primaryButtonClass} onClick={onClose}>
          {t(agentId === undefined ? 'agents.wizard.close' : 'agents.wizard.done')}
        </button>
      </div>
    </div>
  )
}

/** Waits for the agent to enrol, then shows it online. */
function Progress({ agentId, expired }: { agentId: string | undefined; expired: boolean }) {
  const { t } = useTranslation()
  const agent = useAgent(agentId)
  if (agentId === undefined) {
    return expired ? (
      <p role="status" className="text-danger text-sm">
        {t('agents.wizard.expired')}
      </p>
    ) : (
      <p role="status" className="text-muted-foreground flex items-center gap-2 text-sm">
        <Loader2 aria-hidden className="size-4 animate-spin" />
        {t('agents.wizard.waiting')}
      </p>
    )
  }
  return (
    <div
      role="status"
      className="bg-success-soft flex flex-wrap items-center gap-3 rounded-2xl px-4 py-3 text-sm"
    >
      <Check aria-hidden className="text-success size-4" />
      <span className="font-semibold">
        {agent.data === undefined
          ? t('agents.wizard.enrolledUnnamed')
          : t('agents.wizard.enrolled', { name: agent.data.summary.name })}
      </span>
      {agent.data !== undefined && <PresenceBadge presence={agent.data.summary.presence} />}
      <Link to={`/agents/${agentId}`} className="text-accent ml-auto font-semibold underline">
        {t('agents.wizard.viewAgent')}
      </Link>
    </div>
  )
}
