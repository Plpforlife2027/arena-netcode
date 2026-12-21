import { api } from '../api'
import { Status } from '../components'
import { kd } from '../format'
import { links } from '../router'
import { useApi } from '../useApi'

/** The home page: the best players, and which game servers are up. */
export function Leaderboard() {
  const board = useApi(api.leaderboard, 'leaderboard', 15)
  const servers = useApi(api.servers, 'servers', 5)

  return (
    <>
      <section>
        <h1>Leaderboard</h1>
        {board.state === 'loading' && <Status text="Loading..." />}
        {board.state === 'error' && <Status text={board.error.message} />}
        {board.state === 'ready' && board.data.length === 0 && (
          <Status text="Nobody has played a match yet. Log in from the game and press Find match." />
        )}
        {board.state === 'ready' && board.data.length > 0 && (
          <table>
            <thead>
              <tr>
                <th className="num">#</th>
                <th>Player</th>
                <th className="num">Rating</th>
                <th className="num">Matches</th>
                <th className="num">Kills</th>
                <th className="num">Deaths</th>
                <th className="num">K/D</th>
              </tr>
            </thead>
            <tbody>
              {board.data.map((row) => (
                <tr key={row.username}>
                  <td className="num">{row.rank}</td>
                  <td>
                    <a href={links.player(row.username)}>{row.username}</a>
                  </td>
                  <td className="num rating">{row.rating}</td>
                  <td className="num">{row.matchesPlayed}</td>
                  <td className="num">{row.kills}</td>
                  <td className="num">{row.deaths}</td>
                  <td className="num">{kd(row.kills, row.deaths)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>

      <section>
        <h2>Game servers</h2>
        {servers.state === 'error' && <Status text={servers.error.message} />}
        {servers.state === 'ready' && servers.data.length === 0 && <Status text="No game servers are checked in." />}
        {servers.state === 'ready' && servers.data.length > 0 && (
          <ul className="servers">
            {servers.data.map((s) => (
              <li key={`${s.address}:${s.port}`}>
                <strong>{s.name}</strong>
                <span>
                  {s.players}/{s.maxPlayers} players
                </span>
                <span className={`phase ${s.phase.toLowerCase()}`}>{s.phase}</span>
              </li>
            ))}
          </ul>
        )}
      </section>
    </>
  )
}
