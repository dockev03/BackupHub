import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { at } from '@/test/at'
import { detail, installAgentsApi, job, newServer, summary, type FakeAgentsServer } from '@/test/agentsServer'
import { FakeEventSource } from '@/test/fakeEventSource'
import { channel, notificationSettings, rule, template } from '@/test/notificationsServer'
import { renderApp, type RecordedCall } from '@/test/renderApp'

describe('Notification templates, weekly report and anomaly factor (W03, F33, F35)', () => {
  let server: FakeAgentsServer
  let calls: RecordedCall[]

  beforeEach(async () => {
    await i18n.changeLanguage('fr')
    vi.stubGlobal('EventSource', FakeEventSource)
    server = newServer({
      agents: [detail(summary('a1', 'web-01'))],
      jobs: [job('j1', 'Documents')],
      channels: [channel('c1', { name: 'Équipe', type: 'webhook' })],
      templates: [
        template('runFailed'),
        template('runFailed', { kind: 'text' }),
        template('runFailed', { locale: 'en' }),
        template('weeklyReport', { customized: true, updatedAt: '2026-12-12T09:00:00Z' }),
      ],
      settings: notificationSettings(),
    })
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    window.localStorage.removeItem('bh-locale')
  })

  function open(path = '/notifications') {
    calls = installAgentsApi(server)
    const user = userEvent.setup()
    renderApp(path)
    return user
  }

  /** The writes of the user: the live preview is a POST too, but it saves nothing. */
  const writes = () =>
    calls.filter(
      (c) =>
        c.method !== 'GET' &&
        c.url.startsWith('/api/v1/notifications') &&
        c.url !== '/api/v1/notifications/templates/preview',
    )

  async function openTab(user: ReturnType<typeof userEvent.setup>, name: string) {
    await user.click(await screen.findByRole('tab', { name }))
  }

  describe('templates', () => {
    it('lists the events of the language and kind, marks the modified ones, and previews on sample data', async () => {
      const user = open()
      await openTab(user, 'Modèles')
      const events = await screen.findAllByTestId('template-event')
      expect(events).toHaveLength(2)
      expect(within(at(events, 1)).getByText('Modifié')).toBeInTheDocument()
      expect(within(at(events, 0)).queryByText('Modifié')).not.toBeInTheDocument()

      // The editor of the first event, with its variables and the preview of the server.
      const editor = await screen.findByTestId('template-editor')
      expect(within(editor).getByLabelText('Objet')).toHaveValue('{{ subject }}')
      expect(within(editor).getByLabelText('Corps HTML')).toHaveValue('<p>{{ title }}</p>')
      expect(await screen.findByTestId('template-preview')).toBeInTheDocument()
      const frame = await screen.findByTitle('Aperçu de l’e-mail')
      expect(frame).toHaveAttribute('sandbox', '')
      expect(frame).toHaveAttribute('srcdoc', '<p>{{ title }}</p>')
    })

    it('inserts a variable at the cursor, saves only the typed source, then says it is saved', async () => {
      const user = open()
      await openTab(user, 'Modèles')
      const html = await screen.findByLabelText('Corps HTML')
      await user.click(html)
      await user.type(html, '{End}')
      await user.click(screen.getByRole('button', { name: 'productName' }))
      expect(html).toHaveValue('<p>{{ title }}</p>{{ productName }}')

      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Modèle enregistré.')).toBeInTheDocument()
      expect(writes()).toEqual([
        expect.objectContaining({
          method: 'PUT',
          url: '/api/v1/notifications/templates/runFailed/fr/email',
          body: {
            subject: '{{ subject }}',
            html: '<p>{{ title }}</p>{{ productName }}',
            text: '{{ title }}',
          },
        }),
      ])
      await waitFor(() => {
        expect(
          within(at(screen.getAllByTestId('template-event'), 0)).getByText('Modifié'),
        ).toBeInTheDocument()
      })
    })

    it('shows the error of the server under the field, in its words, and keeps what was typed', async () => {
      const user = open()
      await openTab(user, 'Modèles')
      await user.selectOptions(await screen.findByLabelText('Type de canal'), 'text')
      const text = await screen.findByLabelText('Texte du message')
      await user.clear(text)
      await user.click(text)
      await user.paste('{% bad %}')
      expect(await screen.findByTestId('template-error-text')).toHaveTextContent('Unknown tag "bad"')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(writes()).toHaveLength(1)
      })
      expect(screen.getByLabelText('Texte du message')).toHaveValue('{% bad %}')
      expect(screen.queryByText('Modèle enregistré.')).not.toBeInTheDocument()
    })

    it('resets a modified template after a confirmation, and refuses nothing for a default one', async () => {
      const user = open()
      await openTab(user, 'Modèles')
      const events = await screen.findAllByTestId('template-event')
      expect(await screen.findByRole('button', { name: 'Réinitialiser' })).toBeDisabled()

      await user.click(at(events, 1))
      const reset = await screen.findByRole('button', { name: 'Réinitialiser' })
      await waitFor(() => {
        expect(reset).toBeEnabled()
      })
      await user.click(reset)
      const dialog = await screen.findByRole('dialog', { name: 'Réinitialiser le modèle' })
      await user.click(within(dialog).getByRole('button', { name: 'Réinitialiser' }))
      await waitFor(() => {
        expect(writes()).toEqual([
          expect.objectContaining({
            method: 'DELETE',
            url: '/api/v1/notifications/templates/weeklyReport/fr/email',
          }),
        ])
      })
      await waitFor(() => {
        expect(screen.queryByText('Modifié')).not.toBeInTheDocument()
      })
    })

    it('copies the default template into the editor without saving it', async () => {
      server.templates = [
        template('runFailed', {
          customized: true,
          updatedAt: '2026-12-12T09:00:00Z',
          source: { subject: 'Mon objet', html: '<b>x</b>', text: 'x' },
        }),
      ]
      const user = open()
      await openTab(user, 'Modèles')
      expect(await screen.findByLabelText('Objet')).toHaveValue('Mon objet')
      await user.click(screen.getByRole('button', { name: 'Recopier le modèle par défaut' }))
      expect(screen.getByLabelText('Objet')).toHaveValue('{{ subject }}')
      expect(writes()).toHaveLength(0)
    })
  })

  describe('weekly report', () => {
    it('shows the schedule and saves only a valid change, without sending anything', async () => {
      const user = open()
      await openTab(user, 'Rapport et anomalies')
      expect(await screen.findByLabelText('Jour d’envoi')).toHaveValue('monday')
      expect(screen.getByLabelText('Heure d’envoi')).toHaveValue('8')
      expect(screen.getByLabelText('Fuseau horaire')).toHaveValue('Europe/Paris')
      expect(screen.getByTestId('report-last')).toHaveTextContent('Jamais envoyé')
      expect(screen.getByRole('button', { name: 'Enregistrer' })).toBeDisabled()

      await user.selectOptions(screen.getByLabelText('Jour d’envoi'), 'friday')
      const factor = screen.getByLabelText('Facteur d’anomalie')
      await user.clear(factor)
      await user.type(factor, '1')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(await screen.findByText('Saisissez un entier de 2 à 20.')).toBeInTheDocument()
      expect(writes()).toHaveLength(0)

      await user.clear(factor)
      await user.type(factor, '8')
      await user.click(screen.getByRole('button', { name: 'Enregistrer' }))
      expect(
        await screen.findByText('Réglages enregistrés. Rien n’est envoyé tout de suite.'),
      ).toBeInTheDocument()
      expect(writes()).toEqual([
        expect.objectContaining({
          method: 'PUT',
          url: '/api/v1/notifications/settings',
          body: { reportDay: 'friday', reportHour: 8, reportTimeZone: 'Europe/Paris', anomalyFactor: 8 },
        }),
      ])
    })

    it('sends the report now, then explains a missing rule and leads to the rules', async () => {
      const user = open()
      await openTab(user, 'Rapport et anomalies')
      await user.click(await screen.findByRole('button', { name: 'Envoyer le rapport maintenant' }))
      expect(await screen.findByText('Rapport mis en file d’envoi (1 notification).')).toBeInTheDocument()

      server.reportRules = 0
      await user.click(screen.getByRole('button', { name: 'Envoyer le rapport maintenant' }))
      expect(await screen.findByText(/Aucune règle « Rapport hebdomadaire » active/)).toBeInTheDocument()
      await user.click(screen.getByRole('button', { name: 'Voir les règles' }))
      expect(await screen.findByRole('tab', { name: 'Règles', selected: true })).toBeInTheDocument()
    })
  })

  describe('rules for the report and the anomalies', () => {
    it('offers both events, and the weekly report has no filter', async () => {
      server.rules = [rule('r1', 'c1')]
      const user = open()
      await openTab(user, 'Règles')
      await user.click(await screen.findByRole('button', { name: 'Ajouter une règle' }))
      const dialog = await screen.findByRole('dialog')
      const event = within(dialog).getByLabelText('Événement')
      expect(within(event).getByRole('option', { name: 'Anomalie de sauvegarde' })).toBeInTheDocument()
      expect(within(dialog).getByText('Ce que la règle surveille')).toBeInTheDocument()

      await user.selectOptions(event, 'weeklyReport')
      expect(within(dialog).queryByText('Ce que la règle surveille')).not.toBeInTheDocument()
      expect(within(dialog).getByText(/aucun filtre à choisir/)).toBeInTheDocument()

      await user.type(within(dialog).getByLabelText('Nom'), 'Rapport du lundi')
      await user.selectOptions(within(dialog).getByLabelText('Canal'), 'c1')
      await user.click(within(dialog).getByRole('button', { name: 'Enregistrer' }))
      await waitFor(() => {
        expect(writes()).toHaveLength(1)
      })
      expect(writes()[0]).toMatchObject({
        method: 'POST',
        body: { event: 'weeklyReport', filter: { agentIds: [], groupIds: [], jobIds: [] } },
      })
    })
  })
})
