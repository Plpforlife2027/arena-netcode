import { useEffect, useState } from 'react'

// A very small router. Pages live after the # in the address
// (#/players/Benny), so the site is plain files any web host can serve, and
// the browser's back button works without a routing library.

export type Route =
  | { page: 'leaderboard' }
  | { page: 'matches' }
  | { page: 'match'; id: string }
  | { page: 'player'; username: string }
  | { page: 'notFound' }

export function parseRoute(hash: string): Route {
  const parts = hash.replace(/^#\/?/, '').split('/').filter(Boolean).map(decodeURIComponent)
  if (parts.length === 0) return { page: 'leaderboard' }
  if (parts[0] === 'matches' && parts.length === 1) return { page: 'matches' }
  if (parts[0] === 'matches' && parts.length === 2) return { page: 'match', id: parts[1] }
  if (parts[0] === 'players' && parts.length === 2) return { page: 'player', username: parts[1] }
  return { page: 'notFound' }
}

export const links = {
  leaderboard: '#/',
  matches: '#/matches',
  match: (id: string) => `#/matches/${encodeURIComponent(id)}`,
  player: (username: string) => `#/players/${encodeURIComponent(username)}`,
}

export function useRoute(): Route {
  const [route, setRoute] = useState(() => parseRoute(window.location.hash))
  useEffect(() => {
    const onChange = () => {
      setRoute(parseRoute(window.location.hash))
      window.scrollTo(0, 0)
    }
    window.addEventListener('hashchange', onChange)
    return () => window.removeEventListener('hashchange', onChange)
  }, [])
  return route
}
