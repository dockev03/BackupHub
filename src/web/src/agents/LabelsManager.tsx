import { Pencil, Trash2 } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import { Dialog } from '@/components/ui/dialog'
import { cn } from '@/lib/utils'
import {
  useAgentLabels,
  useCreateLabel,
  useDeleteLabel,
  useUpdateLabel,
  type AgentLabel,
  type LabelKind,
} from './agentsApi'
import { controlClass, dangerButtonClass, primaryButtonClass, secondaryButtonClass } from './controls'
import { labelColors, labelColorVar } from './labelColors'

/** Create, rename, recolour and delete the groups and the tags (administrators, F44). */
export function LabelsManager({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation()
  return (
    <Dialog title={t('agents.labels.title')} onClose={onClose}>
      <div className="flex flex-col gap-6">
        <KindSection kind="group" />
        <KindSection kind="tag" />
      </div>
      <div className="mt-5 flex justify-end">
        <button type="button" className={secondaryButtonClass} onClick={onClose}>
          {t('agents.labels.close')}
        </button>
      </div>
    </Dialog>
  )
}

/** The first field error of a refused request (name or colour), if the server gave one. */
function validationMessage(error: unknown): string | undefined {
  return error instanceof ApiError && error.status === 400 ? Object.values(error.errors).flat()[0] : undefined
}

function KindSection({ kind }: { kind: LabelKind }) {
  const { t } = useTranslation()
  const labels = useAgentLabels(kind)
  const [editing, setEditing] = useState<string | undefined>()
  const [deleting, setDeleting] = useState<string | undefined>()
  const headingId = useId()

  return (
    <section aria-labelledby={headingId} className="flex flex-col gap-3">
      <h3 id={headingId} className="text-sm font-bold">
        {t(`agents.labels.${kind}s`)}
      </h3>
      {labels.isPending && <p role="status">{t('agents.loading')}</p>}
      {labels.isError && (
        <p role="alert" className="text-danger text-sm">
          {t('agents.labels.failed')}
        </p>
      )}
      {labels.data?.length === 0 && (
        <p className="text-muted-foreground text-sm">
          {t(`agents.labels.no${kind === 'group' ? 'Groups' : 'Tags'}`)}
        </p>
      )}
      <ul className="flex flex-col gap-2">
        {labels.data?.map((label) => (
          <li key={label.id} className="bg-surface-2 rounded-2xl px-3 py-2">
            {editing === label.id ? (
              <LabelForm
                kind={kind}
                label={label}
                onDone={() => {
                  setEditing(undefined)
                }}
              />
            ) : deleting === label.id ? (
              <DeleteConfirm
                kind={kind}
                label={label}
                onDone={() => {
                  setDeleting(undefined)
                }}
              />
            ) : (
              <div className="flex items-center gap-3">
                <span
                  aria-hidden
                  className="size-3 shrink-0 rounded-full"
                  style={{ backgroundColor: labelColorVar(label.color) }}
                />
                <span className="min-w-0 flex-1 truncate text-sm font-semibold">{label.name}</span>
                <span className="text-muted-foreground text-xs whitespace-nowrap">
                  {t('agents.labels.agentCount', { count: label.agentCount })}
                </span>
                <button
                  type="button"
                  aria-label={t('agents.labels.edit', { name: label.name })}
                  className="hover:text-accent rounded p-1"
                  onClick={() => {
                    setEditing(label.id)
                  }}
                >
                  <Pencil aria-hidden className="size-4" />
                </button>
                <button
                  type="button"
                  aria-label={t('agents.labels.delete', { name: label.name })}
                  className="hover:text-danger rounded p-1"
                  onClick={() => {
                    setDeleting(label.id)
                  }}
                >
                  <Trash2 aria-hidden className="size-4" />
                </button>
              </div>
            )}
          </li>
        ))}
      </ul>
      <LabelForm kind={kind} onDone={() => undefined} creating />
    </section>
  )
}

/** Name and colour, to create (`label` absent) or to edit. */
function LabelForm({
  kind,
  label,
  onDone,
  creating = false,
}: {
  kind: LabelKind
  label?: AgentLabel
  onDone: () => void
  creating?: boolean
}) {
  const { t } = useTranslation()
  const create = useCreateLabel(kind)
  const update = useUpdateLabel(kind)
  const mutation = creating ? create : update
  const [name, setName] = useState(label?.name ?? '')
  const [color, setColor] = useState(label?.color ?? 'gray')
  const nameId = useId()

  function submit() {
    const trimmed = name.trim()
    if (trimmed === '') return
    if (label === undefined) {
      create.mutate(
        { name: trimmed, color },
        {
          onSuccess: () => {
            setName('')
            setColor('gray')
          },
        },
      )
    } else {
      update.mutate({ id: label.id, name: trimmed, color }, { onSuccess: onDone })
    }
  }

  return (
    <form
      className="flex flex-col gap-2"
      onSubmit={(event) => {
        event.preventDefault()
        submit()
      }}
    >
      <div className="flex flex-wrap items-end gap-2">
        <label htmlFor={nameId} className="flex min-w-[160px] flex-1 flex-col gap-1 text-xs">
          {t(
            label === undefined
              ? `agents.labels.new${kind === 'group' ? 'Group' : 'Tag'}`
              : 'agents.labels.name',
          )}
          <input
            id={nameId}
            className={controlClass}
            value={name}
            maxLength={64}
            onChange={(event) => {
              setName(event.target.value)
            }}
          />
        </label>
        <fieldset className="flex flex-col gap-1 text-xs">
          <legend className="mb-1">{t('agents.labels.color')}</legend>
          <div className="flex flex-wrap gap-1.5">
            {labelColors.map((key) => (
              <label
                key={key}
                title={t(`agents.colors.${key}`)}
                className={cn(
                  'grid size-6 cursor-pointer place-items-center rounded-full border-2 transition-colors',
                  color === key ? 'border-foreground' : 'border-transparent',
                )}
              >
                <input
                  type="radio"
                  name={`${nameId}-color`}
                  value={key}
                  checked={color === key}
                  onChange={() => {
                    setColor(key)
                  }}
                  aria-label={t(`agents.colors.${key}`)}
                  className="sr-only"
                />
                <span
                  aria-hidden
                  className="size-4 rounded-full"
                  style={{ backgroundColor: labelColorVar(key) }}
                />
              </label>
            ))}
          </div>
        </fieldset>
        <button
          type="submit"
          className={primaryButtonClass}
          disabled={mutation.isPending || name.trim() === ''}
        >
          {t(label === undefined ? 'agents.labels.create' : 'agents.labels.save')}
        </button>
        {label !== undefined && (
          <button type="button" className={secondaryButtonClass} onClick={onDone}>
            {t('agents.labels.cancel')}
          </button>
        )}
      </div>
      {mutation.isError && (
        <p role="alert" className="text-danger text-xs">
          {mutation.error instanceof ApiError && mutation.error.status === 409
            ? t('agents.labels.conflict')
            : (validationMessage(mutation.error) ?? t('agents.labels.failed'))}
        </p>
      )}
    </form>
  )
}

function DeleteConfirm({ kind, label, onDone }: { kind: LabelKind; label: AgentLabel; onDone: () => void }) {
  const { t } = useTranslation()
  const remove = useDeleteLabel(kind)
  return (
    <div className="flex flex-col gap-2">
      <p className="text-sm">
        {t('agents.labels.deleteConfirm', { name: label.name, count: label.agentCount })}
      </p>
      <div className="flex gap-2">
        <button
          type="button"
          className={dangerButtonClass}
          disabled={remove.isPending}
          onClick={() => {
            remove.mutate(label.id, { onSuccess: onDone })
          }}
        >
          {t('agents.labels.confirmDelete')}
        </button>
        <button type="button" className={secondaryButtonClass} onClick={onDone}>
          {t('agents.labels.cancel')}
        </button>
      </div>
      {remove.isError && (
        <p role="alert" className="text-danger text-xs">
          {t('agents.labels.failed')}
        </p>
      )}
    </div>
  )
}
