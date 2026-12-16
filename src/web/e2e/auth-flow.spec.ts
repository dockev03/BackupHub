import { expect, test, type BrowserContext, type Page, type Request } from '@playwright/test'
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { join } from 'node:path'
import {
  agentRunsAsRoot,
  createFakeDocker,
  createFakeTools,
  createFixtures,
  startAgent,
  type RunningAgent,
} from './agent-process.ts'
import { freshTotpCode } from './totp.ts'

// A real server, a real database, the built front. The scenarios build on each other (one account, created once by
// the first-run wizard) and run in order.
test.describe.configure({ mode: 'serial' })
// Sharp screenshots (E2E_SHOTS) and a width where the three columns of the file browser fit.
test.use({ deviceScaleFactor: 2, viewport: { width: 1440, height: 900 } })

const userName = 'e2e-admin'
const password = 'E2e-Passw0rd!long'
const productName = 'Acme Safe'

/** What the first scenario learns and the others reuse: the authenticator key and the recovery codes. */
const account = { sharedKey: '', recoveryCodes: [] as string[] }

async function signInWithPassword(page: Page) {
  await page.goto('/login')
  await page.getByLabel('Identifiant').fill(userName)
  await page.getByLabel('Mot de passe').fill(password)
  await page.getByRole('button', { name: 'Se connecter' }).click()
}

/**
 * Lists the API requests a page has in flight (method and URL), so a test can wait until none is left and, when one
 * never ends, the failure names it. The event stream
 * (/api/v1/events) is left out: it stays open for minutes, and its headers (a renewed cookie included) are sent when
 * it opens, never afterwards. A new document in the main frame (page.goto, a reload) drops the requests of the old
 * one, as well as those it starts until the new document commits: Chromium may abandon them without a
 * `requestfinished` or `requestfailed` event, which left them listed for good.
 */
function trackApiRequests(page: Page) {
  const pending = new Set<Request>()
  const isApi = (url: string) => {
    const { pathname } = new URL(url)
    return pathname.startsWith('/api/') && pathname !== '/api/v1/events'
  }
  // From the main frame's navigation request until the new document commits, a request still comes from the old
  // document (a refetch the event stream triggered, say): Chromium abandons it with the old document, so it is not
  // counted. History navigations of the app send no navigation request and change nothing here.
  let leavingDocument = false
  page.on('request', (request) => {
    if (request.isNavigationRequest() && request.frame() === page.mainFrame()) {
      pending.clear()
      leavingDocument = true
    } else if (!leavingDocument && isApi(request.url())) pending.add(request)
  })
  page.on('framenavigated', (frame) => {
    if (frame !== page.mainFrame() || !leavingDocument) return
    pending.clear()
    leavingDocument = false
  })
  const done = (request: Request) => {
    pending.delete(request)
  }
  page.on('requestfinished', done)
  page.on('requestfailed', done)
  return () => [...pending].map((request) => `${request.method()} ${request.url()}`)
}

/**
 * Ends the session by removing its cookie. Every authenticated response renews that cookie (the security stamp is
 * checked, and the cookie re-issued, on each request), so a response still in flight would put it back: the cookie
 * is removed once no API request is pending, then the removal is checked after the requests started meanwhile.
 */
async function expireSession(context: BrowserContext, apiInFlight: () => string[]) {
  await expect
    .poll(async () => {
      await expect.poll(apiInFlight).toEqual([])
      await context.clearCookies({ name: '__Host-session' })
      await expect.poll(apiInFlight).toEqual([])
      return (await context.cookies()).some((cookie) => cookie.name === '__Host-session')
    })
    .toBe(false)
}

async function signIn(page: Page) {
  await signInWithPassword(page)
  await page.getByLabel('Code à 6 chiffres').fill(await freshTotpCode(account.sharedKey))
  await page.getByRole('button', { name: 'Valider' }).click()
  await expect(page.getByRole('heading', { name: 'Tableau de bord' })).toBeVisible()
}

test('first start: wizard with the setup token, enrolment, recovery codes, public URL and brand', async ({
  page,
  request,
}) => {
  const token = process.env.E2E_SETUP_TOKEN
  expect(token, 'the server logged a setup token').toBeTruthy()

  // Nothing is reachable before sign-in: the application sends the visitor to the wizard, since no account exists.
  await page.goto('/agents')
  await expect(page).toHaveURL(/\/setup$/)

  await page.getByRole('button', { name: 'Suivant' }).click()
  await page.getByLabel('Jeton de démarrage').fill('not-the-token')
  await page.getByLabel('Identifiant').fill(userName)
  await page.getByLabel('Mot de passe', { exact: true }).fill(password)
  await page.getByLabel('Confirmer le mot de passe').fill(password)
  await page.getByRole('button', { name: 'Créer le compte' }).click()
  await expect(page.getByRole('alert')).toContainText('Jeton de démarrage invalide.')

  await page.getByLabel('Jeton de démarrage').fill(token ?? '')
  await page.getByRole('button', { name: 'Créer le compte' }).click()

  // Second factor: the QR code is drawn in the browser, the key is shown for manual entry.
  await expect(page.getByRole('img', { name: /QR code/ })).toBeVisible()
  account.sharedKey = (await page.getByTestId('shared-key').innerText()).replace(/\s+/g, '')
  expect(account.sharedKey).toMatch(/^[A-Z2-7]{16,}$/)

  await page.getByLabel('Code à 6 chiffres').fill('000000')
  await page.getByRole('button', { name: 'Activer' }).click()
  await expect(page.getByRole('alert')).toContainText('Code incorrect')

  await page.getByLabel('Code à 6 chiffres').fill(await freshTotpCode(account.sharedKey))
  await page.getByRole('button', { name: 'Activer' }).click()

  // Recovery codes: shown once.
  const list = page.getByRole('list', { name: 'Codes de récupération' })
  await expect(list.getByRole('listitem')).toHaveCount(10)
  account.recoveryCodes = (await list.getByRole('listitem').allInnerTexts()).map((code) => code.trim())
  await expect(page.getByRole('button', { name: 'Continuer' })).toBeDisabled()
  await page.getByRole('checkbox').check()
  await page.getByRole('button', { name: 'Continuer' }).click()

  // Public URL: read only (none configured here).
  await expect(page.getByTestId('configured-url')).toHaveText('Aucune')
  await page.getByRole('button', { name: 'Suivant' }).click()

  // Brand, through the authenticated administration API.
  await page.getByLabel('Nom du produit').fill(productName)
  await page.getByRole('button', { name: 'Enregistrer et continuer' }).click()

  // Optional first destination: skipped here (the Destinations scenario covers the flow).
  await expect(page.getByLabel('ID client OAuth')).toBeVisible()
  await page.getByRole('button', { name: 'Passer cette étape' }).click()
  await expect(page).toHaveURL(/\/$/)
  await expect(page.getByRole('heading', { name: 'Tableau de bord' })).toBeVisible()
  await expect(page.getByTestId('brand-name')).toHaveText(productName)

  // Setup is closed for good, and HTTPS means no plain HTTP banner.
  const status = await request.get('/api/v1/setup/status')
  expect(status.status()).toBe(404)
  await expect(page.getByText('Connexion non chiffrée')).toHaveCount(0)
})

test('audit page: sign-in, setup and brand events, filters and deep links', async ({ page }) => {
  await signIn(page)
  await page.getByRole('link', { name: 'Audit' }).click()
  await expect(page).toHaveURL(/\/audit$/)

  const table = page.getByRole('table')
  await expect(table.getByText('Premier démarrage terminé')).toBeVisible()
  await expect(table.getByText('Double authentification activée')).toBeVisible()
  await expect(table.getByText('Marque modifiée')).toBeVisible()
  await expect(table.getByText('Connexion réussie')).toBeVisible()
  // The wrong setup token and the wrong first code are audited too.
  await expect(table.getByText('Jeton de démarrage refusé')).toBeVisible()

  await page.getByLabel('Événement').selectOption('SetupTokenRejected')
  await expect(page).toHaveURL(/action=SetupTokenRejected/)
  const rows = table.getByRole('row')
  await expect(rows).toHaveCount(2)
  await expect(table.getByText('Échec', { exact: true })).toBeVisible()

  await page.getByLabel('Événement').selectOption('')
  await page.getByLabel('Résultat').selectOption('false')
  await expect(table.getByText('Connexion réussie')).toHaveCount(0)
  await expect(table.getByText('Jeton de démarrage refusé')).toBeVisible()

  // The filters live in the URL: a reload keeps them.
  await page.reload()
  await expect(page.getByLabel('Résultat')).toHaveValue('false')
  await expect(table.getByText('Jeton de démarrage refusé')).toBeVisible()
})

test('sign-in page shows the custom brand; wrong code refused; password + TOTP signs in', async ({
  page,
}) => {
  await page.goto('/login')

  // Custom brand applied to the sign-in page, the title and the favicon, without any rebuild.
  await expect(page.getByTestId('brand-logo')).toHaveAttribute('alt', productName)
  await expect(page).toHaveTitle(new RegExp(productName))
  await expect(page.getByText('BackupHub')).toHaveCount(0)

  await signInWithPassword(page)
  await page.getByLabel('Code à 6 chiffres').fill('000000')
  await page.getByRole('button', { name: 'Valider' }).click()
  await expect(page.getByRole('alert')).toContainText('Code incorrect')
  await expect(page).toHaveURL(/\/login\/2fa/)

  await page.getByLabel('Code à 6 chiffres').fill(await freshTotpCode(account.sharedKey))
  await page.getByRole('button', { name: 'Valider' }).click()
  await expect(page.getByRole('heading', { name: 'Tableau de bord' })).toBeVisible()
})

test('a recovery code signs in once, then is refused', async ({ page }) => {
  const code = account.recoveryCodes[0] ?? ''
  expect(code).not.toBe('')

  async function tryRecoveryCode() {
    await signInWithPassword(page)
    await page.getByRole('link', { name: 'Utiliser un code de récupération' }).click()
    await page.getByLabel('Code de récupération').fill(code)
    await page.getByRole('button', { name: 'Valider' }).click()
  }

  await tryRecoveryCode()
  await expect(page.getByRole('heading', { name: 'Tableau de bord' })).toBeVisible()
  await page.getByRole('button', { name: 'Se déconnecter' }).click()
  await expect(page).toHaveURL(/\/login/)

  await tryRecoveryCode()
  await expect(page.getByRole('alert')).toContainText('Code incorrect')
})

test('passkeys: unavailable on an IP address, added with the TOTP code on a host name, then used in place of the code, then removed', async ({
  page,
  browser,
}) => {
  // The usual address is an IP: browsers refuse passkeys there, and the card says so.
  await signIn(page)
  await page.goto('/settings')
  const ipCard = page.getByRole('region', { name: 'Passkeys' })
  await expect(ipCard.getByText(/nom de domaine \(pas une adresse IP\)/)).toBeVisible()
  await expect(ipCard.getByRole('button', { name: 'Ajouter une passkey' })).toHaveCount(0)

  // The same server through the name "localhost", with Chromium's virtual authenticator (a platform key with user
  // verification, answering without a prompt).
  const context = await browser.newContext({
    baseURL: `https://localhost:${process.env.E2E_HTTPS_PORT ?? '18443'}`,
    ignoreHTTPSErrors: true,
    locale: 'fr-FR',
  })
  const named = await context.newPage()
  const cdp = await context.newCDPSession(named)
  await cdp.send('WebAuthn.enable')
  const { authenticatorId } = await cdp.send('WebAuthn.addVirtualAuthenticator', {
    options: {
      protocol: 'ctap2',
      transport: 'internal',
      hasResidentKey: true,
      hasUserVerification: true,
      isUserVerified: true,
      automaticPresenceSimulation: true,
    },
  })

  await signIn(named)
  await named.goto('/settings')
  const card = named.getByRole('region', { name: 'Passkeys' })
  await expect(card.getByText('Aucune passkey enregistrée.')).toBeVisible()
  await card.getByLabel('Nom de la passkey').fill('Portable E2E')
  await card
    .getByLabel('Code de l’application d’authentification')
    .fill(await freshTotpCode(account.sharedKey))
  await card.getByRole('button', { name: 'Ajouter une passkey' }).click()
  await expect(card.getByTestId('passkey-row')).toContainText('Portable E2E')
  const { credentials } = await cdp.send('WebAuthn.getCredentials', { authenticatorId })
  expect(credentials).toHaveLength(1)
  expect(credentials[0]?.rpId).toBe('localhost')

  // Password, then the passkey in place of the TOTP code.
  await named.getByRole('button', { name: 'Se déconnecter' }).click()
  await expect(named).toHaveURL(/\/login/)
  await signInWithPassword(named)
  await named.getByRole('button', { name: 'Utiliser une passkey' }).click()
  await expect(named.getByRole('heading', { name: 'Tableau de bord' })).toBeVisible()
  if (process.env.E2E_SHOTS)
    await named.screenshot({ path: join(process.env.E2E_SHOTS, 'passkey-signed-in.png') })

  // Removal asks for the TOTP code again.
  await named.goto('/settings')
  await card.getByRole('button', { name: 'Supprimer Portable E2E' }).click()
  const row = card.getByTestId('passkey-row')
  await row
    .getByLabel('Code de l’application d’authentification')
    .fill(await freshTotpCode(account.sharedKey))
  await row.getByRole('button', { name: 'Supprimer', exact: true }).click()
  await expect(card.getByText('Aucune passkey enregistrée.')).toBeVisible()
  if (process.env.E2E_SHOTS)
    await named.screenshot({ path: join(process.env.E2E_SHOTS, 'passkeys-card.png'), fullPage: true })

  // Adding the passkey ended the other sessions of the account (S1): the one on the IP address is gone.
  await named.goto('/audit')
  await expect(named.getByRole('row').filter({ hasText: 'Passkey ajoutée' }).first()).toBeVisible()
  await expect(named.getByRole('row').filter({ hasText: 'Passkey supprimée' }).first()).toBeVisible()
  await page.goto('/audit')
  await expect(page).toHaveURL(/\/login/)
  await context.close()
})

test('expired session: redirect to sign-in, return to the page, draft of the form kept', async ({
  page,
  context,
}) => {
  const apiInFlight = trackApiRequests(page)
  await signIn(page)
  // The dashboard loads its data on arrival: leave it only once those requests are over, so that a navigation never
  // cancels one (the list above would then keep it as pending).
  await expect.poll(apiInFlight).toEqual([])
  await page.goto('/settings')
  await page.getByRole('link', { name: 'Marque' }).click()
  await expect(page).toHaveURL(/\/admin\/brand$/)

  // A draft is typed, then the session dies (here: the session cookie disappears).
  const name = page.getByLabel('Nom du produit')
  await name.fill('Nom en cours de saisie')
  await expireSession(context, apiInFlight)

  // The next authenticated call is answered with 401.
  await page.getByRole('button', { name: 'Enregistrer' }).click()
  await expect(page).toHaveURL(/\/login\?expired=1&returnTo=%2Fadmin%2Fbrand/)
  await expect(page.getByRole('status')).toContainText('Votre session a expiré')

  // Signing in again brings the person back to the page, with the draft.
  await page.getByLabel('Identifiant').fill(userName)
  await page.getByLabel('Mot de passe').fill(password)
  await page.getByRole('button', { name: 'Se connecter' }).click()
  await page.getByLabel('Code à 6 chiffres').fill(await freshTotpCode(account.sharedKey))
  // The shell opens the event stream again on its return. That request is not counted by `apiInFlight`: if the cookie
  // went away before the server answered it, the refused stream would send the page to the sign-in page by itself,
  // with this page as `returnTo`, before the click below. So the session only expires once the stream is open.
  const streamOpen = page.waitForResponse(
    (response) => new URL(response.url()).pathname === '/api/v1/events' && response.status() === 200,
  )
  await page.getByRole('button', { name: 'Valider' }).click()
  await expect(page).toHaveURL(/\/admin\/brand$/)
  await expect(page.getByLabel('Nom du produit')).toHaveValue('Nom en cours de saisie')
  await streamOpen

  // An expired session also stops plain navigation: the audit page redirects, remembering where to come back.
  await expireSession(context, apiInFlight)
  await page.getByRole('link', { name: 'Audit' }).click()
  await expect(page).toHaveURL(/\/login\?expired=1&returnTo=%2Faudit/)
})

for (const scheme of ['light', 'dark'] as const) {
  test(`sign-in page is usable on a phone (${scheme})`, async ({ browser }) => {
    const context = await browser.newContext({
      viewport: { width: 375, height: 740 },
      colorScheme: scheme,
      ignoreHTTPSErrors: true,
      locale: 'fr-FR',
    })
    const page = await context.newPage()
    await page.goto('/login')

    await expect(page.getByLabel('Identifiant')).toBeVisible()
    await expect(page.getByRole('button', { name: 'Se connecter' })).toBeVisible()
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
    expect(overflow, 'no horizontal scroll').toBeLessThanOrEqual(0)
    await page.screenshot({ path: `test-results/login-mobile-${scheme}.png` })
    await context.close()
  })
}

test('agents page: groups, then the "Add an agent" wizard shows the archive command with the token on stdin', async ({
  page,
}) => {
  await signIn(page)
  await page.getByRole('link', { name: 'Agents' }).click()
  await expect(page).toHaveURL(/\/agents$/)
  await expect(page.getByText("Aucun agent enrôlé pour l'instant.", { exact: false })).toBeVisible()

  // A group, created from the manager.
  await page.getByRole('button', { name: 'Groupes et étiquettes' }).click()
  const groups = page.getByRole('region', { name: 'Groupes' })
  await groups.getByLabel('Nouveau groupe').fill('Production')
  await groups.getByRole('radio', { name: 'Orange' }).check({ force: true })
  await groups.getByRole('button', { name: 'Ajouter' }).click()
  await expect(groups.getByText('Production')).toBeVisible()
  await page.getByRole('button', { name: 'Fermer' }).click()
  await expect(page.getByLabel('Groupe')).toContainText('Production')

  // The wizard: a real token, the command for the platform, the token only on the standard input.
  await page.getByRole('button', { name: 'Ajouter un agent' }).click()
  const dialog = page.getByRole('dialog', { name: 'Ajouter un agent' })
  await dialog.getByLabel('Libellé du jeton').fill('Serveur web')
  await dialog.getByLabel('Dossiers à sauvegarder').fill('/srv')
  await dialog.getByRole('button', { name: 'Générer le jeton' }).click()

  const command = dialog.getByTestId('install-command')
  await expect(command).toContainText('tar xzf <archive>.tar.gz')
  await expect(command).toContainText("printf '%s' '")
  await expect(command).toContainText('| sudo ./install.sh --server https://127.0.0.1:9443')
  await expect(command).toContainText("--allowed-root '/srv' --token-stdin")
  expect(await command.innerText()).not.toMatch(/--token(?!-stdin)/)
  await expect(dialog.getByText("En attente de l'agent…")).toBeVisible()

  // Closing forgets the token: the wizard starts again from its form.
  await dialog.getByRole('button', { name: 'Fermer' }).click()
  await page.getByRole('button', { name: 'Ajouter un agent' }).click()
  await expect(page.getByTestId('install-command')).toHaveCount(0)
})

test('files browser: a real agent, a folder of more than 10 000 entries, an unreadable file, then the agent goes offline', async ({
  page,
}) => {
  test.setTimeout(240_000)
  // E2E_SHOTS=<folder>: keeps screenshots of the screens, to look at them.
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)
  const root = createFixtures(10_050)

  // The wizard hands out the token and the pinned fingerprint, exactly as an operator would use them.
  await page.getByRole('link', { name: 'Agents' }).click()
  await page.getByRole('button', { name: 'Ajouter un agent' }).click()
  const dialog = page.getByRole('dialog', { name: 'Ajouter un agent' })
  await dialog.getByLabel('Libellé du jeton').fill('Fichiers E2E')
  await dialog.getByLabel('Dossiers à sauvegarder').fill(root)
  await dialog.getByRole('button', { name: 'Générer le jeton' }).click()
  const text = await dialog.getByTestId('install-command').innerText()
  const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
  const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
  const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
  expect(token && fingerprint && server).toBeTruthy()

  const agent = startAgent({
    serverUrl: server ?? '',
    caFingerprint: fingerprint ?? '',
    token: token ?? '',
    root,
  })
  try {
    // The wizard notices the enrolment, then the agent opens the page of the agent.
    await expect(dialog.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await dialog.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('tab', { name: 'Fichiers' }).click()

    // Roots, then the small folder: the unreadable file does not hide the rest.
    await shot('1-racines')
    await page.getByRole('button', { name: `Ouvrir ${root}` }).click()
    await page.getByRole('button', { name: 'Ouvrir small' }).click()
    await expect(page.getByText('readme.txt')).toBeVisible()
    await expect(page.getByText('private.key')).toBeVisible()
    if (!agentRunsAsRoot()) {
      await expect(page.getByRole('checkbox', { name: 'Sélectionner private.key' })).toBeDisabled()
    }
    await page.getByRole('checkbox', { name: 'Sélectionner readme.txt' }).check()
    await shot('2-dossier-fichier-illisible')

    // More than 10 000 entries: the first page is shown at once, the rest follows the scroll, the DOM stays small.
    const trail = page.getByRole('navigation', { name: 'Chemin' })
    await trail.getByRole('button', { name: root }).click()
    const started = Date.now()
    await page.getByRole('button', { name: 'Ouvrir big' }).click()
    await expect(page.getByText('file-00000.txt')).toBeVisible()
    expect(Date.now() - started).toBeLessThan(5_000)
    const scroller = page.getByTestId('file-scroller')
    const loaded = page.getByRole('status').filter({ hasText: 'chargé' })
    const scrolling = Date.now()
    await expect
      .poll(
        async () => {
          await scroller.evaluate((element) => {
            element.scrollTop = element.scrollHeight
          })
          return loaded.textContent()
        },
        { timeout: 90_000, intervals: [100] },
      )
      .toMatch(/^10\s?050 éléments chargés$/)
    console.log(`10 050 entries loaded by scrolling in ${String(Date.now() - scrolling)} ms`)
    await scroller.evaluate((element) => {
      element.scrollTop = element.scrollHeight
    })
    await expect(page.getByText('file-10049.txt')).toBeVisible()
    expect(await page.getByRole('row').count()).toBeLessThan(80)
    await scroller.evaluate((element) => {
      element.scrollTop = 4000 * 44
    })
    await expect(page.getByText('file-04000.txt')).toBeVisible()
    await shot('3-gros-dossier')

    // The selection made in another folder is still there.
    await expect(page.getByRole('region', { name: 'Sélection' })).toContainText(`${root}/small/readme.txt`)

    // The agent stops: the UI says so within the minute, and no request waits forever.
    agent.stop()
    await expect(page.getByText('Hors ligne').first()).toBeVisible({ timeout: 90_000 })
    await page.getByRole('button', { name: 'Actualiser' }).click()
    await expect(page.getByRole('heading', { name: 'Agent hors ligne' })).toBeVisible({ timeout: 15_000 })
    await shot('4-agent-hors-ligne')
  } catch (error) {
    console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    agent.cleanup()
  }
})

test('destinations: creation by pasting the rclone token, rename, test through a real agent, deletion', async ({
  page,
}) => {
  test.setTimeout(240_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)
  await page.getByRole('link', { name: 'Destinations' }).click()
  await expect(page.getByText('Aucune destination pour l’instant')).toBeVisible()
  await shot('destinations-1-vide')

  // No public URL is configured here: the integrated flow is off and the fallback is the default.
  await page.getByRole('button', { name: 'Nouvelle destination' }).first().click()
  const create = page.getByRole('dialog', { name: 'Nouvelle destination Google Drive' })
  await create.getByLabel('Nom').fill('Drive E2E')
  await create.getByLabel('ID client OAuth').fill('e2e-client.apps.googleusercontent.com')
  await create.getByLabel('Secret client OAuth').fill('GOCSPX-e2e-secret')
  await shot('destinations-2-client')
  await create.getByRole('button', { name: 'Continuer' }).click()
  await expect(create.getByText('adresse publique du serveur n’est pas configurée')).toBeVisible()
  await expect(create.getByRole('button', { name: 'Autoriser avec Google' })).toHaveCount(0)
  await expect(create.getByTestId('authorize-command')).toContainText(
    '"e2e-client.apps.googleusercontent.com"',
  )
  await expect(create.getByTestId('authorize-command')).not.toContainText('GOCSPX-e2e-secret')

  // A text that is not a token is refused by the server; the real output of rclone authorize is accepted.
  await create.getByLabel('Résultat de rclone authorize').fill('not a token')
  await create.getByRole('button', { name: 'Enregistrer le token' }).click()
  await expect(create.getByRole('alert')).toContainText('n’est pas un token rclone valide')
  await shot('destinations-3-coller-token')
  const expiry = new Date(Date.now() + 3_600_000).toISOString()
  await create
    .getByLabel('Résultat de rclone authorize')
    .fill(
      `Paste the following into your remote machine --->\n{"access_token":"ya29.e2e","token_type":"Bearer","refresh_token":"1//e2e","expiry":"${expiry}"}\n<---End paste`,
    )
  await create.getByRole('button', { name: 'Enregistrer le token' }).click()
  await expect(create).toHaveCount(0)

  const card = page.getByTestId('destination-card').filter({ hasText: 'Drive E2E' })
  await expect(card.getByText('Connectée')).toBeVisible()
  await expect(card).not.toContainText('GOCSPX')

  // Rename; a name already used is refused.
  await card.getByRole('button', { name: 'Renommer la destination Drive E2E' }).click()
  const rename = page.getByRole('dialog', { name: 'Modifier la destination' })
  await rename.getByLabel('Nom').fill('Drive E2E renommé')
  await rename.getByRole('button', { name: 'Enregistrer' }).click()
  await expect(page.getByRole('heading', { name: 'Drive E2E renommé' })).toBeVisible()

  // Test: no agent is online yet.
  const renamed = page.getByTestId('destination-card').filter({ hasText: 'Drive E2E renommé' })
  await renamed.getByRole('button', { name: 'Tester la destination Drive E2E renommé' }).click()
  const noAgent = page.getByRole('dialog', { name: 'Tester Drive E2E renommé' })
  await expect(noAgent.getByText('Aucun agent en ligne')).toBeVisible()
  await expect(noAgent.getByRole('button', { name: 'Lancer le test' })).toBeDisabled()
  await noAgent.getByRole('button', { name: 'Fermer' }).click()

  // A real agent comes online (token and fingerprint from the wizard, as an operator would use them).
  const root = createFixtures(5)
  await page.getByRole('link', { name: 'Agents' }).click()
  await page.getByRole('button', { name: 'Ajouter un agent' }).click()
  const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
  await wizard.getByLabel('Libellé du jeton').fill('Destinations E2E')
  await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
  await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
  const text = await wizard.getByTestId('install-command').innerText()
  const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
  const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
  const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
  expect(token && fingerprint && server).toBeTruthy()
  const agent = startAgent({
    serverUrl: server ?? '',
    caFingerprint: fingerprint ?? '',
    token: token ?? '',
    root,
  })
  try {
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('button', { name: 'Terminer' }).click()

    await page.getByRole('link', { name: 'Destinations' }).click()
    await page.getByRole('button', { name: 'Tester la destination Drive E2E renommé' }).click()
    const run = page.getByRole('dialog', { name: 'Tester Drive E2E renommé' })
    await expect(run.getByLabel('Agent qui exécute le test').locator('option')).toHaveCount(1)
    await run.getByRole('button', { name: 'Lancer le test' }).click()

    // This agent has no rclone next to it, so it cannot run the test: the stable code explains it, nothing leaks.
    const result = run.getByTestId('test-result')
    await expect(result).toHaveAttribute('data-code', 'agent_error', { timeout: 60_000 })
    await expect(result).toContainText('L’agent n’a pas pu exécuter le test.')
    await expect(run.getByRole('button', { name: 'Relancer le test' })).toBeEnabled()
    await shot('destinations-4-resultat-test')
    await run.getByRole('button', { name: 'Fermer' }).click()
  } catch (error) {
    console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    agent.cleanup()
  }

  // Delete, after the confirmation and the current code (10c-2).
  await page.getByRole('button', { name: 'Supprimer la destination Drive E2E renommé' }).click()
  const deletion = page.getByRole('dialog')
  await deletion.getByLabel(/Code de l’application/).fill(await freshTotpCode(account.sharedKey))
  await deletion.getByRole('button', { name: 'Supprimer' }).click()
  await expect(page.getByText('Aucune destination pour l’instant')).toBeVisible()

  // Every step was audited, none with a secret.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Destination créée')
  await expect(table).toContainText('Destination testée')
  await expect(table).toContainText('Destination supprimée')
  await expect(page.locator('body')).not.toContainText('GOCSPX-e2e-secret')
})

test('jobs and runs: a job with an upload limit, run now, live progress, cancel, a finished run, audit', async ({
  page,
}) => {
  test.setTimeout(300_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)

  // A connected destination (token pasted, as in the destinations scenario).
  await page.getByRole('link', { name: 'Destinations' }).click()
  await page.getByRole('button', { name: 'Nouvelle destination' }).first().click()
  const create = page.getByRole('dialog', { name: 'Nouvelle destination Google Drive' })
  await create.getByLabel('Nom').fill('Drive jobs')
  await create.getByLabel('ID client OAuth').fill('jobs-client.apps.googleusercontent.com')
  await create.getByLabel('Secret client OAuth').fill('GOCSPX-jobs-secret')
  await create.getByRole('button', { name: 'Continuer' }).click()
  const expiry = new Date(Date.now() + 3_600_000).toISOString()
  await create
    .getByLabel('Résultat de rclone authorize')
    .fill(`{"access_token":"ya29.jobs","token_type":"Bearer","refresh_token":"1//jobs","expiry":"${expiry}"}`)
  await create.getByRole('button', { name: 'Enregistrer le token' }).click()
  await expect(create).toHaveCount(0)

  // A real agent with stand-ins for restic and rclone.
  const root = createFixtures(5)
  const tools = createFakeTools()
  await page.getByRole('link', { name: 'Agents' }).click()
  await page.getByRole('button', { name: 'Ajouter un agent' }).click()
  const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
  await wizard.getByLabel('Libellé du jeton').fill('Jobs E2E')
  await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
  await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
  const text = await wizard.getByTestId('install-command').innerText()
  const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
  const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
  const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
  expect(token && fingerprint && server).toBeTruthy()
  const agent = startAgent({
    serverUrl: server ?? '',
    caFingerprint: fingerprint ?? '',
    token: token ?? '',
    root,
    tools,
  })
  try {
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })

    // The selection of the file browser opens the job editor.
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('tab', { name: 'Fichiers' }).click()
    await page.getByRole('button', { name: `Ouvrir ${root}` }).click()
    await page.getByRole('checkbox', { name: 'Sélectionner small' }).click()
    await page.getByRole('link', { name: 'Créer un job avec cette sélection' }).click()

    const editor = page.getByRole('dialog', { name: 'Nouveau job' })
    await expect(editor.getByLabel('Sources')).toHaveValue(`${root}/small`)
    await editor.getByLabel('Nom').fill('Documents E2E')
    await editor.getByLabel('Destination').selectOption({ label: 'Drive jobs' })
    await editor.getByLabel('Limiter la vitesse d’envoi').check()
    await editor.getByLabel('Limite en dehors des plages').fill('1')
    await editor.getByRole('button', { name: 'Ajouter une plage' }).click()
    await editor.getByLabel('Limite dans la plage').fill('2')
    await editor.getByRole('button', { name: 'Ajouter une plage' }).click()
    await editor.getByRole('button', { name: 'Week-end' }).last().click()
    await editor.getByLabel('De', { exact: true }).last().fill('22:00')
    await editor.getByLabel('À', { exact: true }).last().fill('06:00')
    await shot('jobs-1-editeur')

    // Schedule (05a-1): a new job starts daily at 02:00; the next 5 runs come from the server (Cronos).
    const planning = editor.getByRole('group', { name: 'Planification' })
    await expect(planning.getByRole('radio', { name: 'Quotidien' })).toHaveAttribute('aria-checked', 'true')
    await planning.getByLabel('Heure', { exact: true }).fill('02:30')
    await planning.getByLabel('Fuseau horaire', { exact: true }).fill('Europe/Paris')
    const preview = planning.getByRole('list', { name: 'Prochaines exécutions' })
    await expect(preview.getByRole('listitem')).toHaveCount(5)
    await expect(preview.getByRole('listitem').first()).toContainText('02:30 UTC+1')
    await expect(planning.getByTestId('schedule-preview')).toContainText('30 2 * * *')
    await planning.scrollIntoViewIfNeeded()
    await shot('jobs-4-planification-quotidienne')
    await planning.getByRole('radio', { name: 'Hebdomadaire' }).click()
    await planning.getByLabel('Jour', { exact: true }).selectOption({ label: 'Samedi' })
    await expect(planning.getByTestId('schedule-preview')).toContainText('30 2 * * 6')
    await expect(preview.getByRole('listitem').first()).toContainText('sam.')
    await shot('jobs-5-planification-hebdomadaire')
    await planning.getByRole('radio', { name: 'Cron avancé' }).click()
    await expect(planning.getByLabel('Expression cron')).toHaveValue('')
    await planning.getByLabel('Expression cron').fill('*/2 * * * *')
    await expect(planning.getByText(/au moins 5 minutes entre deux exécutions/).last()).toBeVisible()
    await shot('jobs-6-cron-refuse')
    await planning.getByLabel('Expression cron').fill('30 2 * * 1-5')
    await expect(preview.getByRole('listitem')).toHaveCount(5)
    // Monday to Friday only, whatever the day the test runs on.
    await expect(preview.getByRole('listitem').filter({ hasText: /sam\.|dim\./ })).toHaveCount(0)
    await shot('jobs-7-cron-avance')
    const retention = editor.getByRole('group', { name: 'Rétention' })
    await retention.getByLabel('Derniers').fill('3')
    await retention.scrollIntoViewIfNeeded()
    await shot('jobs-8-retention')
    await editor.getByRole('button', { name: 'Créer le job' }).click()

    // The repository password is shown once, and never reappears in the page afterwards.
    const repository = page.getByRole('dialog', { name: 'Mot de passe du dépôt' })
    await expect(repository.getByTestId('repository-password')).toHaveText(/^[A-Za-z0-9_-]{43}$/)
    await shot('jobs-2-mot-de-passe-depot')
    await repository.getByRole('button', { name: 'Je l’ai noté' }).click()
    await expect(page.getByTestId('repository-password')).toHaveCount(0)

    const card = page.getByTestId('job-card').filter({ hasText: 'Documents E2E' })
    await expect(card.getByTestId('job-bandwidth')).toContainText('1 Mio/s par défaut')
    await expect(card.getByTestId('job-bandwidth')).toContainText('2 Mio/s de 08:00 à 19:00 (Jours ouvrés)')
    await expect(card.getByTestId('job-bandwidth')).toContainText('Illimité de 22:00 à 06:00 (Week-end)')
    await expect(card.getByText('Jamais exécuté')).toBeVisible()
    await expect(card.getByTestId('job-schedule')).toHaveText('Cron 30 2 * * 1-5 (Europe/Paris)')
    await expect(card.getByTestId('job-next-run')).toContainText('02:30')
    await expect(card.getByTestId('job-retention')).toHaveText(
      '3 derniers, 7 quotidiens, 4 hebdomadaires, 12 mensuels',
    )
    // The agent received the job in its schedule (SyncSchedule after the creation).
    await expect
      .poll(() => agent.log(), { timeout: 5_000 })
      .toMatch(/Schedule revision [0-9a-f]{32} received \(1 jobs\)/)
    await shot('jobs-3-liste')

    // Run now: a long run, followed live, then cancelled.
    tools.setDuration(40)
    await card.getByRole('button', { name: 'Exécuter maintenant le job Documents E2E' }).click()
    await expect(card.getByRole('progressbar')).toBeVisible({ timeout: 30_000 })
    await page.getByRole('link', { name: 'Exécutions' }).click()
    const row = page.getByTestId('run-row').first()
    await expect(row.getByText('En cours')).toBeVisible()
    await expect
      .poll(async () => Number(await row.getByRole('progressbar').getAttribute('aria-valuenow')), {
        timeout: 30_000,
      })
      .toBeGreaterThan(0)
    await page.waitForTimeout(900) // the card's entrance animation
    await shot('runs-1-en-cours')
    await row.getByRole('button', { name: 'Annuler l’exécution du job Documents E2E' }).click()
    await expect(row.getByText('Annulée')).toBeVisible({ timeout: 30_000 })
    await expect(row.getByRole('progressbar')).toHaveCount(0)

    // A second run goes to its end: the restic figures show in the details.
    tools.setDuration(2)
    await page.getByRole('link', { name: 'Jobs' }).click()
    await page
      .getByTestId('job-card')
      .filter({ hasText: 'Documents E2E' })
      .getByRole('button', { name: 'Exécuter maintenant le job Documents E2E' })
      .click()
    await page.getByRole('link', { name: 'Exécutions' }).click()
    await expect(page.getByTestId('run-row').first().getByText('Réussie')).toBeVisible({ timeout: 30_000 })
    await expect(page.getByTestId('run-row')).toHaveCount(2)
    await shot('runs-2-historique')
    await page.getByTestId('run-row').first().getByRole('button', { name: 'Documents E2E' }).click()
    const detail = page.getByRole('dialog', { name: 'Exécution de Documents E2E' })
    await expect(detail).toContainText('150')
    await expect(detail).toContainText('20 Mo')
    await shot('runs-3-detail')
    await detail.getByRole('button', { name: 'Fermer' }).click()
  } catch (error) {
    console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    agent.cleanup()
  }

  // Both manual actions were audited, and no secret appears.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Job créé')
  await expect(table).toContainText('Exécution lancée')
  await expect(table).toContainText("Annulation d'exécution demandée")
  await expect(page.locator('body')).not.toContainText('GOCSPX-jobs-secret')
})

test('docker and databases: discovery, a database job with Compose and a stop, restores, cancellation and the manual procedure', async ({
  page,
}) => {
  test.setTimeout(420_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)
  const apiInFlight = trackApiRequests(page)

  // A real agent with stand-ins for restic, rclone and docker (one MariaDB container of the Compose project `shop`).
  const root = createFixtures(2)
  const composeDir = join(root, 'shop')
  mkdirSync(composeDir)
  writeFileSync(join(composeDir, 'compose.yaml'), 'services: {}\n')
  chmodSync(composeDir, 0o755)
  const tools = createFakeTools()
  tools.setDuration(2)
  const docker = createFakeDocker(composeDir)
  await page.getByRole('link', { name: 'Agents' }).click()
  await page.getByRole('button', { name: 'Ajouter un agent' }).click()
  const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
  await wizard.getByLabel('Libellé du jeton').fill('Docker E2E')
  await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
  await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
  const text = await wizard.getByTestId('install-command').innerText()
  const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
  const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
  const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
  expect(token && fingerprint && server).toBeTruthy()
  const agent = startAgent({
    serverUrl: server ?? '',
    caFingerprint: fingerprint ?? '',
    token: token ?? '',
    root,
    tools,
    docker,
  })
  try {
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    // Several agents run on this machine: a name of its own tells them apart.
    await page.getByRole('button', { name: "Renommer l'agent" }).click()
    await page.getByLabel("Nom de l'agent").fill('agent-docker')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByRole('heading', { name: 'agent-docker' })).toBeVisible()

    // Docker tab (F02): nothing is discovered until an administrator asks.
    await page.getByRole('tab', { name: 'Docker' }).click()
    const empty = page.getByTestId('docker-empty')
    await expect(empty).toContainText('docker.enabled')
    await shot('bases-1-docker-vide')
    await empty.getByRole('button', { name: 'Lancer la découverte' }).click()
    const container = page.getByTestId('docker-container')
    await expect(container).toHaveCount(1, { timeout: 30_000 })
    await expect(container).toContainText('shop-db')
    await expect(container).toContainText('MariaDB')
    await expect(container).toContainText('Détectés')
    await expect(page.getByTestId('docker-project')).toContainText(composeDir)
    // No value of the container's environment is on the page.
    await expect(page.locator('body')).not.toContainText('e2e-root-pw')
    await page.waitForTimeout(900) // the cards' entrance animation
    await shot('bases-2-docker-decouverte')

    // "Back up this database": the instance is created in one click, then the job editor opens with it.
    await container.getByRole('button', { name: 'Sauvegarder la base du conteneur shop-db' }).click()
    const editor = page.getByRole('dialog', { name: 'Nouveau job' })
    await expect(editor.getByLabel('Instance de la source de base 1')).toHaveValue(/.+/, { timeout: 15_000 })
    await editor.getByLabel('Nom', { exact: true }).fill('Bases E2E')
    await editor.getByLabel('Destination').selectOption({ label: 'Drive jobs' })
    await editor.getByLabel('Bases de la source 1 (vide : toutes)').fill('shop')
    await editor.getByRole('button', { name: 'Ajouter un projet Compose' }).click()
    await editor.getByLabel('Projet de la source Compose 1').selectOption('shop')
    await editor.getByLabel('Arrêter un projet Compose pendant la sauvegarde').check()
    await editor.getByLabel('Projet à arrêter').selectOption('shop')
    await editor.getByLabel('Durée d’arrêt maximale (secondes)').fill('120')
    await editor.getByTestId('database-sources').scrollIntoViewIfNeeded()
    await shot('bases-3-editeur-sources-typees')
    await editor.getByTestId('docker-consistency').scrollIntoViewIfNeeded()
    await shot('bases-4-editeur-coherence-docker')
    await editor.getByRole('button', { name: 'Créer le job' }).click()
    await page
      .getByRole('dialog', { name: 'Mot de passe du dépôt' })
      .getByRole('button', { name: 'Je l’ai noté' })
      .click()

    const card = page.getByTestId('job-card').filter({ hasText: 'Bases E2E' })
    await expect(card.getByTestId('job-databases')).toContainText('shop-db : shop')
    await expect(card.getByTestId('job-compose')).toHaveText('shop')
    await expect(card.getByTestId('job-consistency')).toContainText('Arrête « shop » (au plus 120 s)')
    await page.waitForTimeout(900)
    await shot('bases-5-job-liste')

    // Run now: the database is dumped first, the project stopped for the files, then started again.
    await card.getByRole('button', { name: 'Exécuter maintenant le job Bases E2E' }).click()
    await page.getByRole('link', { name: 'Exécutions' }).click()
    // The row of this job: the page may load before the run exists, the first row then being an older run.
    const run = page
      .getByTestId('run-row')
      .filter({ has: page.getByRole('button', { name: 'Bases E2E', exact: true }) })
    await expect(run.first().getByText('Réussie')).toBeVisible({ timeout: 60_000 })
    const calls = docker.calls()
    const stop = calls.findIndex((c) => c.startsWith('stop'))
    const start = calls.findIndex((c) => c.startsWith('start'))
    expect(stop, calls.join('\n')).toBeGreaterThanOrEqual(0)
    expect(start, calls.join('\n')).toBeGreaterThan(stop)

    // Databases page: the instance reads the container's credentials; none is stored on the server.
    await page.getByRole('link', { name: 'Bases', exact: true }).click()
    const instance = page.getByTestId('database-card').filter({ hasText: 'shop-db' })
    await expect(instance.getByTestId('database-credentials')).toContainText('Lus dans le conteneur')
    await expect(page.locator('body')).not.toContainText('e2e-root-pw')
    await page.waitForTimeout(900)
    await shot('bases-6-page-bases')

    // The dashboard counts the instance.
    await page.getByRole('link', { name: 'Tableau de bord' }).click()
    await expect(page.getByTestId('databases-chip')).toBeVisible()
    await expect(page.getByLabel('Bases : 1 en ligne sur 1')).toBeVisible()
    await expect.poll(apiInFlight).toEqual([])
    await page.waitForTimeout(1500)
    await shot('bases-7-tableau-de-bord')

    // Restore into a NEW database (the default): nothing is overwritten.
    await page.getByRole('link', { name: 'Bases', exact: true }).click()
    await instance.getByRole('button', { name: 'Restaurer une base de shop-db' }).click()
    const dialog = page.getByRole('dialog', { name: /Restaurer une base de/ })
    await expect(dialog.getByLabel('Base à restaurer', { exact: true })).toHaveValue('shop')
    await expect(dialog.getByLabel('Nom de la base cible (facultatif)')).toHaveAttribute(
      'placeholder',
      /^shop_restore_\d{8}$/,
    )
    await shot('bases-8-restauration-nouvelle-base')
    await dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }).click()
    const progress = dialog.getByTestId('restore-progress')
    await expect(progress).toContainText('Réussie', { timeout: 60_000 })
    await expect(progress).toContainText(/shop → shop_restore_\d{8}/)
    await shot('bases-9-restauration-reussie')
    await dialog.getByRole('button', { name: 'Fermer' }).click()

    // Overwriting needs the name typed again and the current authenticator code: a wrong one is refused.
    await instance.getByRole('button', { name: 'Restaurer une base de shop-db' }).click()
    await expect(dialog.getByLabel('Base à restaurer', { exact: true })).toHaveValue('shop')
    await dialog.getByRole('radio', { name: /Par-dessus une base existante/ }).click()
    await dialog.getByLabel('Base à écraser', { exact: true }).fill('shop')
    await dialog.getByLabel('Retapez le nom de la base à écraser').fill('shop')
    await dialog.getByLabel('Code de l’application d’authentification').fill('000000')
    await dialog.getByTestId('overwrite-confirmation').scrollIntoViewIfNeeded()
    await shot('bases-10-ecrasement-confirmation')
    await dialog.getByRole('button', { name: 'Écraser la base' }).click()
    await expect(dialog.getByRole('alert').filter({ hasText: 'Code invalide' })).toBeVisible()
    await dialog
      .getByLabel('Code de l’application d’authentification')
      .fill(await freshTotpCode(account.sharedKey))
    await dialog.getByRole('button', { name: 'Écraser la base' }).click()
    await expect(dialog.getByTestId('restore-progress')).toContainText('Réussie', { timeout: 60_000 })
    await dialog.getByRole('button', { name: 'Fermer' }).click()

    // A restore in progress can be cancelled (the import is held until then).
    docker.hold(true)
    await instance.getByRole('button', { name: 'Restaurer une base de shop-db' }).click()
    await expect(dialog.getByLabel('Base à restaurer', { exact: true })).toHaveValue('shop')
    await dialog.getByRole('button', { name: 'Restaurer dans une nouvelle base' }).click()
    await expect(dialog.getByTestId('restore-progress')).toContainText('En cours', { timeout: 60_000 })
    await shot('bases-11-restauration-en-cours')
    await dialog.getByRole('button', { name: 'Annuler la restauration' }).click()
    await expect(dialog.getByTestId('restore-progress')).toContainText('Annulée', { timeout: 60_000 })
    docker.hold(false)
    await dialog.getByRole('button', { name: 'Fermer' }).click()
    const history = page.getByTestId('restore-row')
    await expect(history).toHaveCount(3)
    await expect(history.filter({ hasText: 'Annulée' })).toHaveCount(1)
    await expect(history.filter({ hasText: 'Écrasement d’une base existante' })).toHaveCount(1)
    await page.waitForTimeout(900)
    await shot('bases-12-historique-restaurations')

    // Redis is restored by hand: the procedure replaces the form.
    await page.getByRole('button', { name: 'Nouvelle instance' }).click()
    const creation = page.getByRole('dialog', { name: 'Nouvelle instance de base de données' })
    await creation.getByLabel('Agent').selectOption({ label: 'agent-docker' })
    await creation.getByLabel('Nom', { exact: true }).fill('cache')
    await creation.getByLabel('Moteur').selectOption('redis')
    await shot('bases-13-nouvelle-instance')
    await creation.getByRole('button', { name: 'Créer l’instance' }).click()
    await expect(page.getByTestId('database-card').filter({ hasText: 'cache' })).toBeVisible()
    await page.getByRole('button', { name: 'Restaurer une base de cache' }).click()
    const manual = page.getByTestId('manual-restore')
    await expect(manual).toContainText('--tag bh-db:cache/_all')
    await shot('bases-14-procedure-manuelle-redis')
    await page.getByRole('dialog').getByRole('button', { name: 'Fermer' }).click()

    // Dark theme.
    await page.getByRole('button', { name: 'Thème sombre' }).click()
    await instance.getByRole('button', { name: 'Restaurer une base de shop-db' }).click()
    await dialog.getByRole('radio', { name: /Par-dessus une base existante/ }).click()
    await dialog.getByTestId('overwrite-confirmation').scrollIntoViewIfNeeded()
    await shot('bases-15-ecrasement-sombre')
    await dialog.getByRole('button', { name: 'Annuler', exact: true }).click()
    await page.waitForTimeout(900)
    await shot('bases-16-page-bases-sombre')
    await page.getByRole('button', { name: 'Thème clair' }).click()
  } catch (error) {
    console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    console.log(`--- docker calls ---\n${docker.calls().join('\n')}`)
    throw error
  } finally {
    docker.hold(false)
    agent.cleanup()
  }

  // The requests, the confirmations and the cancellation were audited; no secret appears.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Instance de base de données créée')
  await expect(table).toContainText('Restauration de base demandée')
  await expect(table).toContainText('Annulation de restauration de base demandée')
  await expect(page.locator('body')).not.toContainText('e2e-root-pw')
})

test('snapshots and file restores: list, compare, browse and select, restore on the same agent, on another one with the TOTP code, cancel', async ({
  page,
}) => {
  test.setTimeout(420_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)

  // Two real agents sharing the stand-ins for restic and rclone: the restic one holds two snapshots of /data.
  const tools = createFakeTools()
  const agents: RunningAgent[] = []
  const enroll = async (label: string, name: string) => {
    const root = createFixtures(1)
    await page.getByRole('link', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Ajouter un agent' }).click()
    const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
    await wizard.getByLabel('Libellé du jeton').fill(label)
    await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
    await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
    const text = await wizard.getByTestId('install-command').innerText()
    const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
    const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
    const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
    expect(token && fingerprint && server).toBeTruthy()
    const agent = startAgent({
      serverUrl: server ?? '',
      caFingerprint: fingerprint ?? '',
      token: token ?? '',
      root,
      tools,
    })
    agents.push(agent)
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('button', { name: "Renommer l'agent" }).click()
    await page.getByLabel("Nom de l'agent").fill(name)
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByRole('heading', { name })).toBeVisible()
    return agent
  }
  const restoredUnder = async (agent: RunningAgent) => {
    const folder = await page.getByTestId('restore-directory').first().innerText()
    expect(folder.startsWith(`${agent.restoreDirectory}/`)).toBe(true)
    // Named by the agent: <yyyyMMdd-HHmmss UTC>-<8 hex digits of the restore id>.
    expect(folder.slice(agent.restoreDirectory.length + 1)).toMatch(/^\d{8}-\d{6}-[0-9a-f]{8}$/)
    return folder
  }

  try {
    const spare = await enroll('Secours E2E', 'agent-secours')
    const source = await enroll('Snapshots E2E', 'agent-source')

    // A job of the source agent, from the file browser.
    await page.getByRole('tab', { name: 'Fichiers' }).click()
    await page.getByRole('button', { name: `Ouvrir ${source.root}` }).click()
    await page.getByRole('checkbox', { name: 'Sélectionner small' }).click()
    await page.getByRole('link', { name: 'Créer un job avec cette sélection' }).click()
    const editor = page.getByRole('dialog', { name: 'Nouveau job' })
    await editor.getByLabel('Nom', { exact: true }).fill('Snapshots E2E')
    await editor.getByLabel('Destination').selectOption({ label: 'Drive jobs' })
    await editor.getByRole('button', { name: 'Créer le job' }).click()
    await page
      .getByRole('dialog', { name: 'Mot de passe du dépôt' })
      .getByRole('button', { name: 'Je l’ai noté' })
      .click()

    // The job page: its snapshots, newest first, read through the agent (F24).
    await page.getByRole('link', { name: 'Snapshots E2E', exact: true }).click()
    await expect(page.getByRole('heading', { name: 'Snapshots E2E' })).toBeVisible()
    await expect(page.getByText('agent-source → Drive jobs')).toBeVisible()
    const rows = page.getByTestId('snapshot-row')
    await expect(rows).toHaveCount(2, { timeout: 30_000 })
    await expect(rows.nth(0)).toContainText('22222222')
    await expect(rows.nth(1)).toContainText('11111111')
    await page.waitForTimeout(900) // the cards' entrance animation
    await shot('snapshots-1-liste')
    await page.getByLabel('Contenu', { exact: true }).selectOption('database')
    await expect(page.getByText(/Aucun snapshot pour ce filtre/)).toBeVisible({ timeout: 30_000 })
    await page.getByLabel('Contenu', { exact: true }).selectOption('all')
    await expect(rows).toHaveCount(2)

    // Comparison: what restic diff says, grouped by kind.
    await rows.nth(0).getByRole('checkbox').check()
    await rows.nth(1).getByRole('checkbox').check()
    await page.getByRole('button', { name: 'Comparer', exact: true }).click()
    await expect(page.getByText('Modifié (1)')).toBeVisible({ timeout: 30_000 })
    await expect(page.getByTestId('diff-added')).toContainText('/data/docs/budget.ods')
    await expect(page.getByTestId('diff-removed')).toContainText('/data/docs/notes.md')
    await expect(page.getByText('Fichiers : 1, dossiers : 0 (512 o)')).toBeVisible()
    await shot('snapshots-2-comparaison')
    await page.getByRole('button', { name: 'Retour aux snapshots' }).click()

    // Browse the newest snapshot; the selection is kept from one folder to another.
    await rows
      .nth(0)
      .getByRole('button', { name: /^Parcourir le snapshot/ })
      .click()
    await page.getByRole('button', { name: 'Ouvrir data' }).click()
    await page.getByRole('button', { name: 'Ouvrir docs' }).click()
    await page.getByRole('checkbox', { name: 'Sélectionner rapport.txt' }).check()
    await page.getByRole('navigation', { name: 'Chemin' }).getByRole('button', { name: 'data' }).click()
    await page.getByRole('checkbox', { name: 'Sélectionner photo.jpg' }).check()
    await expect(page.getByRole('list', { name: 'Éléments sélectionnés' }).getByRole('listitem')).toHaveCount(
      2,
    )
    await shot('snapshots-3-navigation-selection')

    // Restore the selection on the same agent (F21): a new dated folder under its restoreDirectory.
    await page.getByRole('button', { name: 'Restaurer la sélection' }).click()
    let dialog = page.getByRole('dialog')
    await expect(dialog.getByText('2 éléments sélectionnés')).toBeVisible()
    await shot('snapshots-4-restauration-meme-agent')
    await dialog.getByRole('button', { name: 'Restaurer', exact: true }).click()
    await expect(dialog.getByText('Réussie')).toBeVisible({ timeout: 30_000 })
    let folder = await restoredUnder(source)
    expect(existsSync(join(folder, 'data/docs/rapport.txt'))).toBe(true)
    expect(existsSync(join(folder, 'data/photo.jpg'))).toBe(true)
    expect(existsSync(join(folder, 'data/docs/budget.ods'))).toBe(false)
    await shot('snapshots-5-restauration-reussie')
    await dialog.getByRole('button', { name: 'Fermer' }).click()
    await page.getByRole('button', { name: 'Retour aux snapshots' }).click()

    // The whole older snapshot to the other agent (F25): only with the current TOTP code.
    await rows
      .nth(1)
      .getByRole('button', { name: /^Restaurer tout le snapshot/ })
      .click()
    dialog = page.getByRole('dialog')
    await dialog.getByRole('radio', { name: /^Un autre agent/ }).check()
    await dialog.getByLabel('Agent cible').selectOption({ label: 'agent-secours' })
    const code = dialog.getByLabel('Code de l’application d’authentification')
    await code.fill('000000')
    await dialog.getByRole('button', { name: 'Restaurer sur cet agent' }).click()
    await expect(dialog.getByText(/Code incorrect/)).toBeVisible()
    await expect(code).toHaveValue('')
    await dialog.getByTestId('cross-agent-confirmation').scrollIntoViewIfNeeded()
    await shot('snapshots-6-autre-agent-code-refuse')
    await code.fill(await freshTotpCode(account.sharedKey))
    await dialog.getByRole('button', { name: 'Restaurer sur cet agent' }).click()
    await expect(dialog.getByText('Réussie')).toBeVisible({ timeout: 30_000 })
    await expect(dialog.getByText('Autre agent')).toBeVisible()
    folder = await restoredUnder(spare)
    expect(existsSync(join(folder, 'data/docs/notes.md'))).toBe(true)
    await shot('snapshots-7-autre-agent-reussie')
    await dialog.getByRole('button', { name: 'Fermer' }).click()

    // A restore held by restic, then cancelled.
    tools.holdRestore(true)
    await rows
      .nth(0)
      .getByRole('button', { name: /^Restaurer tout le snapshot/ })
      .click()
    dialog = page.getByRole('dialog')
    await dialog.getByRole('button', { name: 'Restaurer', exact: true }).click()
    await expect(dialog.getByText('En cours')).toBeVisible({ timeout: 30_000 })
    await dialog.getByRole('button', { name: 'Annuler la restauration' }).click()
    await expect(dialog.getByText('Annulée')).toBeVisible({ timeout: 30_000 })
    tools.holdRestore(false)
    await dialog.getByRole('button', { name: 'Fermer' }).click()

    // The history of the job's restores.
    await page.getByRole('tab', { name: 'Restaurations' }).click()
    const restores = page.getByTestId('file-restore')
    await expect(restores).toHaveCount(3)
    await expect(restores.nth(0)).toContainText('Annulée')
    await expect(restores.nth(1)).toContainText('Vers agent-secours : tout le snapshot')
    await expect(restores.nth(2)).toContainText('Vers agent-source : 2 éléments')
    await page.waitForTimeout(900)
    await shot('snapshots-8-restaurations')

    // Dark theme, then a phone.
    await page.getByRole('button', { name: 'Thème sombre' }).click()
    await page.getByRole('tab', { name: 'Snapshots' }).click()
    await expect(rows).toHaveCount(2)
    await page.waitForTimeout(900)
    await shot('snapshots-9-liste-sombre')
    await rows.nth(0).getByRole('checkbox').check()
    await rows.nth(1).getByRole('checkbox').check()
    await page.getByRole('button', { name: 'Comparer', exact: true }).click()
    await expect(page.getByText('Modifié (1)')).toBeVisible({ timeout: 30_000 })
    await shot('snapshots-10-comparaison-sombre')
    await page.getByRole('button', { name: 'Thème clair' }).click()
    await page.getByRole('button', { name: 'Retour aux snapshots' }).click()
    await page.setViewportSize({ width: 390, height: 844 })
    await expect(rows).toHaveCount(2)
    // The wide table scrolls inside its card; nothing in it (an absolutely positioned label included) widens the page.
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
    expect(overflow, 'no horizontal scroll').toBeLessThanOrEqual(0)
    await shot('snapshots-11-mobile')
    await page.setViewportSize({ width: 1440, height: 900 })
  } catch (error) {
    for (const agent of agents) console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    tools.holdRestore(false)
    for (const agent of agents) agent.cleanup()
  }

  // Every step was audited.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Snapshot consulté')
  await expect(table).toContainText('Snapshots comparés')
  await expect(table).toContainText('Restauration de fichiers demandée')
  await expect(table).toContainText('Annulation de restauration de fichiers demandée')
})

test('integrity, restore tests and deletion protection: a check, a damaged repository, a test with its report, a deletion with the code, then the protection', async ({
  page,
}) => {
  test.setTimeout(420_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)

  const tools = createFakeTools()
  let agent: RunningAgent | undefined
  try {
    // A real agent, then a job of it whose first run creates the repository.
    const root = createFixtures(1)
    await page.getByRole('link', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Ajouter un agent' }).click()
    const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
    await wizard.getByLabel('Libellé du jeton').fill('Maintenance E2E')
    await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
    await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
    const text = await wizard.getByTestId('install-command').innerText()
    const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
    const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
    const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
    expect(token && fingerprint && server).toBeTruthy()
    agent = startAgent({
      serverUrl: server ?? '',
      caFingerprint: fingerprint ?? '',
      token: token ?? '',
      root,
      tools,
    })
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('button', { name: "Renommer l'agent" }).click()
    await page.getByLabel("Nom de l'agent").fill('agent-maintenance')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByRole('heading', { name: 'agent-maintenance' })).toBeVisible()

    await page.getByRole('tab', { name: 'Fichiers' }).click()
    await page.getByRole('button', { name: `Ouvrir ${agent.root}` }).click()
    await page.getByRole('checkbox', { name: 'Sélectionner small' }).click()
    await page.getByRole('link', { name: 'Créer un job avec cette sélection' }).click()
    const editor = page.getByRole('dialog', { name: 'Nouveau job' })
    await editor.getByLabel('Nom', { exact: true }).fill('Maintenance E2E')
    await editor.getByLabel('Destination').selectOption({ label: 'Drive jobs' })
    await editor.getByRole('button', { name: 'Créer le job' }).click()
    await page
      .getByRole('dialog', { name: 'Mot de passe du dépôt' })
      .getByRole('button', { name: 'Je l’ai noté' })
      .click()
    tools.setDuration(2)
    tools.missingRepository(true) // the first run creates the repository
    await page
      .getByTestId('job-card')
      .filter({ hasText: 'Maintenance E2E' })
      .getByRole('button', { name: 'Exécuter maintenant le job Maintenance E2E' })
      .click()
    await page.getByRole('link', { name: 'Exécutions' }).click()
    await expect(page.getByTestId('run-row').first().getByText('Réussie')).toBeVisible({ timeout: 60_000 })

    // Integrity (F20): a healthy repository first.
    await page.getByRole('link', { name: 'Intégrité', exact: true }).click()
    await expect(page.getByRole('heading', { name: 'Intégrité', exact: true })).toBeVisible()
    const card = page
      .getByTestId('repository-integrity')
      .filter({ hasText: 'agent-maintenance → Drive jobs' })
    await expect(card).toBeVisible()
    await card.getByRole('button', { name: 'Contrôler maintenant' }).click()
    await expect(card.getByText('Sain', { exact: true })).toBeVisible({ timeout: 60_000 })
    await expect(card.getByTestId('last-check')).not.toHaveText('Jamais')
    await page.waitForTimeout(900) // the cards' entrance animation
    await shot('maintenance-1-integrite-saine')

    // The same repository with a broken pack: the check ran, and found it damaged.
    tools.corruptRepository(true)
    await card.getByRole('button', { name: 'Contrôler maintenant' }).click()
    await expect(card.getByText('Endommagé', { exact: true })).toBeVisible({ timeout: 60_000 })
    const report = card.getByTestId('damage-report')
    await expect(report).toContainText('Dépôt endommagé : 2 erreurs détectées.')
    await expect(report).toContainText('5'.repeat(64))
    await expect(report).toContainText('repository contains errors')
    await shot('maintenance-2-integrite-endommagee')
    await card.getByRole('button', { name: /^Afficher l’historique/ }).click()
    await expect(card.getByTestId('check-row')).toHaveCount(2)

    // The dashboard asks for attention.
    await page.getByRole('link', { name: 'Tableau de bord', exact: true }).click()
    await expect(page.getByText(/est endommagé/).first()).toBeVisible({ timeout: 30_000 })
    await page.getByRole('link', { name: 'Intégrité', exact: true }).click()
    tools.corruptRepository(false)

    // Its schedule.
    await card.getByRole('button', { name: 'Réglages' }).click()
    const settings = page.getByRole('dialog')
    await settings.getByLabel('Intervalle (jours)').fill('14')
    await settings.getByLabel('Données relues (%)').fill('10')
    await shot('maintenance-3-reglages-integrite')
    await settings.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(card.getByText('Tous les 14 jours, 10 % des données relues')).toBeVisible()

    // Restore test (F23): a report to download, files verified by restic, nothing left behind.
    await page.getByRole('link', { name: 'Jobs', exact: true }).click()
    await page.getByRole('link', { name: 'Maintenance E2E', exact: true }).click()
    await page.getByRole('tab', { name: 'Tests de restauration' }).click()
    await page.getByRole('button', { name: 'Lancer un test maintenant' }).click()
    const test = page.getByTestId('restore-test').first()
    await expect(test.getByTestId('test-verdict')).toHaveText('Réussi', { timeout: 60_000 })
    await expect(test).not.toContainText('fichiers temporaires')
    await test.getByRole('button', { name: /^Afficher les \d+ fichiers vérifiés/ }).click()
    await expect(test.getByText('Vérifié').first()).toBeVisible()
    await page.waitForTimeout(900)
    await shot('maintenance-4-test-de-restauration')
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      test.getByRole('link', { name: 'Rapport' }).click(),
    ])
    expect(download.suggestedFilename()).toMatch(/^restore-test-[0-9a-f-]{36}\.json$/)
    const body = JSON.parse(readFileSync(await download.path(), 'utf8')) as {
      passed: boolean
      temporaryFilesLeft: boolean
      files: { path: string; result: string }[]
    }
    expect(body.passed).toBe(true)
    expect(body.temporaryFilesLeft).toBe(false)
    expect(body.files.length).toBeGreaterThan(0)
    expect(body.files.every((f) => f.path.startsWith('/data/') && f.result === 'Verified')).toBe(true)

    // Deletion (F26): a snapshot younger than the minimum age cannot be chosen; the code is asked; the request waits.
    tools.extraSnapshots(true)
    await page.getByRole('tab', { name: 'Suppressions' }).click()
    await page.getByRole('button', { name: 'Demander une suppression' }).click()
    const dialog = page.getByRole('dialog')
    await expect(dialog.getByRole('checkbox', { name: 'Supprimer le snapshot 33333333' })).toBeEnabled({
      timeout: 30_000,
    })
    await expect(dialog.getByRole('checkbox', { name: 'Supprimer le snapshot 44444444' })).toBeDisabled()
    await dialog.getByRole('checkbox', { name: 'Supprimer le snapshot 33333333' }).check()
    const code = dialog.getByLabel('Code de l’application d’authentification')
    await code.fill('000000')
    await dialog.getByRole('button', { name: 'Planifier la suppression' }).click()
    await expect(dialog.getByText(/Code incorrect/)).toBeVisible()
    await expect(code).toHaveValue('')
    await shot('maintenance-5-suppression-code-refuse')
    await code.fill(await freshTotpCode(account.sharedKey))
    await dialog.getByRole('button', { name: 'Planifier la suppression' }).click()
    await expect(dialog).toBeHidden({ timeout: 30_000 })
    const request = page.getByTestId('deletion-request').first()
    await expect(request).toContainText('Planifiée')
    await expect(request.getByTestId('deletion-effective')).toContainText(/dans \d+ heures/)
    await page.waitForTimeout(900)
    await shot('maintenance-6-suppression-planifiee')
    await request.getByRole('button', { name: 'Annuler la demande' }).click()
    await expect(request).toContainText('Annulée')
    await expect(request.getByRole('button', { name: 'Annuler la demande' })).toHaveCount(0)

    // Protection (S15): a value under its default is an unlock, said before the code is asked.
    await page.getByRole('button', { name: 'Paramètres', exact: true }).click()
    const protection = page.getByRole('form', { name: 'Protection contre la suppression' })
    await expect(protection.getByTestId('drive-warning')).toContainText(
      'Google Drive n’est pas un stockage immuable',
    )
    await protection.getByLabel('Âge minimal d’un snapshot (jours)').fill('3')
    await expect(protection.getByTestId('unlock-warning')).toBeVisible()
    await protection
      .getByLabel('Code de l’application d’authentification')
      .fill(await freshTotpCode(account.sharedKey))
    await protection.scrollIntoViewIfNeeded()
    await shot('maintenance-7-protection')
    await protection.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(protection.getByText('Protection enregistrée.')).toBeVisible()
    await protection
      .getByLabel('Code de l’application d’authentification')
      .fill(await freshTotpCode(account.sharedKey))
    await protection.getByRole('button', { name: 'Rétablir les défauts' }).click()
    await expect(protection.getByLabel('Âge minimal d’un snapshot (jours)')).toHaveValue('7')

    // Dark theme, then a phone: nothing widens the page.
    await page.getByRole('link', { name: 'Intégrité', exact: true }).click()
    await expect(card).toBeVisible()
    await page.getByRole('button', { name: 'Thème sombre' }).click()
    await page.waitForTimeout(900)
    await shot('maintenance-8-integrite-sombre')
    await page.getByRole('button', { name: 'Thème clair' }).click()
    await page.setViewportSize({ width: 390, height: 844 })
    await expect(card).toBeVisible()
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
    expect(overflow, 'no horizontal scroll').toBeLessThanOrEqual(0)
    await shot('maintenance-9-integrite-mobile')
    await page.setViewportSize({ width: 1440, height: 900 })
  } catch (error) {
    if (agent !== undefined) console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    tools.corruptRepository(false)
    tools.extraSnapshots(false)
    agent?.cleanup()
  }

  // Every change was audited.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Contrôle d’intégrité demandé')
  await expect(table).toContainText('Réglages d’intégrité modifiés')
  await expect(table).toContainText('Test de restauration demandé')
  await expect(table).toContainText('Suppression de snapshots demandée')
  await expect(table).toContainText('Suppression de snapshots annulée')
  await expect(table).toContainText('Protection contre la suppression modifiée')
})

/** A webhook receiver of the test: keeps what it is sent, and answers with the status the test asks for. */
async function startWebhookReceiver() {
  const received: { path: string; body: unknown }[] = []
  const answer = { status: 200 }
  const server: Server = createServer((request, response) => {
    const chunks: Buffer[] = []
    request.on('data', (chunk: Buffer) => chunks.push(chunk))
    request.on('end', () => {
      const text = Buffer.concat(chunks).toString('utf8')
      received.push({ path: request.url ?? '', body: text === '' ? null : (JSON.parse(text) as unknown) })
      response.statusCode = answer.status
      response.end('ok')
    })
  })
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve))
  const port = (server.address() as AddressInfo).port
  return {
    received,
    answer,
    url: `http://127.0.0.1:${String(port)}/hook/secret-path`,
    host: '127.0.0.1',
    close: () =>
      new Promise<void>((resolve) => {
        server.close(() => {
          resolve()
        })
      }),
  }
}

test('notifications: a webhook channel with its test, a rule, the send log, protected job rules, then the audit', async ({
  page,
}) => {
  test.setTimeout(180_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)
  const receiver = await startWebhookReceiver()
  try {
    await page.getByRole('button', { name: 'Notifications', exact: true }).click()
    await expect(page.getByRole('heading', { name: 'Notifications', level: 1 })).toBeVisible()

    // The default e-mail channel carries the job alerts: it cannot be deleted.
    const defaultChannel = page.getByTestId('channel').filter({ hasText: 'Par défaut' })
    await expect(defaultChannel).toBeVisible()
    await expect(defaultChannel.getByRole('button', { name: 'Supprimer' })).toHaveCount(0)

    // A webhook channel: the URL is write-only, only its host is shown.
    await page.getByRole('button', { name: 'Ajouter un canal' }).click()
    const dialog = page.getByRole('dialog', { name: 'Nouveau canal' })
    await dialog.getByLabel('Type').selectOption('webhook')
    await dialog.getByLabel('Nom', { exact: true }).fill('Receveur E2E')
    await dialog.getByLabel('URL du webhook').fill('ftp://refuse')
    await dialog.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(dialog.getByText('Saisissez une adresse http ou https complète.')).toBeVisible()
    await dialog.getByLabel('URL du webhook').fill(receiver.url)
    await dialog.getByRole('button', { name: 'Enregistrer' }).click()
    const channel = page.getByTestId('channel').filter({ hasText: 'Receveur E2E' })
    await expect(channel).toBeVisible()
    await expect(channel).toContainText(receiver.host)
    await expect(page.locator('body')).not.toContainText('secret-path')

    // The test: the receiver gets the documented JSON, then a refusal is worded from its code.
    await channel.getByRole('button', { name: 'Envoyer un test' }).click()
    await expect(channel.getByText('Message de test envoyé.')).toBeVisible()
    expect(receiver.received).toHaveLength(1)
    expect(receiver.received[0]?.path).toBe('/hook/secret-path')
    expect(receiver.received[0]?.body).toMatchObject({ version: 1, event: 'test' })
    receiver.answer.status = 503
    await channel.getByRole('button', { name: 'Envoyer un test' }).click()
    await expect(channel.getByText('Le service a refusé le message (HTTP 503).')).toBeVisible()
    receiver.answer.status = 200
    await shot('notifications-1-canaux')

    // Rules: the rules of a job's alerts are read-only, a new rule is created on the webhook.
    await page.getByRole('tab', { name: 'Règles' }).click()
    const jobRule = page.getByTestId('rule').filter({ hasText: 'Alerte du job' }).first()
    await expect(jobRule).toBeVisible()
    await expect(jobRule.getByRole('button', { name: 'Modifier' })).toHaveCount(0)
    await expect(jobRule.getByRole('link', { name: /^Voir / })).toBeVisible()

    await page.getByRole('button', { name: 'Ajouter une règle' }).click()
    const ruleDialog = page.getByRole('dialog', { name: 'Nouvelle règle' })
    await ruleDialog.getByLabel('Nom', { exact: true }).fill('Échecs E2E')
    await ruleDialog.getByLabel('Canal').selectOption({ label: 'Receveur E2E (Webhook)' })
    await ruleDialog.getByLabel('Événement').selectOption('agentOffline')
    await ruleDialog.getByLabel('Hors ligne depuis (minutes)').fill('2')
    await ruleDialog.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(ruleDialog.getByText('Saisissez un entier entre 5 et 10080.')).toBeVisible()
    await ruleDialog.getByLabel('Hors ligne depuis (minutes)').fill('20')
    await ruleDialog.getByLabel(/Délai minimal/).fill('45')
    await shot('notifications-2-regle')
    await ruleDialog.getByRole('button', { name: 'Enregistrer' }).click()
    const rule = page.getByTestId('rule').filter({ hasText: 'Échecs E2E' })
    await expect(rule).toContainText('Agent hors ligne')
    await expect(rule).toContainText('après 20 min')
    await expect(rule).toContainText('délai minimal 45 min')
    await shot('notifications-3-regles')

    // A channel used by a rule is refused, then freed once the rule is gone.
    await page.getByRole('tab', { name: 'Canaux' }).click()
    await channel.getByRole('button', { name: 'Supprimer' }).click()
    const confirm = page.getByRole('dialog', { name: 'Supprimer le canal' })
    await confirm.getByRole('button', { name: 'Supprimer' }).click()
    await expect(confirm.getByRole('alert')).toContainText('utilisé par une règle')
    await confirm.getByRole('button', { name: 'Annuler' }).click()

    // The send log renders (what it holds depends on the earlier scenarios).
    await page.getByRole('tab', { name: 'Journal d’envoi' }).click()
    await expect(page.getByRole('tabpanel')).toContainText(/Aucun message pour le moment|Statut/)
    await shot('notifications-4-journal')

    // Dark theme, then a phone: nothing widens the page.
    await page.getByRole('tab', { name: 'Règles' }).click()
    await page.getByRole('button', { name: 'Thème sombre' }).click()
    await page.waitForTimeout(900)
    await shot('notifications-5-sombre')
    await page.getByRole('button', { name: 'Thème clair' }).click()
    await page.setViewportSize({ width: 390, height: 844 })
    await expect(rule).toBeVisible()
    for (const tab of ['Règles', 'Canaux', 'Journal d’envoi']) {
      await page.getByRole('tab', { name: tab }).click()
      await page.waitForTimeout(300)
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
      expect(overflow, `no horizontal scroll on ${tab}`).toBeLessThanOrEqual(0)
    }
    await page.getByRole('tab', { name: 'Règles' }).click()
    await shot('notifications-6-mobile')
    await page.setViewportSize({ width: 1440, height: 900 })

    // Clean up: the rule, then the channel.
    await page
      .getByTestId('rule')
      .filter({ hasText: 'Échecs E2E' })
      .getByRole('button', { name: 'Supprimer' })
      .click()
    await page
      .getByRole('dialog', { name: 'Supprimer la règle' })
      .getByRole('button', { name: 'Supprimer' })
      .click()
    await expect(page.getByTestId('rule').filter({ hasText: 'Échecs E2E' })).toHaveCount(0)
    await page.getByRole('tab', { name: 'Canaux' }).click()
    await channel.getByRole('button', { name: 'Supprimer' }).click()
    await page
      .getByRole('dialog', { name: 'Supprimer le canal' })
      .getByRole('button', { name: 'Supprimer' })
      .click()
    await expect(channel).toHaveCount(0)
  } finally {
    await receiver.close()
  }

  // Every change was audited.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Canal de notification créé')
  await expect(table).toContainText('Canal de notification testé')
  await expect(table).toContainText('Règle de notification créée')
  await expect(table).toContainText('Règle de notification supprimée')
  await expect(table).toContainText('Canal de notification supprimé')
})

test('templates, weekly report and anomalies: a modified template with its preview, the report sent, a volume 15 times the usual', async ({
  page,
}) => {
  test.setTimeout(420_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)

  const tools = createFakeTools()
  const receiver = await startWebhookReceiver()
  let agent: RunningAgent | undefined
  try {
    // A real agent and a job of it, then a webhook channel with a rule for the anomalies and one for the report.
    const root = createFixtures(1)
    await page.getByRole('link', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Ajouter un agent' }).click()
    const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
    await wizard.getByLabel('Libellé du jeton').fill('Rapport E2E')
    await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
    await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
    const text = await wizard.getByTestId('install-command').innerText()
    const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
    const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
    const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
    expect(token && fingerprint && server).toBeTruthy()
    agent = startAgent({
      serverUrl: server ?? '',
      caFingerprint: fingerprint ?? '',
      token: token ?? '',
      root,
      tools,
    })
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('button', { name: "Renommer l'agent" }).click()
    await page.getByLabel("Nom de l'agent").fill('agent-rapport')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByRole('heading', { name: 'agent-rapport' })).toBeVisible()
    await page.getByRole('tab', { name: 'Fichiers' }).click()
    await page.getByRole('button', { name: `Ouvrir ${agent.root}` }).click()
    await page.getByRole('checkbox', { name: 'Sélectionner small' }).click()
    await page.getByRole('link', { name: 'Créer un job avec cette sélection' }).click()
    const editor = page.getByRole('dialog', { name: 'Nouveau job' })
    await editor.getByLabel('Nom', { exact: true }).fill('Rapport E2E')
    await editor.getByLabel('Destination').selectOption({ label: 'Drive jobs' })
    await editor.getByRole('button', { name: 'Créer le job' }).click()
    await page
      .getByRole('dialog', { name: 'Mot de passe du dépôt' })
      .getByRole('button', { name: 'Je l’ai noté' })
      .click()

    await page.getByRole('button', { name: 'Notifications', exact: true }).click()
    await page.getByRole('button', { name: 'Ajouter un canal' }).click()
    const channelDialog = page.getByRole('dialog', { name: 'Nouveau canal' })
    await channelDialog.getByLabel('Type').selectOption('webhook')
    await channelDialog.getByLabel('Nom', { exact: true }).fill('Receveur rapport')
    await channelDialog.getByLabel('URL du webhook').fill(receiver.url)
    await channelDialog.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByTestId('channel').filter({ hasText: 'Receveur rapport' })).toBeVisible()

    await page.getByRole('tab', { name: 'Règles' }).click()
    await page.getByRole('button', { name: 'Ajouter une règle' }).click()
    const anomalyRule = page.getByRole('dialog', { name: 'Nouvelle règle' })
    await anomalyRule.getByLabel('Nom', { exact: true }).fill('Anomalies E2E')
    await anomalyRule.getByLabel('Canal').selectOption({ label: 'Receveur rapport (Webhook)' })
    await anomalyRule.getByLabel('Événement').selectOption('anomaly')
    await anomalyRule.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByTestId('rule').filter({ hasText: 'Anomalies E2E' })).toContainText(
      'Anomalie de sauvegarde',
    )

    await page.getByRole('button', { name: 'Ajouter une règle' }).click()
    const reportRule = page.getByRole('dialog', { name: 'Nouvelle règle' })
    await reportRule.getByLabel('Nom', { exact: true }).fill('Envoi du rapport')
    await reportRule.getByLabel('Canal').selectOption({ label: 'Receveur rapport (Webhook)' })
    await reportRule.getByLabel('Événement').selectOption('weeklyReport')
    // The report covers the whole instance: no filter to choose.
    await expect(reportRule.getByText('Ce que la règle surveille')).toHaveCount(0)
    await reportRule.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByTestId('rule').filter({ hasText: 'Envoi du rapport' })).toContainText(
      'Rapport hebdomadaire',
    )

    // Five normal backups (20 MiB each) build the history, the sixth adds 15 times as much.
    const run = async (done: number) => {
      await page.getByRole('link', { name: 'Jobs', exact: true }).click()
      await page
        .getByTestId('job-card')
        .filter({ hasText: 'Rapport E2E' })
        .getByRole('button', { name: 'Exécuter maintenant le job Rapport E2E' })
        .click()
      await page.getByRole('link', { name: 'Exécutions' }).click()
      await expect(
        page.getByTestId('run-row').filter({ hasText: 'Rapport E2E' }).filter({ hasText: 'Réussie' }),
      ).toHaveCount(done, { timeout: 60_000 })
    }
    tools.setDuration(1)
    tools.missingRepository(true) // the first run creates the repository
    for (let done = 1; done <= 5; done++) await run(done)
    expect(
      receiver.received.filter((m) => (m.body as { event?: string } | null)?.event === 'anomaly'),
    ).toHaveLength(0)
    tools.setDataAdded(15 * 20 * 1024 * 1024)
    await run(6)
    await expect
      .poll(
        () =>
          receiver.received.filter((m) => (m.body as { event?: string } | null)?.event === 'anomaly').length,
        { timeout: 30_000 },
      )
      .toBe(1)
    const sent = receiver.received.find((m) => (m.body as { event?: string } | null)?.event === 'anomaly')
    expect(JSON.stringify(sent?.body)).toContain('Rapport E2E')

    // The anomaly, on the job and on the dashboard.
    await page.getByRole('link', { name: 'Jobs', exact: true }).click()
    await page.getByRole('link', { name: 'Rapport E2E', exact: true }).click()
    await page.getByRole('tab', { name: 'Anomalies' }).click()
    const anomaly = page.getByTestId('anomaly')
    await expect(anomaly).toHaveCount(1)
    await expect(anomaly).toContainText('Volume ajouté')
    await expect(anomaly).toContainText('300 Mo')
    await expect(anomaly).toContainText('20 Mo')
    await expect(anomaly).toContainText('15 fois l’habitude')
    await page.waitForTimeout(900)
    await shot('anomalies-1-job')

    await page.getByRole('link', { name: 'Tableau de bord' }).click()
    const dashboardAnomaly = page.getByTestId('dashboard-anomaly').filter({ hasText: 'Rapport E2E' })
    await expect(dashboardAnomaly).toContainText('300 Mo pour 20 Mo d’ordinaire')
    await dashboardAnomaly.scrollIntoViewIfNeeded()
    await page.waitForTimeout(900)
    await shot('anomalies-2-tableau-de-bord')

    // The report: its schedule and the anomaly factor, then a send right away.
    await page.getByRole('button', { name: 'Notifications', exact: true }).click()
    await page.getByRole('tab', { name: 'Rapport et anomalies' }).click()
    const nextBefore = await page.getByTestId('report-next').innerText()
    await page.getByLabel('Jour d’envoi').selectOption('friday')
    await page.getByLabel('Heure d’envoi').selectOption('18')
    await page.getByLabel('Facteur d’anomalie').fill('1')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByText('Saisissez un entier de 2 à 20.')).toBeVisible()
    await page.getByLabel('Facteur d’anomalie').fill('8')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByText('Réglages enregistrés. Rien n’est envoyé tout de suite.')).toBeVisible()
    await expect(page.getByLabel('Jour d’envoi')).toHaveValue('friday')
    // Friday 18:00 in Paris is never the Monday 08:00 of before (the display follows the browser's time zone).
    await expect(page.getByTestId('report-next')).not.toHaveText(nextBefore)
    await page.getByRole('button', { name: 'Envoyer le rapport maintenant' }).click()
    await expect(page.getByText(/^Rapport mis en file d’envoi/)).toBeVisible()
    await shot('rapport-1-reglages')
    await expect
      .poll(
        () =>
          receiver.received.filter((m) => (m.body as { event?: string } | null)?.event === 'weeklyReport')
            .length,
        { timeout: 30_000 },
      )
      .toBe(1)
    const report = (
      receiver.received.find((m) => (m.body as { event?: string } | null)?.event === 'weeklyReport')
        ?.body as {
        items: {
          report: { totals: { runsSucceeded: number; anomalies: number }; actions: { kind: string }[] }
        }[]
      }
    ).items[0]?.report
    expect(report?.totals.runsSucceeded).toBeGreaterThanOrEqual(6)
    expect(report?.totals.anomalies).toBeGreaterThanOrEqual(1)
    expect(report?.actions.map((a) => a.kind)).toContain('checkAnomaly')

    // Templates: the preview follows what is typed, an invalid template is refused in the server's words.
    await page.getByRole('tab', { name: 'Modèles' }).click()
    const entry = page.getByTestId('template-event').filter({ hasText: 'Anomalie de sauvegarde' })
    await entry.click()
    const templateEditor = page.getByTestId('template-editor')
    await expect(
      templateEditor.getByRole('heading', { name: 'Anomalie de sauvegarde', level: 2 }),
    ).toBeVisible()
    const frame = page.frameLocator('iframe[title="Aperçu de l’e-mail"]')
    await expect(frame.locator('body')).not.toContainText('{{')
    await templateEditor.getByLabel('Corps HTML').fill('<p>Alerte E2E {{ productName }} : {{ title }}</p>')
    await expect(frame.locator('body')).toContainText(`Alerte E2E ${productName} :`, { timeout: 15_000 })
    await expect(frame.locator('body')).not.toContainText('{{')
    await templateEditor.getByLabel('Texte brut').fill('{% bad %}')
    await expect(templateEditor.getByTestId('template-error-text')).toBeVisible({ timeout: 15_000 })
    await shot('rapport-2-modele-erreur')
    await templateEditor.getByLabel('Texte brut').fill('Alerte E2E : {{ title }}')
    await expect(templateEditor.getByTestId('template-error-text')).toHaveCount(0, { timeout: 15_000 })
    await page.waitForTimeout(600) // the preview of the corrected source
    await shot('rapport-3-modele-apercu')
    await templateEditor.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(templateEditor.getByText('Modèle enregistré.')).toBeVisible()
    await expect(entry).toContainText('Modifié')
    await expect(templateEditor.getByLabel('Corps HTML')).toHaveValue(/Alerte E2E/)

    // A reset gives the default template back.
    await templateEditor.getByRole('button', { name: 'Réinitialiser' }).click()
    await page
      .getByRole('dialog', { name: 'Réinitialiser le modèle' })
      .getByRole('button', { name: 'Réinitialiser' })
      .click()
    await expect(entry).not.toContainText('Modifié')
    await expect(templateEditor.getByLabel('Corps HTML')).not.toHaveValue(/Alerte E2E/)
    await expect(templateEditor.getByText('Modèle par défaut', { exact: true })).toBeVisible()

    // The messages of a chat channel have one text only.
    await page.getByLabel('Type de canal').selectOption('text')
    await expect(page.getByTestId('template-editor').getByLabel('Corps HTML')).toHaveCount(0)
    await expect(page.getByTestId('template-editor').getByLabel('Texte du message')).toBeVisible()
    await page.getByLabel('Type de canal').selectOption('email')

    // The send log names the report and the anomaly.
    await page.getByRole('tab', { name: 'Journal d’envoi' }).click()
    await expect(page.getByTestId('delivery').filter({ hasText: 'Rapport hebdomadaire' })).toBeVisible()
    await expect(page.getByTestId('delivery').filter({ hasText: 'Anomalie de sauvegarde' })).toBeVisible()

    // Dark theme, then a phone: nothing widens the page.
    await page.getByRole('tab', { name: 'Modèles' }).click()
    await page.getByRole('button', { name: 'Thème sombre' }).click()
    await page.waitForTimeout(900)
    await shot('rapport-4-modeles-sombre')
    await page.getByRole('button', { name: 'Thème clair' }).click()
    await page.setViewportSize({ width: 390, height: 844 })
    for (const tab of ['Modèles', 'Rapport et anomalies']) {
      await page.getByRole('tab', { name: tab }).click()
      await page.waitForTimeout(300)
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
      expect(overflow, `no horizontal scroll on ${tab}`).toBeLessThanOrEqual(0)
    }
    await page.getByRole('tab', { name: 'Modèles' }).click()
    await shot('rapport-5-modeles-mobile')
    await page.getByRole('link', { name: 'Tableau de bord' }).click()
    await expect(page.getByTestId('dashboard-anomaly').first()).toBeVisible()
    expect(
      await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth),
      'no horizontal scroll on the dashboard',
    ).toBeLessThanOrEqual(0)
    await page.waitForTimeout(900)
    await shot('anomalies-3-tableau-de-bord-mobile')
    await page.setViewportSize({ width: 1440, height: 900 })

    // Clean up: the rules, then the channel.
    await page.getByRole('button', { name: 'Notifications', exact: true }).click()
    await page.getByRole('tab', { name: 'Règles' }).click()
    for (const name of ['Anomalies E2E', 'Envoi du rapport']) {
      await page
        .getByTestId('rule')
        .filter({ hasText: name })
        .getByRole('button', { name: 'Supprimer' })
        .click()
      await page
        .getByRole('dialog', { name: 'Supprimer la règle' })
        .getByRole('button', { name: 'Supprimer' })
        .click()
      await expect(page.getByTestId('rule').filter({ hasText: name })).toHaveCount(0)
    }
  } catch (error) {
    if (agent !== undefined) console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    await receiver.close()
    agent?.cleanup()
  }

  // Every change was audited.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Modèle de notification modifié')
  await expect(table).toContainText('Modèle de notification réinitialisé')
  await expect(table).toContainText('Rapport hebdomadaire demandé')
})

test('job templates and configuration: a template refused then applied to a real agent, an encrypted export, the template deleted, then restored by the import', async ({
  page,
}) => {
  test.setTimeout(420_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  const exportPassphrase = 'e2e correct horse battery'
  await signIn(page)

  const tools = createFakeTools()
  let agent: RunningAgent | undefined
  try {
    // A real agent, named, and the destination of the jobs scenario.
    const root = createFixtures(1)
    await page.getByRole('link', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Ajouter un agent' }).click()
    const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
    await wizard.getByLabel('Libellé du jeton').fill('Modèles E2E')
    await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
    await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
    const text = await wizard.getByTestId('install-command').innerText()
    const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
    const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
    const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
    expect(token && fingerprint && server).toBeTruthy()
    agent = startAgent({
      serverUrl: server ?? '',
      caFingerprint: fingerprint ?? '',
      token: token ?? '',
      root,
      tools,
    })
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('button', { name: "Renommer l'agent" }).click()
    await page.getByLabel("Nom de l'agent").fill('poste-modeles')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByRole('heading', { name: 'poste-modeles' })).toBeVisible()

    // Settings > Administration leads to both screens.
    await page.getByRole('button', { name: 'Paramètres', exact: true }).click()
    await page.getByRole('link', { name: 'Modèles de jobs' }).click()
    await expect(page).toHaveURL(/\/admin\/templates$/)
    const cards = page.getByTestId('template')
    // The four built-in templates, translated, read-only: they are duplicated, never edited.
    await expect(cards.filter({ hasText: 'Volumes Docker' })).toHaveCount(1)
    await expect(cards.filter({ hasText: 'Bases du conteneur' })).toHaveCount(1)
    await expect(cards.filter({ hasText: 'Profil utilisateur Windows' })).toHaveCount(1)
    const etc = cards.filter({ hasText: 'Dossier /etc' })
    await expect(etc.getByText('Fourni')).toBeVisible()
    await expect(etc.getByRole('button', { name: 'Modifier' })).toHaveCount(0)
    await expect(etc.getByRole('button', { name: 'Supprimer' })).toHaveCount(0)
    await shot('templates-1-liste')

    // A template of our own, with a required parameter: a path not declared is refused before sending.
    await page.getByRole('button', { name: 'Nouveau modèle' }).click()
    const editor = page.getByRole('dialog', { name: 'Nouveau modèle' })
    await editor.getByLabel('Nom', { exact: true }).fill('Dossier E2E')
    await editor.getByLabel('Description').fill('Un dossier choisi à l’application')
    await editor.getByLabel(/^Chemins/).fill('{dir}')
    await editor.getByLabel(/^Exclusions/).fill('*.tmp')
    await editor.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(editor.getByText(/non déclarés : dir/)).toBeVisible()
    await editor.getByRole('button', { name: 'Ajouter un paramètre' }).click()
    await editor.getByTestId('parameter-row').getByLabel('Nom', { exact: true }).fill('dir')
    await shot('templates-2-editeur')
    await editor.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(editor).toHaveCount(0)
    const own = cards.filter({ hasText: 'Dossier E2E' })
    await expect(own).toHaveCount(1)
    await expect(own.getByRole('code').filter({ hasText: '{dir}' })).toBeVisible()

    // Applied outside the roots the agent declared: all or nothing, the refusal names the agent.
    await own.getByRole('button', { name: 'Appliquer' }).click()
    const apply = page.getByRole('dialog', { name: /Appliquer/ })
    await apply.getByRole('checkbox', { name: /poste-modeles/ }).check()
    await apply.getByLabel('Destination').selectOption({ label: 'Drive jobs' })
    await apply.getByLabel(/\{dir\}/).fill('/etc')
    await apply.getByRole('button', { name: 'Créer les jobs' }).click()
    await expect(apply.getByTestId('apply-refused')).toContainText('poste-modeles')
    await expect(apply.getByTestId('apply-refused')).toContainText('hors des racines autorisées')
    await shot('templates-3-refus')

    // Then inside them: one job, and the password of the repository created with it, shown once.
    await apply.getByLabel(/\{dir\}/).fill(`${root}/small`)
    await apply.getByLabel('Nom du job (facultatif)').fill('Dossier E2E poste')
    await apply.getByRole('button', { name: 'Créer les jobs' }).click()
    const result = page.getByRole('dialog', { name: '1 job créé' })
    await expect(result.getByTestId('created-jobs')).toContainText('Dossier E2E poste')
    await expect(result.getByTestId('repository-password')).not.toBeEmpty()
    await shot('templates-4-resultat')
    await result.getByRole('button', { name: 'J’ai conservé les mots de passe' }).click()
    await page.getByRole('link', { name: 'Jobs', exact: true }).click()
    await expect(page.getByText('Dossier E2E poste')).toBeVisible()

    // The jobs page offers the same templates.
    await page.getByRole('button', { name: 'Créer depuis un modèle' }).click()
    const picker = page.getByRole('dialog', { name: 'Créer des jobs depuis un modèle' })
    await expect(picker.getByTestId('template-choice')).toHaveCount(5)
    await picker.getByRole('button', { name: 'Annuler' }).click()

    // Export: two passphrases that differ, then without secrets, then with secrets (TOTP code).
    await page.goto('/admin/configuration')
    await expect(page.getByTestId('excluded-note')).toBeVisible()
    const exportCard = page.getByRole('heading', { name: 'Exporter' }).locator('xpath=ancestor::article')
    await exportCard.getByLabel('Phrase de passe', { exact: true }).fill(exportPassphrase)
    await exportCard.getByLabel('Confirmer la phrase de passe').fill('something else entirely')
    await exportCard.getByRole('button', { name: 'Exporter la configuration' }).click()
    await expect(exportCard.getByText('Les deux phrases de passe diffèrent.')).toBeVisible()
    await exportCard.getByLabel('Confirmer la phrase de passe').fill(exportPassphrase)

    const plainPath = test.info().outputPath('sans-secrets.bhcfg')
    const [plain] = await Promise.all([
      page.waitForEvent('download'),
      exportCard.getByRole('button', { name: 'Exporter la configuration' }).click(),
    ])
    expect(plain.suggestedFilename()).toMatch(/^configuration-\d{8}-\d{4}\.bhcfg$/)
    await plain.saveAs(plainPath)
    await expect(exportCard.getByText(/téléchargé/)).toBeVisible()

    await exportCard.getByLabel('Phrase de passe', { exact: true }).fill(exportPassphrase)
    await exportCard.getByLabel('Confirmer la phrase de passe').fill(exportPassphrase)
    await exportCard.getByRole('checkbox', { name: 'Inclure les secrets' }).check()
    await expect(exportCard.getByTestId('secrets-warning')).toBeVisible()
    await shot('configuration-1-export')
    await exportCard.getByLabel(/Code de l’application/).fill('000000')
    await exportCard.getByRole('button', { name: 'Exporter la configuration' }).click()
    await expect(exportCard.getByText('Code d’authentification incorrect.')).toBeVisible()
    await expect(exportCard.getByLabel(/Code de l’application/)).toHaveValue('')
    await exportCard.getByLabel(/Code de l’application/).fill(await freshTotpCode(account.sharedKey))
    const secretsPath = test.info().outputPath('avec-secrets.bhcfg')
    const [withSecrets] = await Promise.all([
      page.waitForEvent('download'),
      exportCard.getByRole('button', { name: 'Exporter la configuration' }).click(),
    ])
    await withSecrets.saveAs(secretsPath)
    // The file is encrypted: the clear text of a name is nowhere in it.
    expect(readFileSync(secretsPath).includes(Buffer.from('Dossier E2E'))).toBe(false)
    expect(readFileSync(secretsPath).subarray(0, 4).toString('latin1')).toBe('BHCF')

    // The template is deleted, then the import brings it back.
    await page.goto('/admin/templates')
    await cards.filter({ hasText: 'Dossier E2E' }).getByRole('button', { name: 'Supprimer' }).click()
    await page
      .getByRole('dialog', { name: /Supprimer le modèle/ })
      .getByRole('button', { name: 'Supprimer' })
      .click()
    await expect(cards.filter({ hasText: 'Dossier E2E' })).toHaveCount(0)

    await page.goto('/admin/configuration')
    const importCard = page.getByRole('heading', { name: 'Importer' }).locator('xpath=ancestor::article')
    await importCard.getByLabel(/Fichier de configuration/).setInputFiles(secretsPath)
    await importCard.getByLabel('Phrase de passe', { exact: true }).fill('not the right passphrase')
    await importCard.getByRole('button', { name: 'Analyser le fichier' }).click()
    // A wrong passphrase and an altered file cannot be told apart.
    await expect(importCard.getByText('Phrase de passe incorrecte, ou fichier altéré.')).toBeVisible()

    await importCard.getByLabel('Phrase de passe', { exact: true }).fill(exportPassphrase)
    await importCard.getByRole('button', { name: 'Analyser le fichier' }).click()
    const preview = page.getByTestId('import-preview')
    await expect(preview).toBeVisible()
    const added = preview.getByTestId('import-items').getByRole('row').filter({ hasText: 'Dossier E2E' })
    await expect(added).toContainText('Ajout')
    await expect(added).toContainText('Modèle de job')
    await expect(preview.getByTestId('count-conflicts')).toHaveText('0')
    await expect(preview.getByTestId('agent-resolution').first()).toContainText('Même identifiant')
    await shot('configuration-2-apercu')

    // The code is asked again for the import itself.
    await preview.getByRole('button', { name: 'Importer la configuration' }).click()
    await expect(preview.getByText(/Saisissez le code à 6 chiffres/)).toBeVisible()
    await preview.getByLabel(/Code de l’application/).fill(await freshTotpCode(account.sharedKey))
    await preview.getByRole('button', { name: 'Importer la configuration' }).click()
    await expect(page.getByTestId('import-done')).toBeVisible()
    await shot('configuration-3-importe')

    await page.goto('/admin/templates')
    await expect(cards.filter({ hasText: 'Dossier E2E' })).toHaveCount(1)
    // The jobs are those of before: the import added nothing else.
    await page.getByRole('link', { name: 'Jobs', exact: true }).click()
    await expect(page.getByText('Dossier E2E poste')).toHaveCount(1)
  } catch (error) {
    if (agent !== undefined) console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    agent?.cleanup()
  }

  // Every step was audited, with counts only.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Modèle de job créé')
  await expect(table).toContainText('Modèle de job appliqué')
  await expect(table).toContainText('Modèle de job supprimé')
  await expect(table).toContainText('Configuration exportée')
  await expect(table).toContainText("Aperçu d'import de configuration")
  await expect(table).toContainText('Configuration importée')
  await expect(table).not.toContainText(exportPassphrase)
})

test('agent updates: a package uploaded, a rollout to a real agent that refuses it (no key in this build), the history, the cancel', async ({
  page,
}) => {
  test.setTimeout(420_000)
  const shot = async (name: string) => {
    if (process.env.E2E_SHOTS) await page.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  await signIn(page)

  const tools = createFakeTools()
  let agent: RunningAgent | undefined
  try {
    const root = createFixtures(1)
    await page.getByRole('link', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Ajouter un agent' }).click()
    const wizard = page.getByRole('dialog', { name: 'Ajouter un agent' })
    await wizard.getByLabel('Libellé du jeton').fill('Mises à jour E2E')
    await wizard.getByLabel('Dossiers à sauvegarder').fill(root)
    await wizard.getByRole('button', { name: 'Générer le jeton' }).click()
    const text = await wizard.getByTestId('install-command').innerText()
    const token = /printf '%s' '([^']+)'/.exec(text)?.[1]
    const fingerprint = /--ca-fingerprint '?([0-9A-F:]{95})/i.exec(text)?.[1]
    const server = /--server (https:\/\/[^\s]+)/.exec(text)?.[1]
    expect(token && fingerprint && server).toBeTruthy()
    agent = startAgent({
      serverUrl: server ?? '',
      caFingerprint: fingerprint ?? '',
      token: token ?? '',
      root,
      tools,
    })
    await expect(wizard.getByText('En ligne', { exact: false }).first()).toBeVisible({ timeout: 60_000 })
    await wizard.getByRole('link', { name: "Voir l'agent" }).click()
    await page.getByRole('button', { name: "Renommer l'agent" }).click()
    await page.getByLabel("Nom de l'agent").fill('poste-maj')
    await page.getByRole('button', { name: 'Enregistrer' }).click()
    await expect(page.getByRole('heading', { name: 'poste-maj' })).toBeVisible()

    // Packages: the form of the signature is checked by the server, the signature itself by each agent.
    await page.getByRole('button', { name: 'Paramètres', exact: true }).click()
    await page.getByRole('link', { name: 'Mises à jour des agents' }).click()
    await expect(page).toHaveURL(/\/admin\/updates/)
    await expect(page.getByText(/Aucun déploiement/)).toBeVisible()
    await page.getByRole('tab', { name: 'Paquets' }).click()
    const binary = test.info().outputPath('agent-package.bin')
    writeFileSync(binary, 'not a real agent, the agent refuses it before reading it')
    const badSignature = test.info().outputPath('bad.minisig')
    writeFileSync(badSignature, 'not a signature')
    const goodSignature = test.info().outputPath('agent-package.minisig')
    writeFileSync(
      goodSignature,
      'untrusted comment: signature from minisign secret key\nRUQAAAAAAAAAAA==\ntrusted comment: product=backuphub-agent version=99.0.0 rid=linux-x64\nAAAAAAAAAA==\n',
    )
    await page.getByLabel('Paquet', { exact: true }).setInputFiles(binary)
    await page.getByLabel('Signature (.minisig)').setInputFiles(badSignature)
    await page.getByRole('button', { name: 'Envoyer', exact: true }).click()
    await expect(page.getByText(/pas une signature minisign/)).toBeVisible()
    await page.getByLabel('Signature (.minisig)').setInputFiles(goodSignature)
    await page.getByRole('button', { name: 'Envoyer', exact: true }).click()
    await expect(
      page.getByText('Paquet 99.0.0 (linux-x64) envoyé.').or(page.getByText(/99\.0\.0.*envoyé/)),
    ).toBeVisible()
    await expect(page.getByRole('row').filter({ hasText: '99.0.0' })).toBeVisible()
    await shot('updates-1-paquets')

    // A rollout: the code is asked, a wrong one is refused and cleared.
    await page.getByRole('tab', { name: 'Déploiements' }).click()
    await page.getByRole('button', { name: 'Nouveau déploiement' }).click()
    const dialog = page.getByRole('dialog', { name: 'Déployer une mise à jour' })
    await dialog.getByLabel('Paquet', { exact: true }).selectOption({ label: '99.0.0 · linux-x64' })
    await dialog.getByRole('checkbox', { name: /poste-maj/ }).check()
    await shot('updates-2-dialogue')
    await dialog.getByLabel(/Code de l’application/).fill('000000')
    await dialog.getByRole('button', { name: 'Lancer le déploiement' }).click()
    await expect(dialog.getByText('Code incorrect.')).toBeVisible()
    await expect(dialog.getByLabel(/Code de l’application/)).toHaveValue('')
    await dialog.getByLabel(/Code de l’application/).fill(await freshTotpCode(account.sharedKey))
    await dialog.getByRole('button', { name: 'Lancer le déploiement' }).click()
    await expect(dialog).toHaveCount(0)

    // The agent has no trusted key in this build: it refuses, the rollout stops.
    const card = page.getByTestId('rollout-card').first()
    await expect(card.getByText('Arrêté', { exact: true })).toBeVisible({ timeout: 60_000 })
    await expect(card.getByText(/n’embarque aucune clé de confiance/).first()).toBeVisible()
    await shot('updates-3-deploiement-arrete')

    await page.getByRole('tab', { name: 'Historique' }).click()
    await expect(
      page.getByRole('row').filter({ hasText: 'poste-maj' }).filter({ hasText: 'Refusé' }),
    ).toBeVisible()
    await shot('updates-4-historique')

    // A package in use by no running rollout can be deleted.
    await page.getByRole('tab', { name: 'Paquets' }).click()
    await page
      .getByRole('row')
      .filter({ hasText: '99.0.0' })
      .getByRole('button', { name: 'Supprimer' })
      .click()
    await page
      .getByRole('dialog', { name: /Supprimer le paquet/ })
      .getByRole('button', { name: 'Supprimer' })
      .click()
    await expect(page.getByRole('row').filter({ hasText: '99.0.0' })).toHaveCount(0)
  } catch (error) {
    if (agent !== undefined) console.log(`--- agent log ---\n${agent.log().slice(-4000)}`)
    throw error
  } finally {
    agent?.cleanup()
  }
})

test('users: a viewer invited by link chooses a password and enrols TOTP, reads without changing, then is disabled and loses the session', async ({
  page,
  browser,
  baseURL,
}) => {
  const shot = async (target: Page, name: string) => {
    if (process.env.E2E_SHOTS) await target.screenshot({ path: join(process.env.E2E_SHOTS, `${name}.png`) })
  }
  const viewerName = 'e2e-lecteur'
  const viewerPassword = 'E2e lecteur phrase longue'

  await signIn(page)
  await page.goto('/settings')
  await page.getByRole('link', { name: 'Utilisateurs et rôles' }).click()
  await expect(page.getByRole('heading', { name: 'Utilisateurs' })).toBeVisible()
  const self = page.getByRole('list', { name: 'Comptes' }).getByRole('listitem').filter({ hasText: userName })
  await expect(self.getByText('(vous)')).toBeVisible()
  await expect(self.getByRole('button')).toHaveCount(0)

  // Invitation: a wrong code is refused, the right one gives the link, shown once.
  await page.getByRole('button', { name: 'Inviter un utilisateur' }).click()
  const invite = page.getByRole('dialog', { name: 'Inviter un utilisateur' })
  await invite.getByLabel('Identifiant de connexion').fill(viewerName)
  await invite.getByLabel('Nom affiché (facultatif)').fill('Camille Lecteur')
  await invite.getByLabel(/Code de l’application/).fill('000000')
  await invite.getByRole('button', { name: 'Créer le lien d’activation' }).click()
  await expect(invite.getByText(/Code incorrect/)).toBeVisible()
  await invite.getByLabel(/Code de l’application/).fill(await freshTotpCode(account.sharedKey))
  await shot(page, 'users-1-invitation')
  await invite.getByRole('button', { name: 'Créer le lien d’activation' }).click()
  const linkDialog = page.getByRole('dialog', { name: /Lien d’activation de Camille Lecteur/ })
  const link = await linkDialog.getByTestId('activation-link').innerText()
  expect(link).toMatch(/\/activate#[A-Za-z0-9_-]{40,}$/)
  await shot(page, 'users-2-lien')
  await linkDialog.getByRole('button', { name: 'Terminé' }).click()
  const row = page
    .getByRole('list', { name: 'Comptes' })
    .getByRole('listitem')
    .filter({ hasText: viewerName })
  await expect(row.getByText('En attente d’activation')).toBeVisible()
  await shot(page, 'users-3-liste')

  // The invited person, in another browser: the link, a password, then the mandatory TOTP enrolment.
  const context = await browser.newContext({
    baseURL: baseURL ?? '',
    ignoreHTTPSErrors: true,
    locale: 'fr-FR',
  })
  const viewer = await context.newPage()
  try {
    await viewer.goto(link.replace(/^https?:\/\/[^/]+/, ''))
    await expect(viewer.getByText(/Bienvenue Camille Lecteur/)).toBeVisible()
    await viewer.getByLabel('Mot de passe', { exact: true }).fill(viewerPassword)
    await viewer.getByLabel('Confirmer le mot de passe').fill(viewerPassword)
    await shot(viewer, 'users-4-activation')
    await viewer.getByRole('button', { name: 'Choisir ce mot de passe' }).click()
    await expect(viewer).toHaveURL(/\/enroll$/)
    const viewerKey = (await viewer.getByTestId('shared-key').innerText()).replace(/\s+/g, '')
    await viewer.getByLabel('Code à 6 chiffres').fill(await freshTotpCode(viewerKey))
    await viewer.getByRole('button', { name: 'Activer' }).click()
    await viewer.getByRole('checkbox').check()
    await viewer.getByRole('button', { name: 'Continuer' }).click()

    // Read only: the pages open, no administration and no change.
    await viewer.goto('/agents')
    await expect(viewer.getByRole('heading', { name: 'Agents', exact: true })).toBeVisible()
    await expect(viewer.getByRole('button', { name: 'Ajouter un agent' })).toHaveCount(0)
    await viewer.goto('/settings')
    await expect(viewer.getByRole('link', { name: 'Utilisateurs et rôles' })).toHaveCount(0)

    // The link is spent.
    const spent = await context.newPage()
    await spent.goto(link.replace(/^https?:\/\/[^/]+/, ''))
    await expect(spent.getByText(/invalide, déjà utilisé ou expiré/)).toBeVisible()
    await spent.close()

    // The administrator disables the account: the open session falls at its next request.
    await page.reload()
    await expect(row.getByText('Actif')).toBeVisible()
    await row.getByRole('button', { name: 'Désactiver' }).click()
    const disable = page.getByRole('dialog', { name: 'Désactiver Camille Lecteur' })
    await disable.getByLabel(/Code de l’application/).fill(await freshTotpCode(account.sharedKey))
    await shot(page, 'users-5-desactivation')
    await disable.getByRole('button', { name: 'Désactiver le compte' }).click()
    await expect(row.getByText('Désactivé')).toBeVisible()
    await shot(page, 'users-6-desactive')

    await viewer.goto('/agents')
    await expect(viewer).toHaveURL(/\/login/)
    await viewer.getByLabel('Identifiant').fill(viewerName)
    await viewer.getByLabel('Mot de passe').fill(viewerPassword)
    await viewer.getByRole('button', { name: 'Se connecter' }).click()
    await expect(viewer.getByRole('alert')).toContainText('Ce compte est désactivé.')
    await shot(viewer, 'users-7-connexion-refusee')
  } finally {
    await context.close()
  }

  // Everything was audited, never the link.
  await page.getByRole('link', { name: 'Audit' }).click()
  const table = page.getByRole('table')
  await expect(table).toContainText('Compte invité')
  await expect(table).toContainText('Compte activé')
  await expect(table).toContainText('Compte désactivé')
  await expect(page.locator('body')).not.toContainText(link.split('#')[1] ?? 'unreachable')
})
