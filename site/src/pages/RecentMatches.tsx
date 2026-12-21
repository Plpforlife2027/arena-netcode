import { api } from '../api'
import { Status } from '../components'
import { duration, timeAgo } from '../format'
import { links } from '../router'
import { useApi } from '../useApi'

/** The newest matches, each with its winner. */
export function RecentMatches() {
  const matches = useApi(api.recentMatches, 'recent', 15)

  return (
    <section>
      <h1>Recent matches</h1>
      {matches.state === 'loading' && <Status text="Loading..." />}
      {matches.state === 'error' && <Status text={matches.error.message} />}
      {matches.state === 'ready' && matches.data.length === 0 && <Status text="No matches yet." />}
      {matches.state === 'ready' && matches.data.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>When</th>
              <th>Winner</th>
              <th className="num">Players</th>
              <th className="num">Length</th>
            </tr>
          </thead>
          <tbody>
            {matches.data.map((m) => (
              <tr key={m.id}>
                <td>
                  <a href={links.match(m.id)}>{timeAgo(m.endedAtUtc)}</a>
                </td>
                <td>{m.players[0] ? `${m.players[0].username} (${m.players[0].kills} kills)` : 'guests only'}</td>
                <td className="num">{m.players.length + m.guestCount}</td>
                <td className="num">{duration(m.startedAtUtc, m.endedAtUtc)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  )
}
