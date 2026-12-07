import qrcode from 'qrcode-generator'
import { useMemo } from 'react'

/**
 * A QR code drawn as inline SVG from `value` (the page's CSP forbids `data:` images). The code is generated in the
 * browser: the secret never goes to a third party. Always dark on light, in both themes, so scanners read it.
 */
export function QrCode({ value, label, className }: { value: string; label: string; className?: string }) {
  const { path, size } = useMemo(() => {
    const code = qrcode(0, 'M')
    code.addData(value)
    code.make()
    const count = code.getModuleCount()
    let d = ''
    for (let row = 0; row < count; row++) {
      for (let col = 0; col < count; col++) {
        if (code.isDark(row, col)) {
          d += `M${col} ${row}h1v1h-1z`
        }
      }
    }
    return { path: d, size: count }
  }, [value])

  // Four modules of quiet zone around the code, as the QR standard asks.
  const margin = 4
  return (
    <svg
      role="img"
      aria-label={label}
      viewBox={`${-margin} ${-margin} ${size + margin * 2} ${size + margin * 2}`}
      shapeRendering="crispEdges"
      className={className}
    >
      <rect
        x={-margin}
        y={-margin}
        width={size + margin * 2}
        height={size + margin * 2}
        className="fill-on-status"
      />
      <path d={path} className="fill-surface-fixed-dark" />
    </svg>
  )
}
