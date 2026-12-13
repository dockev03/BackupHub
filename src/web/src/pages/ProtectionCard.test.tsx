import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { installAgentsApi, newServer, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { protectionOf } from '@/test/maintenanceServer'
import { renderApp, type RecordedCall } from '@/test/renderApp'

describe('Settings: deletion protection (F26, S15)', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  function open() {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp('/settings')
    return user
  }
  const card = async () =>
    within(await screen.findByRole('form', { name: 'Protection contre la suppression' }))

  it('says that Google Drive is not immutable and shows the effective values', async () => {
    server.protection = protectionOf(14, null)
    open()
    const form = await card()
    expect(form.getByTestId('drive-warning')).toHaveTextContent('Google Drive n’est pas un stockage immuable')
    expect(form.getByLabelText('Âge minimal d’un snapshot (jours)')).toHaveValue(14)
    expect(form.getByLabelText('Délai de grâce d’une suppression (heures)')).toHaveValue(24)
  })

  it('asks for the code, which is cleared after a refusal', async () => {
    const user = open()
    const form = await card()
    await user.click(form.getByRole('button', { name: 'Enregistrer' }))
    expect(
      await form.findByText('Saisissez le code à 6 chiffres de votre application d’authentification.'),
    ).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'PUT')).toBe(false)

    await user.type(form.getByLabelText('Code de l’application d’authentification'), '000000')
    await user.click(form.getByRole('button', { name: 'Enregistrer' }))
    expect(await form.findByText(/Code incorrect/)).toBeInTheDocument()
    expect(form.getByLabelText('Code de l’application d’authentification')).toHaveValue('')
  })

  it('warns before the code when a value goes under its default, and saves with the code', async () => {
    const user = open()
    const form = await card()
    expect(form.queryByTestId('unlock-warning')).not.toBeInTheDocument()
    const age = form.getByLabelText('Âge minimal d’un snapshot (jours)')
    await user.clear(age)
    await user.type(age, '3')
    expect(form.getByTestId('unlock-warning')).toHaveTextContent('déverrouillage')
    await user.type(form.getByLabelText('Code de l’application d’authentification'), '123456')
    await user.click(form.getByRole('button', { name: 'Enregistrer' }))
    expect(await form.findByText('Protection enregistrée.')).toBeInTheDocument()
    expect(calls.find((c) => c.method === 'PUT')?.body).toEqual({
      minimumRetentionDays: 3,
      deletionGraceHours: 24,
      code: '123456',
    })
  })

  it('refuses values out of range before the API', async () => {
    const user = open()
    const form = await card()
    const grace = form.getByLabelText('Délai de grâce d’une suppression (heures)')
    await user.clear(grace)
    await user.type(grace, '900')
    await user.type(form.getByLabelText('Code de l’application d’authentification'), '123456')
    await user.click(form.getByRole('button', { name: 'Enregistrer' }))
    expect(await form.findByText('Saisissez un nombre entier d’heures entre 1 et 720.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'PUT')).toBe(false)
  })

  it('restores the defaults with the code', async () => {
    server.protection = protectionOf(30, 72)
    const user = open()
    const form = await card()
    await user.type(form.getByLabelText('Code de l’application d’authentification'), '123456')
    await user.click(form.getByRole('button', { name: 'Rétablir les défauts' }))
    expect(await form.findByText('Protection enregistrée.')).toBeInTheDocument()
    expect(calls.find((c) => c.method === 'PUT')?.body).toEqual({
      minimumRetentionDays: null,
      deletionGraceHours: null,
      code: '123456',
    })
    expect(form.getByLabelText('Âge minimal d’un snapshot (jours)')).toHaveValue(7)
  })

  it('is read-only for a viewer', async () => {
    server.role = 'Viewer'
    open()
    const form = await card()
    expect(form.getByLabelText('Âge minimal d’un snapshot (jours)')).toBeDisabled()
    expect(form.queryByRole('button', { name: 'Enregistrer' })).not.toBeInTheDocument()
  })
})
