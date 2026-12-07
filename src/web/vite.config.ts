/// <reference types="vitest/config" />
import { cpSync, existsSync, readFileSync, statSync } from 'node:fs'
import { extname, join, normalize, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig, type Plugin } from 'vite'

const root = fileURLToPath(new URL('.', import.meta.url))

// Brand folder used until the server serves /api/v1/branding (phase 01).
// Override with BRAND_DIR to preview another brand without touching the code.
const brandDir = resolve(process.env.BRAND_DIR ?? resolve(root, '../../branding/default'))

const brandMimeTypes: Partial<Record<string, string>> = {
  '.json': 'application/json',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.webp': 'image/webp',
  '.ico': 'image/x-icon',
}

/** Serves the brand folder under /branding/* in dev and copies it to dist/branding on build. */
function brandAssets(): Plugin {
  return {
    name: 'backuphub-brand-assets',
    configureServer(server) {
      server.middlewares.use('/branding', (req, res, next) => {
        const relative = normalize(decodeURIComponent((req.url ?? '/').split('?')[0] ?? '/'))
        const file = join(brandDir, relative)
        const mime = brandMimeTypes[extname(file).toLowerCase()]
        if (
          !file.startsWith(brandDir + sep) ||
          mime === undefined ||
          !existsSync(file) ||
          !statSync(file).isFile()
        ) {
          next()
          return
        }
        res.setHeader('Content-Type', mime)
        res.setHeader('Cache-Control', 'no-cache')
        if (mime === 'image/svg+xml') {
          // Same rule as the server: SVG logos can never run scripts.
          res.setHeader('Content-Security-Policy', 'sandbox')
        }
        res.end(readFileSync(file))
      })
    },
    closeBundle() {
      cpSync(brandDir, resolve(root, 'dist/branding'), { recursive: true })
    },
  }
}

export default defineConfig({
  plugins: [react(), tailwindcss(), brandAssets()],
  server: {
    // The default brand is also bundled as a fallback (src/brand/defaultBrand.ts).
    fs: { allow: [root, brandDir] },
  },
  resolve: {
    alias: { '@': resolve(root, 'src') },
  },
  build: {
    // The server's CSP only allows fonts from the origin (font-src 'self'): never inline them as data: URIs.
    assetsInlineLimit: (file) => (/\.(woff2?|ttf|otf)$/i.test(file) ? false : undefined),
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    css: false,
    restoreMocks: true,
  },
})
