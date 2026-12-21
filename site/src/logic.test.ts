import { describe, expect, it, vi } from 'vitest'
import { api, ApiError } from './api'
import { duration, kd, timeAgo } from './format'
import { links, parseRoute } from './router'

describe('parseRoute', () => {
  it.each([
    ['', { page: 'leaderboard' }],
    ['#/', { page: 'leaderboard' }],
    ['#/matches', { page: 'matches' }],
    ['#/matches/abc-123', { page: 'match', id: 'abc-123' }],
    ['#/players/Benny_1', { page: 'player', username: 'Benny_1' }],
    ['#/players', { page: 'notFound' }],
    ['#/nope/a/b', { page: 'notFound' }],
  ])('%s', (hash, expected) => {
    expect(parseRoute(hash)).toEqual(expected)
  })

  it('reads back what the links write', () => {
    expect(parseRoute(links.player('A b/c'))).toEqual({ page: 'player', username: 'A b/c' })
  })
})

describe('formatting', () => {
  const now = new Date('2027-01-01T12:00:00Z')

  it.each([
    ['2027-01-01T11:59:30Z', 'just now'],
    ['2027-01-01T11:55:00Z', '5 min ago'],
    ['2027-01-01T09:00:00Z', '3 h ago'],
    ['2026-12-31T10:00:00Z', 'yesterday'],
    ['2026-12-25T12:00:00Z', '7 days ago'],
  ])('timeAgo(%s) is %s', (iso, text) => {
    expect(timeAgo(iso, now)).toBe(text)
  })

  it('K/D does not divide by zero', () => {
    expect(kd(6, 4)).toBe('1.50')
    expect(kd(3, 0)).toBe('3.00')
  })

  it('shows match length as m:ss', () => {
    expect(duration('2027-01-01T12:00:00Z', '2027-01-01T12:03:05Z')).toBe('3:05')
  })
})

describe('api', () => {
  it('encodes usernames in addresses', async () => {
    const fetch = vi.fn(async () => new Response('{}'))
    vi.stubGlobal('fetch', fetch)
    await api.profile('a/../b', undefined)
    expect(fetch).toHaveBeenCalledWith('http://localhost:5080/accounts/a%2F..%2Fb', expect.anything())
  })

  it('tells "not found" apart from other failures', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 404 })))
    await expect(api.profile('Nobody')).rejects.toMatchObject({ notFound: true })

    vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status: 500 })))
    await expect(api.profile('Benny')).rejects.toMatchObject({ notFound: false, message: 'The web service answered 500.' })

    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('Failed to fetch') }))
    await expect(api.leaderboard()).rejects.toBeInstanceOf(ApiError)
  })
})
