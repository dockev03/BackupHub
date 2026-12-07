import { existsSync, readFileSync, statSync } from 'node:fs'
import { extname, join, normalize, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import react from '@vitejs/plugin-react'
import { defineConfig, type Plugin } from 'vite'
import { configDefaults } from 'vitest/config'

const root = fileURLToPath(new URL('.', import.meta.url))

// Without a server (plain `npm run dev`), this folder stands in for the API's brand: /api/v1/branding answers with its
// brand.json and /branding/* with its images. Override with BRAND_DIR to preview another brand.
// With DEV_API_URL (for example https://localhost:8443), /api and /branding go to the real server instead.
const brandDir = resolve(process.env.BRAND_DIR ?? resolve(root, '../../branding/default'))

const devApiUrl = process.env.DEV_API_URL

const brandMimeTypes: Partial<Record<string, string>> = {
  '.json': 'application/json',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.webp': 'image/webp',
  '.ico': 'image/x-icon',
}

/** Dev only: serves the brand folder as /api/v1/branding and /branding/*. The built front carries no brand files: the server embeds the default brand. */
function brandAssets(): Plugin {
  return {
    name: 'backuphub-brand-assets',
    apply: 'serve',
    configureServer(server) {
      server.middlewares.use('/api/v1/branding', (req, res, next) => {
        if (req.method !== 'GET' || (req.url ?? '/') !== '/') {
          next()
          return
        }
        res.setHeader('Content-Type', 'application/json')
        res.setHeader('Cache-Control', 'no-cache')
        res.end(readFileSync(join(brandDir, 'brand.json')))
      })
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
  }
}

export default defineConfig({
  plugins: [react(), tailwindcss(), ...(devApiUrl === undefined ? [brandAssets()] : [])],
  server: {
    // The default brand is also bundled as a fallback (src/brand/defaultBrand.ts).
    fs: { allow: [root, brandDir] },
    proxy:
      devApiUrl === undefined
        ? undefined
        : {
            '/api': { target: devApiUrl, secure: false },
            '/branding': { target: devApiUrl, secure: false },
          },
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
    // End-to-end specs belong to Playwright (npm run e2e).
    exclude: [...configDefaults.exclude, 'e2e/**'],
    restoreMocks: true,
  },
})
