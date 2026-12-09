import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import i18n from '@/i18n'
import { renderWithProviders } from '@/test/render'
import { SelectionPanel } from './SelectionPanel'
import type { SelectedItem } from './selection'

const items: SelectedItem[] = [
  { path: '/srv/data', name: 'data', type: 'directory' },
  { path: '/srv/a.txt', name: 'a.txt', type: 'file' },
]

describe('SelectionPanel (alone, without any agent or API)', () => {
  beforeEach(async () => {
    await i18n.changeLanguage('fr')
  })

  it('explains how to start when nothing is selected', () => {
    renderWithProviders(<SelectionPanel items={[]} onRemove={vi.fn()} onClear={vi.fn()} />)

    expect(screen.getByRole('heading', { name: 'Sélection' })).toBeInTheDocument()
    expect(screen.getByText(/Cochez des dossiers ou des fichiers/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Tout désélectionner' })).not.toBeInTheDocument()
  })

  it('lists the items, drops one or all, and hosts the actions of its owner', async () => {
    const user = userEvent.setup()
    const onRemove = vi.fn()
    const onClear = vi.fn()
    renderWithProviders(
      <SelectionPanel
        items={items}
        onRemove={onRemove}
        onClear={onClear}
        actions={<button>Créer un job</button>}
      />,
    )

    expect(screen.getByText('2 éléments sélectionnés')).toBeInTheDocument()
    expect(screen.getByText('/srv/data')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Créer un job' })).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Retirer /srv/a.txt de la sélection' }))
    expect(onRemove).toHaveBeenCalledWith('/srv/a.txt')
    await user.click(screen.getByRole('button', { name: 'Tout désélectionner' }))
    expect(onClear).toHaveBeenCalledOnce()
  })

  it('speaks English too', async () => {
    // A saved choice of language wins over the brand's default language.
    window.localStorage.setItem('bh-locale', 'en')
    await i18n.changeLanguage('en')
    renderWithProviders(<SelectionPanel items={items.slice(0, 1)} onRemove={vi.fn()} onClear={vi.fn()} />)

    expect(screen.getByText('1 item selected')).toBeInTheDocument()
    window.localStorage.removeItem('bh-locale')
    await i18n.changeLanguage('fr')
  })
})
