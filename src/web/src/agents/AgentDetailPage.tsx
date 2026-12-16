import { ArrowLeft, Pencil } from 'lucide-react'
import { useId, useState, type ReactNode, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { Link, useParams, useSearchParams } from 'react-router'
import { ApiError } from '@/api/client'
import { useMe } from '@/auth/session'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Dialog } from '@/components/ui/dialog'
import { Tabs } from '@/components/ui/tabs'
import { DockerTab } from '@/docker/DockerTab'
import { FilesTab, pathParam } from '@/files/FilesTab'
import { pathStyle } from '@/files/paths'
import { useSelection } from '@/files/selection/useSelection'
import { formatRelative } from '@/lib/relativeTime'
import { codeOf, isCodeComplete, reauthFailureOf } from '@/lib/totpCode'
import {
  useAgent,
  useAgentLabels,
  useAssignLabels,
  useRenameAgent,
  useRevokeAgent,
  type AgentDetail,
  type LabelKind,
  type LabelRef,
} from './agentsApi'
import { controlClass, dangerButtonClass, primaryButtonClass, secondaryButtonClass } from './controls'
import { LabelChip } from './LabelChip'
import { osName } from './osName'
import { PresenceBadge } from './PresenceBadge'

const tabParam = 'tab'
const overviewTab = 'overview'
const filesTab = 'files'
const dockerTab = 'docker'

/** Product names, the same in every language. */
const toolNames = { restic: 'restic', rclone: 'rclone' } as const

/** An agent: what it reports, its certificate, its labels; rename and revoke for administrators. */
export function AgentDetailPage() {
  const { t } = useTranslation()
  const { id } = useParams()
  const agent = useAgent(id)

  let body: ReactNode
  if (agent.isPending) {
    body = <p role="status">{t('agents.loading')}</p>
  } else if (agent.isError) {
    const notFound = agent.error instanceof ApiError && agent.error.status === 404
    body = (
      <p role="alert" className="text-danger text-sm">
        {t(notFound ? 'agents.detail.notFound' : 'agents.failed')}
      </p>
    )
  } else {
    body = <Detail detail={agent.data} />
  }

  return (
    <main className="flex flex-col gap-4">
      <Link
        to="/agents"
        className="text-muted-foreground hover:text-foreground inline-flex items-center gap-1.5 text-sm"
      >
        <ArrowLeft aria-hidden className="size-4" />
        {t('agents.detail.back')}
      </Link>
      {body}
    </main>
  )
}

function Detail({ detail }: { detail: AgentDetail }) {
  const { t, i18n } = useTranslation()
  const isAdmin = useMe().data?.roles.includes('Admin') ?? false
  const { summary } = detail
  const [renaming, setRenaming] = useState(false)
  const [revoking, setRevoking] = useState(false)
  const [params, setParams] = useSearchParams()
  // Kept here, not in the Files tab: the selection survives a trip to the other tab.
  const selection = useSelection(pathStyle(summary.os))
  // Phones and tablets have no file tree to browse (UI.md): they sync on their own schedule.
  const canBrowse = summary.os !== 'android' && summary.os !== 'ios'
  const requested = params.get(tabParam)
  const tab = canBrowse && (requested === filesTab || requested === dockerTab) ? requested : overviewTab
  const dateTime = new Intl.DateTimeFormat(i18n.language, { dateStyle: 'medium', timeStyle: 'short' })
  const revoked = summary.presence === 'Revoked'
  const os = [osName(summary.os, t), detail.osVersion].filter((part) => part !== '').join(' ')
  const none = t('agents.detail.notReported')

  return (
    <>
      <header className="flex flex-wrap items-center gap-3">
        {renaming ? (
          <RenameForm
            agentId={summary.id}
            current={summary.name}
            onDone={() => {
              setRenaming(false)
            }}
          />
        ) : (
          <>
            <h1 className="text-2xl font-bold tracking-tight">{summary.name}</h1>
            <PresenceBadge presence={summary.presence} />
            {isAdmin && (
              <button
                type="button"
                aria-label={t('agents.detail.rename')}
                title={t('agents.detail.rename')}
                className="hover:text-accent rounded p-1"
                onClick={() => {
                  setRenaming(true)
                }}
              >
                <Pencil aria-hidden className="size-4" />
              </button>
            )}
            {isAdmin && !revoked && (
              <button
                type="button"
                className={`${dangerButtonClass} ml-auto`}
                onClick={() => {
                  setRevoking(true)
                }}
              >
                {t('agents.detail.revoke')}
              </button>
            )}
          </>
        )}
      </header>
      <Tabs
        label={t('agents.detail.tabsLabel')}
        tabs={
          canBrowse
            ? [
                { id: overviewTab, label: t('agents.detail.tabs.overview') },
                { id: filesTab, label: t('agents.detail.tabs.files') },
                { id: dockerTab, label: t('agents.detail.tabs.docker') },
              ]
            : [{ id: overviewTab, label: t('agents.detail.tabs.overview') }]
        }
        value={tab}
        onChange={(next) => {
          setParams(
            (current) => {
              const updated = new URLSearchParams(current)
              updated.delete(pathParam)
              if (next === overviewTab) updated.delete(tabParam)
              else updated.set(tabParam, next)
              return updated
            },
            { replace: true },
          )
        }}
      >
        {tab === filesTab ? (
          <FilesTab agent={detail} selection={selection} />
        ) : tab === dockerTab ? (
          <DockerTab agentId={summary.id} isAdmin={isAdmin} />
        ) : (
          <div className="grid gap-4 min-[900px]:grid-cols-2">
            <Section title={t('agents.detail.info')}>
              <dl className="grid grid-cols-[max-content_1fr] gap-x-6 gap-y-2 text-sm">
                <Field label={t('agents.detail.hostname')}>{summary.hostname}</Field>
                <Field label={t('agents.detail.os')}>{os === '' ? none : os}</Field>
                <Field label={t('agents.detail.arch')}>{summary.arch}</Field>
                <Field label={t('agents.detail.agentVersion')}>{summary.agentVersion}</Field>
                <Field label={toolNames.restic}>
                  {detail.resticVersion === '' ? none : detail.resticVersion}
                </Field>
                <Field label={toolNames.rclone}>
                  {detail.rcloneVersion === '' ? none : detail.rcloneVersion}
                </Field>
                <Field label={t('agents.detail.enrolledAt')}>
                  {dateTime.format(new Date(summary.enrolledAt))}
                </Field>
                <Field label={t('agents.detail.lastSeen')}>
                  {summary.lastSeenAt === null
                    ? t('agents.never')
                    : formatRelative(new Date(summary.lastSeenAt), new Date(), i18n.language)}
                </Field>
              </dl>
            </Section>
            <Section title={t('agents.detail.certificate')}>
              {detail.certificate === null ? (
                <p className="text-muted-foreground text-sm">{t('agents.detail.noCertificate')}</p>
              ) : (
                <dl className="grid grid-cols-[max-content_1fr] gap-x-6 gap-y-2 text-sm">
                  <Field label={t('agents.detail.expires')}>
                    {dateTime.format(new Date(detail.certificate.notAfter))}
                  </Field>
                  <Field label={t('agents.detail.serial')}>
                    <code className="font-mono text-xs break-all">{detail.certificate.serialNumber}</code>
                  </Field>
                  <Field label={t('agents.detail.thumbprint')}>
                    <code className="font-mono text-xs break-all">{detail.certificate.thumbprint}</code>
                  </Field>
                </dl>
              )}
            </Section>
            <Section title={t('agents.detail.roots')} hint={t('agents.detail.localHint')}>
              <StringList items={detail.allowedRoots} empty={t('agents.detail.rootsEmpty')} />
            </Section>
            <Section title={t('agents.detail.hooks')} hint={t('agents.detail.localHint')}>
              <StringList items={detail.availableHooks} empty={t('agents.detail.hooksEmpty')} />
            </Section>
            <Section title={t('agents.detail.labels')} className="min-[900px]:col-span-2">
              <div className="grid gap-5 min-[700px]:grid-cols-2">
                <LabelAssigner
                  kind="group"
                  agentId={summary.id}
                  current={summary.groups}
                  editable={isAdmin}
                />
                <LabelAssigner kind="tag" agentId={summary.id} current={summary.tags} editable={isAdmin} />
              </div>
            </Section>
          </div>
        )}
      </Tabs>
      {revoking && (
        <RevokeDialog
          agentId={summary.id}
          name={summary.name}
          onClose={() => {
            setRevoking(false)
          }}
        />
      )}
    </>
  )
}

function Section({
  title,
  hint,
  className,
  children,
}: {
  title: string
  hint?: string
  className?: string
  children: ReactNode
}) {
  return (
    <section className={`bg-card rounded-card shadow-card p-[22px] ${className ?? ''}`}>
      <h2 className="mb-3 text-sm font-bold">{title}</h2>
      {hint !== undefined && <p className="text-muted-foreground -mt-2 mb-3 text-xs">{hint}</p>}
      {children}
    </section>
  )
}

function Field({ label, children }: { label: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="min-w-0">{children}</dd>
    </>
  )
}

function StringList({ items, empty }: { items: readonly string[]; empty: string }) {
  if (items.length === 0) return <p className="text-muted-foreground text-sm">{empty}</p>
  return (
    <ul className="flex flex-col gap-1">
      {items.map((item) => (
        <li key={item} className="bg-surface-2 rounded-xl px-3 py-1.5 font-mono text-xs break-all">
          {item}
        </li>
      ))}
    </ul>
  )
}

function RenameForm({ agentId, current, onDone }: { agentId: string; current: string; onDone: () => void }) {
  const { t } = useTranslation()
  const rename = useRenameAgent(agentId)
  const [name, setName] = useState(current)
  const inputId = useId()
  return (
    <form
      className="flex flex-wrap items-center gap-2"
      onSubmit={(event) => {
        event.preventDefault()
        const trimmed = name.trim()
        if (trimmed === '') return
        rename.mutate(trimmed, { onSuccess: onDone })
      }}
    >
      <label htmlFor={inputId} className="sr-only">
        {t('agents.detail.nameLabel')}
      </label>
      <input
        id={inputId}
        className={controlClass}
        value={name}
        maxLength={128}
        autoFocus
        onChange={(event) => {
          setName(event.target.value)
        }}
      />
      <button type="submit" className={primaryButtonClass} disabled={rename.isPending || name.trim() === ''}>
        {t('agents.detail.save')}
      </button>
      <button type="button" className={secondaryButtonClass} onClick={onDone}>
        {t('agents.detail.cancel')}
      </button>
      {rename.isError && (
        <p role="alert" className="text-danger w-full text-sm">
          {t('agents.detail.renameFailed')}
        </p>
      )}
    </form>
  )
}

/** Revocation is final for the machine: the administrator gives their current TOTP code again (10c-2). */
function RevokeDialog({ agentId, name, onClose }: { agentId: string; name: string; onClose: () => void }) {
  const { t } = useTranslation()
  const revoke = useRevokeAgent(agentId)
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const failure = reauthFailureOf(revoke.error)

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (!isCodeComplete(code)) return
    revoke.mutate(codeOf(code), {
      onSuccess: onClose,
      // A code is never kept for another try.
      onSettled: () => {
        setCode('')
        setSubmitted(false)
      },
    })
  }

  return (
    <Dialog title={t('agents.detail.revokeTitle')} onClose={onClose} busy={revoke.isPending}>
      <form noValidate onSubmit={onSubmit} className="flex flex-col gap-4">
        <p className="text-sm">{t('agents.detail.revokeWarning', { name })}</p>
        <ReauthCodeField value={code} onChange={setCode} invalid={submitted && !isCodeComplete(code)} />
        {revoke.isError && (
          <p role="alert" className="text-danger text-sm">
            {failure === null ? t('agents.detail.revokeFailed') : t(`reauth.errors.${failure}`)}
          </p>
        )}
        <div className="flex justify-end gap-2">
          <button
            type="button"
            className={secondaryButtonClass}
            onClick={onClose}
            disabled={revoke.isPending}
          >
            {t('agents.detail.cancel')}
          </button>
          <button type="submit" className={dangerButtonClass} disabled={revoke.isPending}>
            {t('agents.detail.revokeConfirm')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

/** The groups (or tags) of one agent: the chips for everyone, checkboxes to change them for administrators. */
function LabelAssigner({
  kind,
  agentId,
  current,
  editable,
}: {
  kind: LabelKind
  agentId: string
  current: readonly LabelRef[]
  editable: boolean
}) {
  const { t } = useTranslation()
  const all = useAgentLabels(kind)
  const assign = useAssignLabels(kind, agentId)
  const headingId = useId()
  const currentIds = current.map((label) => label.id)

  function toggle(id: string, checked: boolean) {
    assign.mutate(checked ? [...currentIds, id] : currentIds.filter((existing) => existing !== id))
  }

  return (
    <div aria-labelledby={headingId} role="group" className="flex flex-col gap-2">
      <h3 id={headingId} className="text-xs font-semibold">
        {t(`agents.labels.${kind}s`)}
      </h3>
      {!editable ? (
        current.length === 0 ? (
          <p className="text-muted-foreground text-sm">{t('agents.detail.noLabels')}</p>
        ) : (
          <div className="flex flex-wrap gap-1">
            {current.map((label) => (
              <LabelChip key={label.id} label={label} />
            ))}
          </div>
        )
      ) : all.data === undefined ? (
        <p role="status" className="text-sm">
          {t('agents.loading')}
        </p>
      ) : all.data.length === 0 ? (
        <p className="text-muted-foreground text-sm">
          {t(`agents.labels.no${kind === 'group' ? 'Groups' : 'Tags'}`)}
        </p>
      ) : (
        <ul className="flex flex-col gap-1">
          {all.data.map((label) => (
            <li key={label.id}>
              <label className="flex cursor-pointer items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={currentIds.includes(label.id)}
                  disabled={assign.isPending}
                  onChange={(event) => {
                    toggle(label.id, event.target.checked)
                  }}
                />
                <LabelChip label={label} />
              </label>
            </li>
          ))}
        </ul>
      )}
      {assign.isError && (
        <p role="alert" className="text-danger text-xs">
          {t('agents.detail.assignFailed')}
        </p>
      )}
    </div>
  )
}
