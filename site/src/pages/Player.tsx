import { api } from '../api'
import { RatingChange, Status } from '../components'
import { kd, timeAgo } from '../format'
import { links } from '../router'
import { useApi } from '../useApi'

/** One player: rating and totals, then their newest matches. */
export function Player({ username }: { username: string }) {
  const profile = useApi((signal) => api.profile(username, signal), `profile:${username}`)
  const matches = useApi((signal) => api.playerMatches(username, signal), `matches:${username}`)

  if (profile.state === 'loading') return <Status text="Loading..." />
  if (profile.state === 'error')
    return <Status text={profile.error.notFound ? `There's no player called ${username}.` : profile.error.message} />

  const p = profile.data
  return (
    <>
      <section>
        <h1>{p.username}</h1>
        <div className="cards">
          <Card label="Rating" value={p.rating} />
          <Card label="Matches" value={p.matchesPlayed} />
          <Card label="Kills" value={p.kills} />
          <Card label="Deaths" value={p.deaths} />
          <Card label="K/D" value={kd(p.kills, p.deaths)} />
        </div>
        <p className="muted">Playing since {new Date(p.createdAtUtc).toLocaleDateString()}</p>
      </section>

      <section>
        <h2>Recent matches</h2>
        {matches.state === 'loading' && <Status text="Loading..." />}
        {matches.state === 'error' && <Status text={matches.error.message} />}
        {matches.state === 'ready' && matches.data.length === 0 && <Status text="No matches yet." />}
        {matches.state === 'ready' && matches.data.length > 0 && (
          <table>
            <thead>
              <tr>
                <th>When</th>
                <th className="num">Kills</th>
                <th className="num">Deaths</th>
                <th className="num">Rating</th>
                <th className="num">Change</th>
              </tr>
            </thead>
            <tbody>
              {matches.data.map((m) => (
                <tr key={m.matchId}>
                  <td>
                    <a href={links.match(m.matchId)}>{timeAgo(m.endedAtUtc)}</a>
                    {m.leftEarly && <span className="tag">left early</span>}
                  </td>
                  <td className="num">{m.kills}</td>
                  <td className="num">{m.deaths}</td>
                  <td className="num">{m.ratingAfter}</td>
                  <td className="num">
                    <RatingChange change={m.ratingChange} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </>
  )
}

function Card({ label, value }: { label: string; value: string | number }) {
  return (
    <div className="card">
      <div className="card-value">{value}</div>
      <div className="card-label">{label}</div>
    </div>
  )
}
