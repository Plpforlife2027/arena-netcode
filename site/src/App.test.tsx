import { render, screen, within } from '@testing-library/react'
import { act } from 'react'
import { describe, expect, it, vi } from 'vitest'
import App from './App'

const ago = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()

/** A pretend web service: answers by path, 404 for anything else. */
function fakeService(answers: Record<string, unknown>) {
  const fetch = vi.fn(async (url: string) => {
    const path = url.replace('http://localhost:5080', '')
    return path in answers
      ? new Response(JSON.stringify(answers[path]), { headers: { 'Content-Type': 'application/json' } })
      : new Response('', { status: 404 })
  })
  vi.stubGlobal('fetch', fetch)
  return fetch
}

const match = {
  id: 'm1',
  startedAtUtc: ago(8),
  endedAtUtc: ago(5),
  guestCount: 1,
  players: [
    { accountId: 1, username: 'Benny', kills: 9, deaths: 2, leftEarly: false, ratingAfter: 1016, ratingChange: 16 },
    { accountId: 2, username: 'Ana', kills: 2, deaths: 9, leftEarly: true, ratingAfter: 984, ratingChange: -16 },
  ],
}

function goTo(hash: string) {
  act(() => {
    window.location.hash = hash
    window.dispatchEvent(new HashChangeEvent('hashchange'))
  })
}

describe('the stats site', () => {
  it('shows the leaderboard and the game servers', async () => {
    fakeService({
      '/leaderboard?limit=50': [
        { rank: 1, username: 'Benny', rating: 1016, matchesPlayed: 1, kills: 9, deaths: 2 },
        { rank: 2, username: 'Ana', rating: 984, matchesPlayed: 1, kills: 2, deaths: 9 },
      ],
      '/servers': [{ name: 'Arena-1', address: '127.0.0.1', port: 9050, players: 3, maxPlayers: 4, phase: 'Playing' }],
    })
    render(<App />)

    const rows = await screen.findAllByRole('row')
    expect(within(rows[1]).getByRole('link', { name: 'Benny' })).toHaveAttribute('href', '#/players/Benny')
    expect(within(rows[1]).getByText('1016')).toBeInTheDocument()
    expect(within(rows[1]).getByText('4.50')).toBeInTheDocument() // K/D
    expect(await screen.findByText('Arena-1')).toBeInTheDocument()
    expect(screen.getByText('3/4 players')).toBeInTheDocument()
  })

  it('says so when nobody has played yet', async () => {
    fakeService({ '/leaderboard?limit=50': [], '/servers': [] })
    render(<App />)
    expect(await screen.findByText(/Nobody has played a match yet/)).toBeInTheDocument()
    expect(await screen.findByText('No game servers are checked in.')).toBeInTheDocument()
  })

  it('explains when the web service is down', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('Failed to fetch') }))
    render(<App />)
    expect((await screen.findAllByText(/Can't reach the game's web service/)).length).toBeGreaterThan(0)
  })

  it("shows a player's rating, totals and matches", async () => {
    fakeService({
      '/accounts/Ana': { id: 2, username: 'Ana', createdAtUtc: ago(60), matchesPlayed: 1, kills: 2, deaths: 9, rating: 984 },
      '/accounts/Ana/matches?limit=20': [
        { matchId: 'm1', endedAtUtc: ago(5), kills: 2, deaths: 9, leftEarly: true, ratingAfter: 984, ratingChange: -16 },
      ],
    })
    window.location.hash = '#/players/Ana'
    render(<App />)

    expect(await screen.findByRole('heading', { name: 'Ana' })).toBeInTheDocument()
    expect(screen.getByText('984', { selector: '.card-value' })).toBeInTheDocument()
    expect(await screen.findByRole('link', { name: '5 min ago' })).toHaveAttribute('href', '#/matches/m1')
    expect(screen.getByText('left early')).toBeInTheDocument()
    expect(screen.getByText('−16')).toHaveClass('change', 'down')
  })

  it('says when a player does not exist', async () => {
    fakeService({})
    window.location.hash = '#/players/Nobody'
    render(<App />)
    expect(await screen.findByText("There's no player called Nobody.")).toBeInTheDocument()
  })

  it('shows a match, best first, with rating changes', async () => {
    fakeService({ '/matches/m1': match })
    window.location.hash = '#/matches/m1'
    render(<App />)

    expect(await screen.findByText(/lasted 3:00 · 1 guest also played/)).toBeInTheDocument()
    const rows = screen.getAllByRole('row')
    expect(within(rows[1]).getByText('Benny')).toBeInTheDocument()
    expect(within(rows[1]).getByText('+16')).toHaveClass('up')
    expect(within(rows[2]).getByText('left early')).toBeInTheDocument()
  })

  it('moves between pages with the links, and back', async () => {
    fakeService({
      '/leaderboard?limit=50': [],
      '/servers': [],
      '/matches?limit=20': [match],
      '/matches/m1': match,
    })
    render(<App />)
    await screen.findByRole('heading', { name: 'Leaderboard' })

    goTo('#/matches')
    expect(await screen.findByText('Benny (9 kills)')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Matches' })).toHaveAttribute('aria-current', 'page')

    goTo('#/matches/m1')
    expect(await screen.findByRole('heading', { name: 'Match' })).toBeInTheDocument()

    goTo('#/somewhere/else/entirely')
    expect(screen.getByText("There's no such page.")).toBeInTheDocument()
  })

  it('refreshes the leaderboard on its own', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const fetch = fakeService({ '/leaderboard?limit=50': [], '/servers': [] })
      render(<App />)
      await screen.findByText(/Nobody has played/)
      const before = fetch.mock.calls.filter(([url]) => url.includes('leaderboard')).length

      await act(() => vi.advanceTimersByTimeAsync(15_000))

      expect(fetch.mock.calls.filter(([url]) => url.includes('leaderboard')).length).toBe(before + 1)
    } finally {
      vi.useRealTimers()
    }
  })
})
