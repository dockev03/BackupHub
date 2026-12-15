import { PackageOpen, Trash2, Upload } from 'lucide-react'
import { useId, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { dangerButtonClass, primaryButtonClass, secondaryButtonClass } from '@/agents/controls'
import { Card, CardHeader } from '@/components/ui/card'
import { Dialog } from '@/components/ui/dialog'
import { useFormatBytes } from '@/lib/format'
import { formatRelative } from '@/lib/relativeTime'
import { FormMessage } from '@/pages/auth/fields'
import {
  updateErrorKey,
  useDeletePackage,
  useUpdatePackages,
  useUploadPackage,
  type UpdatePackage,
} from './updatesApi'

/** The signature is a small text file: anything larger is not one. */
const maxSignatureBytes = 4096

/** Packages signed by the owner (never by the server): upload with the `.minisig`, list, delete. */
export function PackagesTab({ canEdit }: { canEdit: boolean }) {
  const { t, i18n } = useTranslation()
  const bytes = useFormatBytes()
  const packages = useUpdatePackages()
  const [deleting, setDeleting] = useState<UpdatePackage | null>(null)

  let body
  if (packages.isPending) {
    body = <p role="status">{t('updates.loading')}</p>
  } else if (packages.isError) {
    body = (
      <p role="alert" className="text-danger text-sm">
        {t('updates.loadError')}
      </p>
    )
  } else if (packages.data.length === 0) {
    body = (
      <div className="flex flex-col items-start gap-3">
        <PackageOpen aria-hidden className="text-muted-foreground size-6" />
        <p className="text-muted-foreground text-sm">{t('updates.packages.empty')}</p>
      </div>
    )
  } else {
    body = (
      <div className="overflow-x-auto">
        <table className="w-full text-left text-sm">
          <thead className="text-muted-foreground text-xs">
            <tr>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.packages.version')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.packages.platform')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.packages.size')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.packages.sha256')}
              </th>
              <th scope="col" className="py-2 pr-4 font-semibold">
                {t('updates.packages.uploadedAt')}
              </th>
              {canEdit && (
                <th scope="col" className="py-2">
                  <span className="sr-only">{t('updates.packages.actions')}</span>
                </th>
              )}
            </tr>
          </thead>
          <tbody>
            {packages.data.map((item) => (
              <tr key={item.id} className="border-t">
                <td className="py-2.5 pr-4 font-mono">{item.version}</td>
                <td className="py-2.5 pr-4 font-mono">{item.rid}</td>
                <td className="py-2.5 pr-4 font-mono">{bytes(item.sizeBytes)}</td>
                <td className="py-2.5 pr-4 font-mono text-xs" title={item.sha256}>
                  {item.sha256.slice(0, 12)}…
                </td>
                <td className="text-muted-foreground py-2.5 pr-4">
                  {formatRelative(new Date(item.uploadedAt), new Date(), i18n.language)}
                </td>
                {canEdit && (
                  <td className="py-2.5 text-right">
                    <button
                      type="button"
                      className="rounded-pill hover:bg-surface-2 text-danger inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold"
                      onClick={() => {
                        setDeleting(item)
                      }}
                    >
                      <Trash2 aria-hidden className="size-3.5" />
                      {t('updates.packages.delete')}
                    </button>
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    )
  }

  return (
    <div className="flex flex-col gap-4">
      {canEdit && <UploadCard />}
      <Card>
        <CardHeader title={t('updates.packages.title')} />
        {body}
      </Card>
      {deleting !== null && (
        <DeletePackageDialog
          item={deleting}
          onClose={() => {
            setDeleting(null)
          }}
        />
      )}
    </div>
  )
}

function UploadCard() {
  const { t } = useTranslation()
  const ids = { file: useId(), signature: useId() }
  const upload = useUploadPackage()
  const fileInput = useRef<HTMLInputElement>(null)
  const signatureInput = useRef<HTMLInputElement>(null)
  const [file, setFile] = useState<File | null>(null)
  const [signatureFile, setSignatureFile] = useState<File | null>(null)
  const [submitted, setSubmitted] = useState(false)
  const [done, setDone] = useState<string | null>(null)
  const [readError, setReadError] = useState(false)

  async function submit() {
    setSubmitted(true)
    setDone(null)
    setReadError(false)
    if (file === null || signatureFile === null) return
    if (signatureFile.size > maxSignatureBytes) {
      setReadError(true)
      return
    }
    const signature = await signatureFile.text()
    upload.mutate(
      { file, signature },
      {
        onSuccess: (item) => {
          setDone(`${item.version} (${item.rid})`)
          setFile(null)
          setSignatureFile(null)
          setSubmitted(false)
          if (fileInput.current !== null) fileInput.current.value = ''
          if (signatureInput.current !== null) signatureInput.current.value = ''
        },
      },
    )
  }

  return (
    <Card>
      <CardHeader title={t('updates.upload.title')} />
      <p className="text-muted-foreground mb-4 text-sm">{t('updates.upload.intro')}</p>
      <form
        noValidate
        className="flex flex-col gap-4"
        onSubmit={(event) => {
          event.preventDefault()
          void submit()
        }}
      >
        <div className="grid gap-4 sm:grid-cols-2">
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.file} className="text-sm font-medium">
              {t('updates.upload.file')}
            </label>
            <input
              ref={fileInput}
              id={ids.file}
              type="file"
              aria-invalid={submitted && file === null}
              className="text-sm"
              onChange={(event) => {
                setFile(event.target.files?.[0] ?? null)
              }}
            />
          </div>
          <div className="flex flex-col gap-1.5">
            <label htmlFor={ids.signature} className="text-sm font-medium">
              {t('updates.upload.signature')}
            </label>
            <input
              ref={signatureInput}
              id={ids.signature}
              type="file"
              accept=".minisig"
              aria-invalid={submitted && signatureFile === null}
              className="text-sm"
              onChange={(event) => {
                setSignatureFile(event.target.files?.[0] ?? null)
              }}
            />
          </div>
        </div>
        {submitted && (file === null || signatureFile === null) && (
          <p role="alert" className="text-danger text-xs">
            {t('updates.upload.required')}
          </p>
        )}
        {readError && <FormMessage tone="error">{t('updates.errors.invalid_signature')}</FormMessage>}
        {upload.isError && <FormMessage tone="error">{t(updateErrorKey(upload.error))}</FormMessage>}
        {done !== null && (
          <FormMessage tone="info">{t('updates.upload.done', { package: done })}</FormMessage>
        )}
        <div>
          <button
            type="submit"
            className={`${primaryButtonClass} inline-flex items-center gap-2`}
            disabled={upload.isPending}
          >
            <Upload aria-hidden className="size-4" />
            {upload.isPending ? t('updates.upload.sending') : t('updates.upload.submit')}
          </button>
        </div>
      </form>
    </Card>
  )
}

function DeletePackageDialog({ item, onClose }: { item: UpdatePackage; onClose: () => void }) {
  const { t } = useTranslation()
  const remove = useDeletePackage()
  return (
    <Dialog
      title={t('updates.packages.deleteTitle', { version: item.version, rid: item.rid })}
      onClose={onClose}
      busy={remove.isPending}
    >
      <div className="flex flex-col gap-4">
        <p className="text-sm">{t('updates.packages.deleteText')}</p>
        {remove.isError && <FormMessage tone="error">{t(updateErrorKey(remove.error))}</FormMessage>}
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={dangerButtonClass}
            disabled={remove.isPending}
            onClick={() => {
              remove.mutate(item.id, { onSuccess: onClose })
            }}
          >
            {t('updates.packages.delete')}
          </button>
          <button
            type="button"
            className={secondaryButtonClass}
            disabled={remove.isPending}
            onClick={onClose}
          >
            {t('updates.cancel')}
          </button>
        </div>
      </div>
    </Dialog>
  )
}
