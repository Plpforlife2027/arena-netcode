import type { Match as MatchData } from '../api'
import { api } from '../api'
import { RatingChange, Status } from '../components'
import { duration, timeAgo } from '../format'
import { links } from '../router'
import { useApi } from '../useApi'

/** One match: everyone's score and rating change, best first. */
export function Match({ id }: { id: string }) {
  const match = useApi((signal) => api.match(id, signal), `match:${id}`)

  if (match.state === 'loading') return <Status text="Loading..." />
  if (match.state === 'error') return <Status text={match.error.notFound ? 'There is no such match.' : match.error.message} />

  const m = match.data
  return (
    <section>
      <h1>Match</h1>
      <p className="muted">
        Ended {timeAgo(m.endedAtUtc)} · lasted {duration(m.startedAtUtc, m.endedAtUtc)}
        {m.guestCount > 0 && ` · ${m.guestCount} ${m.guestCount === 1 ? 'guest' : 'guests'} also played`}
      </p>
      <Scoreboard match={m} />
    </section>
  )
}

export function Scoreboard({ match }: { match: MatchData }) {
  return (
    <table>
      <thead>
        <tr>
          <th className="num">#</th>
          <th>Player</th>
          <th className="num">Kills</th>
          <th className="num">Deaths</th>
          <th className="num">Rating</th>
          <th className="num">Change</th>
        </tr>
      </thead>
      <tbody>
        {match.players.map((p, i) => (
          <tr key={p.accountId}>
            <td className="num">{i + 1}</td>
            <td>
              <a href={links.player(p.username)}>{p.username}</a>
              {p.leftEarly && <span className="tag">left early</span>}
            </td>
            <td className="num">{p.kills}</td>
            <td className="num">{p.deaths}</td>
            <td className="num">{p.ratingAfter}</td>
            <td className="num">
              <RatingChange change={p.ratingChange} />
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  )
}
