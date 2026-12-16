import { Copy, Link2, ShieldOff, UserPlus, Users } from 'lucide-react'
import { useId, useState, type SyntheticEvent } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { controlClass, dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { ReauthCodeField } from '@/components/ReauthCodeField'
import { Dialog } from '@/components/ui/dialog'
import { codeOf, isCodeComplete, reauthFailureOf } from '@/lib/totpCode'
import { useDateTime } from '@/maintenance/useDateTime'
import { Field, FormMessage } from '@/pages/auth/fields'
import {
  activationUrl,
  isActivationLink,
  userRoles,
  useInviteUser,
  useUserAction,
  useUsers,
  type ActivationLink,
  type User,
  type UserAction,
  type UserRole,
} from './usersApi'

const userNameMaxLength = 256
const displayNameMaxLength = 128

const statusClass: Record<User['status'], string> = {
  active: 'bg-success-soft text-success',
  pending: 'bg-accent-soft text-accent',
  disabled: 'bg-surface-2 text-muted-foreground',
}

/** The message of a refused change: the code first, then the stable codes of the API, then a generic one. */
function ErrorMessage({ error }: { error: unknown }) {
  const { t } = useTranslation()
  if (error === null || error === undefined) return null
  const reauth = reauthFailureOf(error)
  let message: string
  if (reauth !== null) {
    message = t(`reauth.errors.${reauth}`)
  } else if (error instanceof ApiError && error.code === 'self') {
    message = t('users.errors.self')
  } else if (error instanceof ApiError && Object.keys(error.errors).length > 0) {
    // Identity error codes (DuplicateUserName, InvalidUserName...), translated with the setup wording.
    message = Object.entries(error.errors)
      .map(([code, details]) => t(`setup.admin.errors.codes.${code}`, { defaultValue: details[0] ?? code }))
      .join(' ')
  } else {
    message = t('users.errors.generic')
  }

  return <FormMessage tone="error">{message}</FormMessage>
}

/**
 * Administration > Users (10c-2): the accounts of the instance, their role and state. An administrator invites an
 * account by an activation link (the person chooses the password, then enrols a second factor), changes a role,
 * disables an account or resets its second factor, never on their own account. Every change asks the current TOTP
 * code again; the server decides who may.
 */
export function UsersPage() {
  const { t } = useTranslation()
  const users = useUsers()
  const [inviting, setInviting] = useState(false)
  const [acting, setActing] = useState<{ user: User; action: UserAction } | null>(null)
  const [link, setLink] = useState<ActivationLink | null>(null)

  let body
  if (users.isPending) {
    body = <p role="status">{t('users.loading')}</p>
  } else if (users.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('users.loadError')}
      </p>
    )
  } else {
    body = (
      <ul className="flex flex-col gap-2" aria-label={t('users.list')}>
        {users.data.map((user) => (
          <UserRow
            key={user.id}
            user={user}
            onAction={(action) => {
              setActing({ user, action })
            }}
          />
        ))}
      </ul>
    )
  }

  return (
    <main className="flex flex-col gap-4">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h1 className="flex items-center gap-2 text-2xl font-bold tracking-tight">
            <Users aria-hidden className="size-6" />
            {t('users.title')}
          </h1>
          <p className="text-muted-foreground mt-1 max-w-2xl text-sm">{t('users.intro')}</p>
        </div>
        <button
          type="button"
          className={primaryButtonClass}
          onClick={() => {
            setInviting(true)
          }}
        >
          <UserPlus aria-hidden className="mr-1 inline size-4 align-text-bottom" />
          {t('users.invite.open')}
        </button>
      </div>
      <section className="bg-card rounded-card shadow-card px-[22px] py-5">{body}</section>
      {inviting && (
        <InviteDialog
          onClose={() => {
            setInviting(false)
          }}
          onInvited={(created) => {
            setInviting(false)
            setLink(created)
          }}
        />
      )}
      {acting !== null && (
        <ActionDialog
          user={acting.user}
          action={acting.action}
          onClose={() => {
            setActing(null)
          }}
          onLink={(created) => {
            setActing(null)
            setLink(created)
          }}
        />
      )}
      {link !== null && (
        <ActivationLinkDialog
          link={link}
          onClose={() => {
            setLink(null)
          }}
        />
      )}
    </main>
  )
}

function UserRow({ user, onAction }: { user: User; onAction: (action: UserAction) => void }) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  return (
    <li className="bg-surface flex flex-col gap-3 rounded-xl border px-4 py-3 sm:flex-row sm:items-center sm:justify-between">
      <div className="flex min-w-0 flex-col gap-1">
        <div className="flex flex-wrap items-center gap-2">
          <span className="truncate font-semibold">{user.displayName ?? user.userName}</span>
          {user.isSelf && <span className="text-muted-foreground text-xs">{t('users.self')}</span>}
          <span className="bg-surface-2 rounded-pill px-2.5 py-0.5 text-xs font-semibold">
            {t(`users.roles.${user.role}`)}
          </span>
          <span className={`rounded-pill px-2.5 py-0.5 text-xs font-semibold ${statusClass[user.status]}`}>
            {t(`users.status.${user.status}`)}
          </span>
        </div>
        <p className="text-muted-foreground truncate font-mono text-xs">{user.userName}</p>
        <p className="text-muted-foreground text-xs">
          {user.status === 'pending' && user.activationExpiresAt !== null
            ? t('users.linkExpires', { date: dateTime(user.activationExpiresAt) })
            : user.lastLoginAt !== null
              ? t('users.lastLogin', { date: dateTime(user.lastLoginAt) })
              : t('users.neverSignedIn')}
          {user.status === 'active' && !user.twoFactorEnabled && ` · ${t('users.noSecondFactor')}`}
        </p>
      </div>
      {!user.isSelf && (
        <div
          className="flex flex-wrap gap-2"
          aria-label={t('users.actionsOf', { name: user.userName })}
          role="group"
        >
          <button
            type="button"
            className={secondaryButtonClass}
            onClick={() => {
              onAction('role')
            }}
          >
            {t('users.actions.role')}
          </button>
          {user.status === 'pending' && (
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                onAction('activation')
              }}
            >
              <Link2 aria-hidden className="mr-1 inline size-4 align-text-bottom" />
              {t('users.actions.activation')}
            </button>
          )}
          {user.status !== 'pending' && (
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                onAction('reset-2fa')
              }}
            >
              <ShieldOff aria-hidden className="mr-1 inline size-4 align-text-bottom" />
              {t('users.actions.reset-2fa')}
            </button>
          )}
          <button
            type="button"
            className={user.status === 'disabled' ? secondaryButtonClass : dangerButtonClass}
            onClick={() => {
              onAction(user.status === 'disabled' ? 'enable' : 'disable')
            }}
          >
            {t(user.status === 'disabled' ? 'users.actions.enable' : 'users.actions.disable')}
          </button>
        </div>
      )}
    </li>
  )
}

function InviteDialog({
  onClose,
  onInvited,
}: {
  onClose: () => void
  onInvited: (link: ActivationLink) => void
}) {
  const { t } = useTranslation()
  const invite = useInviteUser()
  const ids = { userName: useId(), displayName: useId(), role: useId() }
  const [userName, setUserName] = useState('')
  const [displayName, setDisplayName] = useState('')
  const [role, setRole] = useState<UserRole>('Viewer')
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const issues = { userName: userName.trim() === '', code: !isCodeComplete(code) }

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (issues.userName || issues.code) return
    invite.mutate(
      { userName: userName.trim(), displayName: displayName.trim(), role, code: codeOf(code) },
      {
        onSuccess: onInvited,
        // A code is never kept for another try.
        onSettled: () => {
          setCode('')
        },
      },
    )
  }

  return (
    <Dialog title={t('users.invite.title')} onClose={onClose} busy={invite.isPending}>
      <form noValidate onSubmit={onSubmit} className="flex flex-col gap-4">
        <p className="text-muted-foreground text-sm">{t('users.invite.help')}</p>
        <div>
          <Field
            id={ids.userName}
            label={t('users.fields.userName')}
            value={userName}
            maxLength={userNameMaxLength}
            autoComplete="off"
            autoCapitalize="none"
            spellCheck={false}
            aria-invalid={submitted && issues.userName}
            onChange={(event) => {
              setUserName(event.target.value)
            }}
          />
          {submitted && issues.userName && (
            <p role="alert" className="text-danger mt-1 text-xs">
              {t('users.errors.userName')}
            </p>
          )}
        </div>
        <Field
          id={ids.displayName}
          label={t('users.fields.displayName')}
          value={displayName}
          maxLength={displayNameMaxLength}
          autoComplete="off"
          onChange={(event) => {
            setDisplayName(event.target.value)
          }}
        />
        <RoleSelect id={ids.role} value={role} onChange={setRole} />
        <ReauthCodeField value={code} onChange={setCode} invalid={submitted && issues.code} />
        <ErrorMessage error={invite.error} />
        <div className="flex flex-wrap gap-2">
          <button type="submit" className={primaryButtonClass} disabled={invite.isPending}>
            {t('users.invite.submit')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={invite.isPending}
            onClick={onClose}
          >
            {t('users.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

function RoleSelect({
  id,
  value,
  onChange,
}: {
  id: string
  value: UserRole
  onChange: (role: UserRole) => void
}) {
  const { t } = useTranslation()
  return (
    <div className="flex flex-col gap-1.5">
      <label htmlFor={id} className="text-sm font-medium">
        {t('users.fields.role')}
      </label>
      <select
        id={id}
        className={controlClass}
        value={value}
        onChange={(event) => {
          onChange(event.target.value === 'Admin' ? 'Admin' : 'Viewer')
        }}
      >
        {userRoles.map((role) => (
          <option key={role} value={role}>
            {t(`users.roles.${role}`)}
          </option>
        ))}
      </select>
      <p className="text-muted-foreground text-xs">{t(`users.roleHelp.${value}`)}</p>
    </div>
  )
}

/** One change on another account: what it does, the new role if any, the TOTP code. */
function ActionDialog({
  user,
  action,
  onClose,
  onLink,
}: {
  user: User
  action: UserAction
  onClose: () => void
  onLink: (link: ActivationLink) => void
}) {
  const { t } = useTranslation()
  const run = useUserAction()
  const roleId = useId()
  const [role, setRole] = useState<UserRole>(user.role)
  const [code, setCode] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const name = user.displayName ?? user.userName
  const destructive = action === 'disable' || action === 'reset-2fa'

  function onSubmit(event: SyntheticEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (!isCodeComplete(code)) return
    run.mutate(
      { id: user.id, action, code: codeOf(code), role },
      {
        onSuccess: (result) => {
          if (isActivationLink(result)) onLink(result)
          else onClose()
        },
        onSettled: () => {
          setCode('')
        },
      },
    )
  }

  return (
    <Dialog title={t(`users.dialogs.${action}.title`, { name })} onClose={onClose} busy={run.isPending}>
      <form noValidate onSubmit={onSubmit} className="flex flex-col gap-4">
        <p className="text-sm">{t(`users.dialogs.${action}.body`, { name })}</p>
        {action === 'role' && <RoleSelect id={roleId} value={role} onChange={setRole} />}
        <ReauthCodeField value={code} onChange={setCode} invalid={submitted && !isCodeComplete(code)} />
        <ErrorMessage error={run.error} />
        <div className="flex flex-wrap gap-2">
          <button
            type="submit"
            className={destructive ? dangerButtonClass : primaryButtonClass}
            disabled={run.isPending || (action === 'role' && role === user.role)}
          >
            {t(`users.dialogs.${action}.confirm`)}
          </button>
          <button type="button" className={secondaryButtonClass} disabled={run.isPending} onClick={onClose}>
            {t('users.cancel')}
          </button>
        </div>
      </form>
    </Dialog>
  )
}

/** The activation link, shown once: the administrator passes it on by a channel of their choice. */
function ActivationLinkDialog({ link, onClose }: { link: ActivationLink; onClose: () => void }) {
  const { t } = useTranslation()
  const dateTime = useDateTime()
  const [copied, setCopied] = useState(false)
  const [copyFailed, setCopyFailed] = useState(false)
  const url = activationUrl(link.token)

  return (
    <Dialog
      title={t('users.link.title', { name: link.user.displayName ?? link.user.userName })}
      onClose={onClose}
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('users.link.help')}</p>
        <code
          data-testid="activation-link"
          className="bg-surface-2 rounded-xl px-3 py-2 font-mono text-xs break-all select-all"
        >
          {url}
        </code>
        <p className="text-muted-foreground text-xs">
          {t('users.link.expires', { date: dateTime(link.expiresAt) })}
        </p>
        {copyFailed && (
          <p role="alert" className="text-danger text-xs">
            {t('users.link.copyFailed')}
          </p>
        )}
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              navigator.clipboard.writeText(url).then(
                () => {
                  setCopied(true)
                  setCopyFailed(false)
                },
                () => {
                  setCopyFailed(true)
                },
              )
            }}
          >
            <Copy aria-hidden className="mr-1 inline size-4 align-text-bottom" />
            {t(copied ? 'users.link.copied' : 'users.link.copy')}
          </button>
          <button type="button" className={secondaryButtonClass} onClick={onClose}>
            {t('users.link.done')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
