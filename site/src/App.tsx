import { Leaderboard } from './pages/Leaderboard'
import { Match } from './pages/Match'
import { Player } from './pages/Player'
import { RecentMatches } from './pages/RecentMatches'
import { Status } from './components'
import { links, useRoute } from './router'

export default function App() {
  const route = useRoute()

  return (
    <>
      <header>
        <a className="brand" href={links.leaderboard}>
          Arena stats
        </a>
        <nav>
          <a href={links.leaderboard} aria-current={route.page === 'leaderboard' ? 'page' : undefined}>
            Leaderboard
          </a>
          <a href={links.matches} aria-current={route.page === 'matches' ? 'page' : undefined}>
            Matches
          </a>
        </nav>
      </header>
      <main>
        {route.page === 'leaderboard' && <Leaderboard />}
        {route.page === 'matches' && <RecentMatches />}
        {route.page === 'match' && <Match id={route.id} />}
        {route.page === 'player' && <Player username={route.username} />}
        {route.page === 'notFound' && <Status text="There's no such page." />}
      </main>
    </>
  )
}
