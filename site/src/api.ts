// Everything the site knows about the web service (src/Arena.Api): where it
// is, the shapes of its answers, and one function per page of data.
// The site only reads; it never logs in or changes anything.

/** Set VITE_API_URL when building for another address. */
export const apiUrl: string = (import.meta.env.VITE_API_URL ?? 'http://localhost:5080').replace(/\/$/, '')

export interface LeaderboardRow {
  rank: number
  username: string
  rating: number
  matchesPlayed: number
  kills: number
  deaths: number
}

export interface Profile {
  id: number
  username: string
  createdAtUtc: string
  matchesPlayed: number
  kills: number
  deaths: number
  rating: number
}

export interface PlayerMatch {
  matchId: string
  endedAtUtc: string
  kills: number
  deaths: number
  leftEarly: boolean
  ratingAfter: number
  ratingChange: number
}

export interface MatchPlayer {
  accountId: number
  username: string
  kills: number
  deaths: number
  leftEarly: boolean
  ratingAfter: number
  ratingChange: number
}

export interface Match {
  id: string
  startedAtUtc: string
  endedAtUtc: string
  guestCount: number
  players: MatchPlayer[] // Best first.
}

export interface GameServer {
  name: string
  address: string
  port: number
  players: number
  maxPlayers: number
  phase: string
}

/** A failed request, with a message fit to show. `notFound` lets pages say "no such player". */
export class ApiError extends Error {
  readonly notFound: boolean
  constructor(message: string, notFound = false) {
    super(message)
    this.notFound = notFound
  }
}

async function get<T>(path: string, signal?: AbortSignal): Promise<T> {
  let response: Response
  try {
    response = await fetch(apiUrl + path, { signal, headers: { Accept: 'application/json' } })
  } catch (error) {
    if (signal?.aborted) throw error
    throw new ApiError(`Can't reach the game's web service at ${apiUrl}. Is it running?`)
  }
  if (response.status === 404) throw new ApiError('Not found.', true)
  if (!response.ok) throw new ApiError(`The web service answered ${response.status}.`)
  return (await response.json()) as T
}

// Usernames are letters, digits and _, but encode anyway: never build a URL from raw input.
export const api = {
  leaderboard: (signal?: AbortSignal) => get<LeaderboardRow[]>('/leaderboard?limit=50', signal),
  servers: (signal?: AbortSignal) => get<GameServer[]>('/servers', signal),
  recentMatches: (signal?: AbortSignal) => get<Match[]>('/matches?limit=20', signal),
  match: (id: string, signal?: AbortSignal) => get<Match>(`/matches/${encodeURIComponent(id)}`, signal),
  profile: (username: string, signal?: AbortSignal) => get<Profile>(`/accounts/${encodeURIComponent(username)}`, signal),
  playerMatches: (username: string, signal?: AbortSignal) =>
    get<PlayerMatch[]>(`/accounts/${encodeURIComponent(username)}/matches?limit=20`, signal),
}
