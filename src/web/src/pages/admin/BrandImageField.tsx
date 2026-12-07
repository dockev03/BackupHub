import { ImageUp, Trash2 } from 'lucide-react'
import { useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { ApiError } from '@/api/client'
import {
  useRemoveBrandAsset,
  useUploadBrandAsset,
  type BrandAdminState,
  type BrandSlot,
} from '@/brand/brandAdmin'
import { brandAssetUrl } from '@/brand/theme'
import { cn } from '@/lib/utils'

const accepted =
  'image/png,image/webp,image/x-icon,image/vnd.microsoft.icon,image/svg+xml,.png,.webp,.ico,.svg'

/** One brand image: current picture (through <img> only), its origin, upload and removal. Uploads apply at once. */
export function BrandImageField({ slot, state }: { slot: BrandSlot; state: BrandAdminState }) {
  const { t } = useTranslation()
  const inputId = useId()
  const upload = useUploadBrandAsset()
  const remove = useRemoveBrandAsset()
  const [error, setError] = useState<string | null>(null)
  const maxKib = Math.floor(state.maxAssetBytes / 1024)
  const source = state.sources[`logo.${slot}`] ?? 'default'
  const busy = upload.isPending || remove.isPending

  function fail(cause: unknown) {
    if (cause instanceof ApiError && cause.status === 413) {
      setError(t('brandAdmin.errors.tooLarge', { max: maxKib }))
    } else if (cause instanceof ApiError && cause.status === 415) {
      setError(t('brandAdmin.errors.unsupported'))
    } else {
      setError(t('brandAdmin.errors.generic'))
    }
  }

  function onFile(file: File | undefined) {
    if (file === undefined) {
      return
    }
    setError(null)
    if (file.size > state.maxAssetBytes) {
      // Checked here for a quick answer; the server checks again.
      setError(t('brandAdmin.errors.tooLarge', { max: maxKib }))
      return
    }
    upload.mutate({ slot, file }, { onError: fail })
  }

  return (
    <div className="flex items-center gap-4 rounded-card border p-3" data-testid={`image-${slot}`}>
      <div
        className={cn(
          'grid h-16 w-24 flex-none place-items-center rounded-xl border p-2',
          slot === 'dark' ? 'bg-surface-fixed-dark' : 'bg-surface',
        )}
      >
        <img
          src={brandAssetUrl(state.brand, state.brand.logos[slot])}
          alt={t(`brandAdmin.images.${slot}`)}
          className="max-h-full max-w-full object-contain"
        />
      </div>
      <div className="min-w-0 flex-1">
        <label htmlFor={inputId} className="text-sm font-semibold">
          {t(`brandAdmin.images.${slot}`)}
        </label>
        <p className="text-muted-foreground text-xs">
          {t(`brandAdmin.source.${source}`)} · {t('brandAdmin.images.hint', { max: maxKib })}
        </p>
        {error !== null && (
          <p role="alert" className="text-danger mt-1 text-xs">
            {error}
          </p>
        )}
      </div>
      <div className="flex flex-none items-center gap-2">
        <input
          id={inputId}
          type="file"
          accept={accepted}
          className="sr-only"
          disabled={busy}
          onChange={(event) => {
            onFile(event.target.files?.[0])
            // The same file can be picked again after an error.
            event.target.value = ''
          }}
        />
        <label
          htmlFor={inputId}
          className={cn(
            'text-muted-foreground hover:text-foreground focus-within:ring-ring inline-flex cursor-pointer items-center gap-1.5 rounded-pill border px-3 py-[7px] text-xs',
            busy && 'pointer-events-none opacity-50',
          )}
        >
          <ImageUp aria-hidden className="size-3.5" />
          {t('brandAdmin.images.replace')}
        </label>
        {source === 'database' && (
          <button
            type="button"
            disabled={busy}
            onClick={() => {
              setError(null)
              remove.mutate(slot, { onError: fail })
            }}
            className="text-muted-foreground hover:text-foreground inline-flex items-center gap-1.5 rounded-pill border px-3 py-[7px] text-xs disabled:opacity-50"
          >
            <Trash2 aria-hidden className="size-3.5" />
            {t('brandAdmin.images.remove')}
          </button>
        )}
      </div>
    </div>
  )
}
