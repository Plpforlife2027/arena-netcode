# Arena Netcode

[![Checks](https://github.com/Plpforlife2027/arena-netcode/actions/workflows/checks.yml/badge.svg?branch=main)](https://github.com/Plpforlife2027/arena-netcode/actions/workflows/checks.yml)

A small online multiplayer arena game, built to learn and show how real-time
game networking works: a server that decides what happens, clients that only
send input, and code that hides network lag.

> **Status:** steps 1 to 3 done. Unity clients join the server, see each
> other move smoothly, and stay playable on a laggy, lossy connection. Your
> own player responds instantly thanks to client-side prediction, and you can
> shoot each other, with hits judged by what the shooter saw (lag
> compensation). Players log in through a web service, a matchmaker groups
> players of similar skill and sends them to a free game server, and every
> timed match updates Elo ratings, shown on a React stats site. Measured
> with 10,000 players and 50,000 matches ([Measurements](#measurements)).
> Step 4 is under way: the data is in PostgreSQL, and everything but the
> Unity game runs in Docker, tested on GitHub at every push. A
> [load test](#load-test) with bot players found how many matches a machine
> can hold, and two bugs. Next: putting it online.

![Two players in the arena; your own player has a white ring](docs/two-clients.png)

## The pieces

```mermaid
flowchart LR
    subgraph players["Players"]
        unity["Unity game<br/>(Arena.Client DLL)"]
        browser["Stats site<br/>(React)"]
    end
    subgraph servers["Game servers (one per match)"]
        gs["Arena.Server<br/>30 ticks/s, decides everything"]
    end
    api["Web service (Arena.Api)<br/>accounts · matchmaker · ratings"]
    db[("PostgreSQL")]

    unity -->|"log in, find match (HTTP)"| api
    unity <-->|"keys held, world updates (UDP, 30/s)"| gs
    gs -->|"check in every 2 s, report results<br/>(server key)"| api
    api -->|"who to let in"| gs
    browser -->|"read only (GET, CORS)"| api
    api --- db
```

1. **Log in.** The game sends a username and password to the web service
   and gets back a signed token.
2. **Find a match.** The matchmaker groups players with close ratings,
   picks an empty game server, and holds their seats there.
3. **Play.** The game connects straight to that game server over UDP. The
   server checks the token, runs the match, and lets nobody else in.
4. **Results.** At the end, the server reports kills, deaths and who left.
   The web service stores them and updates everyone's rating in one save.
5. **Watch.** The stats site reads the leaderboard, players, matches and
   live servers from the web service.

The game server and web service never share a database or memory. They
talk only over HTTP, so each can be restarted, or run on another machine,
on its own.

## How it works

```
 Unity client  --- keys held (Up/Down/Left/Right) --->  Server
 Unity client  <--- everyone's positions, 30/s -------  Server
```

- **The server is in charge.** Clients send the keys they are holding, never
  their position, so a modified client can't teleport or speed up.
- **Fixed time steps.** The server advances the game exactly 30 times per
  second, whatever the machine's speed. If it stalls, it skips ahead instead of
  trying to catch up all at once.
- **Shared rules.** Movement lives in `Arena.Shared`, which targets
  .NET Standard 2.1 so the Unity client runs the exact same code to predict
  its own movement.

## Smooth movement (interpolation)

The server sends positions 30 times a second, but the screen draws far more
often, so drawing the newest position makes other players jump. The client
instead draws everyone **100 ms in the past**, where it already has an update
before and after that moment, and blends between the two. Its playback clock
runs up to 10% fast or slow to keep that 100 ms buffer, and jumps only after a
long gap. It never guesses ahead: with no new data it holds the last position.

Measured in two built clients on one PC, watching a third player move
(about 180 frames per second):

| | Frames where the other player moves | Biggest jump in one frame |
|---|---|---|
| Raw server positions | 16% | 0.167 units (0.333 when two updates arrive together) |
| **With smoothing** | **100%** | **0.030 units** (5 units/s ÷ 180 fps) |

Press **T** in game to switch smoothing off and see the difference. The cost is
100 ms of extra delay. That's fine for other players, whose delay you can't
see, but not for your own movement, which prediction (below) fixes.

The logic lives in [`Interpolator`](src/Arena.Client/Interpolator.cs), which
reads no clock, so tests feed it exact timings: steady updates, random jitter,
1% clock drift, lost updates and long gaps.

## Instant own movement (client-side prediction)

Waiting for the server means your own player starts moving a full round trip
plus the smoothing delay after you press a key: about 270 ms at 100 ms ping.
So the client doesn't wait. It runs the same movement code as the server the
moment you press a key, and draws your player there.

The server still decides. Each input carries a sequence number, and every
world update says which input the server applied last. When one arrives, the
client takes the server's position (which is a round trip old), throws away
the inputs it includes, and **replays the rest on top**. If the server agreed,
that lands exactly where the player already was and nothing moves. If not, the
client switches to the corrected position but fades the difference out over
about 0.1 s instead of jumping.

Prediction only works if the server's result can match the client's guess
exactly, which needed two server changes:

- **One input per tick.** Previously the server used whatever keys it heard
  last, so a late packet meant one input applied for two ticks, or none. Now
  inputs wait in a short queue and each is applied for exactly one tick. A late
  input only changes *when* it's applied, not where the player ends up; a test
  feeds the same 60 inputs on time and in uneven clumps and checks the final
  positions are identical.
- **Resending recent inputs.** Each input packet repeats the previous four
  inputs, so a lost packet's inputs arrive 33 ms later in the next one instead
  of being lost for good (5 extra bytes per packet).

The queue also blocks a speed hack: a client sending inputs faster than 30 a
second only fills its queue (which is capped), because the server never
applies more inputs than ticks have passed. A test sends at double rate and
checks the player still moves at normal speed.

Results with **100 ms ping, ±10 ms jitter and 5% packet loss**, from the
automated tests:

| | Without prediction | **With prediction** |
|---|---|---|
| Key press to your own player moving on screen | 245–279 ms | **6–43 ms** (waiting for the next 33 ms input tick, then one frame) |
| Corrections from the server in 5 s of zig-zagging into walls | – | **0** |
| Biggest move of your player between two frames | – | 0.11 units (one tick is 0.167) |

Press **P** in game to switch prediction off and feel the difference. The
logic lives in [`Predictor`](src/Arena.Client/Predictor.cs), and like the
interpolator it reads no clock, so its tests are exact.

One trade-off: with jittery packets, the server sometimes ran a tick with no
input yet, stopping the player for a tick and then catching up, which other
players saw as a small stutter. The server now keeps one input in reserve
when catching up. That adds 33 ms to what others see, but not to your own
movement.

## Shooting (lag compensation)

Aim with the mouse and click (or hold Space) to fire. Shots are instant
(hitscan): 25 damage, 100 health, so four hits kill. You can fire about four
times a second, and the dead come back after 2 seconds at the spawn point
farthest from living players.

The problem: other players are drawn about 100 ms in the past (smoothing)
plus half your ping. If the server checked your shot against where targets
are *now*, you would miss a moving player you hit dead-on on your screen.

How it works:

- When you fire, your input also carries your aim and the exact moment your
  screen was showing (in 1/256ths of a tick), costing 6 more bytes.
- The server keeps every player's position for the last half second. It
  rewinds targets to that moment, blending between ticks exactly as your
  screen did, and checks the shot against those positions.
- It rewinds at most 15 ticks (0.5 s), so a very slow or cheating client
  can't shoot into the distant past.
- Damage is applied at the end of each tick, so when two players shoot each
  other in the same tick, both hits count.
- Your own shot line and hit flash show at once, without waiting for the
  server. Others' shots appear when your delayed view reaches the moment
  they fired, so they line up with where you see the players. Deaths also
  show in step with that delayed view, not early.

The logic lives in [`World`](src/Arena.Server/World.cs) and
[`Combat`](src/Arena.Shared/Combat.cs).

![A fight: each player has a health bar, and a shot line runs between them](docs/combat.png)

**Measured**, by a test firing every 0.27 s at a target running back and
forth, through the lag proxy (100 ms ping, 10 ms jitter, 5% packet loss),
aiming at where the target is drawn on the shooter's screen:

| | Shots that hit |
|---|---|
| Without lag compensation | 1–2 of 23 (4–9%) |
| **With lag compensation** | **22–23 of 23 (96–100%)** |

In two real game windows through the same proxy, one running and one standing
still, both firing: 0 prediction corrections on either side over 20 seconds,
with kills and respawns.

## Bad connections and disconnects

Everything here runs on one PC, where packets arrive in under a millisecond.
To test like a real internet connection, [`Arena.LagProxy`](src/Arena.LagProxy/UdpLagProxy.cs)
sits between clients and the server and delays, jitters and drops real UDP
packets in both directions. (LiteNetLib has a built-in simulator, but it only
works in debug builds of the library, and the NuGet package is a release build.)

```powershell
dotnet run --project src/Arena.LagProxy -- --ping 100 --jitter 10 --loss 5
# then start clients with: -server 127.0.0.1:9051
```

Results with **100 ms ping, ±10 ms jitter and 5% packet loss each way**, from
automated tests and three real Unity windows:

| What | Result |
|---|---|
| Other players' movement | Moved in 96–100% of frames; the 100 ms buffer never ran dry |
| Player speed with 5% of input packets lost | 4.8–5.0 units/s over two seconds (lost inputs arrive in the next packet, and the server catches up) |
| Shots at a moving target | 96–100% hit with lag compensation, 4–9% without |
| Key press to your own player moving on screen | 6–43 ms with prediction; 245–279 ms without (ping + 100 ms smoothing + up to two 33 ms waits) |
| Closing a game window | Removed from the server and other screens at once |
| Crash or pulled cable (process killed) | Removed after the 5-second timeout |

Two things the measurements showed:

- **Timer precision matters.** On Windows a normal wait can oversleep by up to
  15 ms, so the proxy first added ~115 ms instead of 100. It now uses a
  high-resolution waitable timer and stays within about a millisecond.
- **The ping display spikes after loss.** With 5% loss, LiteNetLib's round-trip
  estimate jumps to ~400 ms whenever one of its ping packets is lost, then takes
  about 10 seconds to settle. The real delay doesn't change, which a
  comparison run with no loss and a crashing client confirmed.

## Accounts (web service)

Step 3 adds a web service next to the game server, in
[`src/Arena.Api`](src/Arena.Api): ASP.NET Core with minimal APIs, and
Entity Framework Core over PostgreSQL. The tables are described by
[migrations](src/Arena.Api/Data/Migrations): numbered steps, kept in Git, that
the web service runs at start if the database hasn't had them yet. So the
tables can change without losing data. A test fails if the code's tables
change without a migration.

| Request | What it does |
|---|---|
| `POST /accounts` `{username, password}` | Makes an account: 201, or 400 with the reason, or 409 if the name is taken |
| `POST /sessions` `{username, password}` | Logs in: 200 with a token valid for an hour, 401 if wrong, 429 if locked |
| `GET /accounts/me` | Your account; needs `Authorization: Bearer <token>` |
| `GET /accounts/{username}` | Anyone's public profile: rating, matches played, kills and deaths |
| `GET /leaderboard` | The best-rated players who have played at least one match |
| `GET /accounts/{username}/matches` | That player's newest matches |
| `GET /matches`, `GET /matches/{id}` | The newest matches; one match, best score first |
| `POST /matches` | Game servers only (`X-Server-Key` header): stores a finished match |
| `POST /queue`, `GET /queue`, `DELETE /queue` | Logged in: start searching for a match, ask how it's going (about once a second), stop |
| `GET /servers` | The game servers checked in, with players and match phase |
| `POST /servers/heartbeat` | Game servers only: "I'm alive, this is who's here"; the answer lists seats to hold |

How it's kept safe:

- **Passwords** are stored only as salted PBKDF2-SHA512 hashes with 210,000
  rounds ([`PasswordHasher`](src/Arena.Api/PasswordHasher.cs)), so each guess
  against a stolen database costs about 0.1 s. The round count is stored with
  each hash, and old hashes are upgraded at the next log-in.
- **Tokens** are signed with HMAC-SHA256 using a key only the servers know
  ([`AccessToken`](src/Arena.Shared/Auth/AccessToken.cs)). Changing any
  character breaks the signature, so a token can be trusted without asking
  the database. The game server checks tokens the same way to know who is
  joining (below).
- **Guessing:** 5 wrong passwords lock that name for 5 minutes (short, so
  nobody can keep a player locked out for long), and each address may try 30
  times a minute.
- **No clues about which names exist:** a wrong password and an unknown name
  get the same answer, lock the same way, and take the same time (an unknown
  name is still checked against a dummy hash). Measured: 83 ms against 85 ms.
- **Names** can't differ only by letter case, enforced by a unique index in the
  database, so even 20 sign-ups racing for one name produce exactly one
  account (tested).
- The signing key comes from settings (`Auth__TokenKey`). Outside development
  the service refuses to start without one.

### Joining the game with an account

![The log-in screen in the Unity client](docs/login.png)

The game opens on a log-in screen: log in, make an account, or play as a
guest. Logging in gets a token from the web service, and the game sends it in
its `JoinRequest`. The game server checks the signature with the same key the
web service signed it with, and never calls the web service, so joining stays
fast and works even while the web service is busy or down.

- Logged-in players appear under their usernames; guests as "Guest 3". The
  space makes a guest name impossible as a username, so the two can't clash.
- Names are sent once per player in a reliable `PlayerInfo` message, not 30
  times a second in world updates.
- An expired, damaged or wrongly signed token is refused with a reason, and
  the game goes back to the log-in screen. A bad token is never quietly
  turned into a guest, which would hide the problem.
- One place per account: logging in from a second game moves you there, and
  the first is told why. (Waiting for the old connection's 5-second timeout
  would lock out a player whose game just crashed.)
- The server can also turn guests away (`--login-required`).
- The two programs share one setting, `ARENA_TOKEN_KEY`.

A test runs the whole path: it logs in through the real web service code,
then joins a game server over real UDP with the token.

![Two logged-in players, with their names under them](docs/named-players.png)

## Matches

A match starts as soon as two players are in, lasts 3 minutes, then shows
the results for 10 seconds before the next one. The status line counts down
using the server's tick numbers, so no clocks need to agree.

![The results board between matches](docs/results.png)

- **Fresh start:** a new match sets every score to zero and brings the dead
  back. Living players stay where they are, so nobody's screen jumps.
- **Between matches** shots do nothing, and the game doesn't draw them.
- **Leaving doesn't hide a loss:** everyone who took part is in the results,
  including players who left, with their score when they left. That matters
  for the ratings in part 5.
- **Ending early:** a match ends at once if only one player is left. If
  that happens in its first 30 seconds, the match isn't rated or stored: a
  few seconds say nothing about skill. Players still see the scores, under
  "Match ended early – not rated". A match that runs its full time always
  counts, however short it is set to be.

**Reporting results.** When a match ends, the game server sends it to the
web service (`POST /matches`), proving it's a game server with a separate
server key. That key can only report matches, not sign log-in tokens.

- The game loop never waits for this. The result goes into a queue, and a
  background task ([`HttpMatchReporter`](src/Arena.Server/HttpMatchReporter.cs))
  sends it.
- If the web service is down, the reporter tries again after 1, 2, 5, 15 and
  30 seconds. A refusal (wrong key, bad data) isn't retried, because sending
  the same thing again won't change the answer.
- Retrying is always safe. The game server gives each match an id, and the
  web service stores a match once, however many copies arrive. A test sends
  10 copies at the same moment, and one match is stored.
- The web service checks each report: real accounts, sensible scores and
  times, and no player listed twice. Guests have no account, so they're only
  counted.

## Matchmaking

After logging in, players see a lobby: **Find match**, or play on a chosen
server directly.

![Searching for a match](docs/lobby-searching.png)

The matchmaker ([`Matchmaker.cs`](src/Arena.Api/Matchmaker.cs)) lives in the
web service and runs four times a second:

- **Groups:** a full group of 4 goes at once. Two or three players go once
  the longest-waiting one has waited 5 seconds, since more might come. A
  lone player is never started alone.
- **Fair groups:** the longest-waiting player sets a rating range (±100 to
  start), and only players inside it join their group. The range grows by
  25 a second, so someone nobody is close to still gets a game. A test
  shows two strong and two new players who search together being split
  into two fair games, not grouped by who searched first.
- **Servers:** each group gets an empty game server of its own, so its match
  starts from zero. With no free server, everyone keeps waiting.

**Game servers check in.** A server started with `--matchmaking` tells the web
service every 2 seconds that it's alive and who is on it
([`MatchmakingHeartbeat`](src/Arena.Server/MatchmakingHeartbeat.cs)). The
answer lists the players sent there, and the server holds their seats: it
lets in only them (plus anyone already playing who reconnects).

- A player is told where to go only after the server has confirmed it is
  holding their seat. So the game never connects before the server knows to
  let them in.
- A group arrives over a second or so. The server waits for all of them
  before starting the match (at most 10 seconds), so nobody joins a match
  already under way.
- The check-ins run on their own task, like match reports. The game loop
  reads nothing from the network, and the task reads only a snapshot the
  game publishes after each update.

**When things go wrong.** Everything here lives in memory, because it all
lasts seconds:

- A server that misses check-ins for 10 seconds is dropped, and the players
  sent there search again.
- A seat nobody claims within 30 seconds is given up.
- A player whose game stops asking for news (it was closed) leaves the queue
  after 15 seconds.
- If the web service restarts, searching players simply join the queue
  again on their next question.

## Ratings and leaderboard

Every logged-in player has an Elo rating, starting at 1000
([`Elo.cs`](src/Arena.Api/Elo.cs)).

- **Elo in one line:** if you're rated 400 above someone, you're expected to
  beat them 10 times in 11. After a game, your rating moves by
  32 × (what happened − what was expected). Beating someone you were
  expected to beat gains almost nothing; an upset gains up to 32.
- **More than two players:** a match counts as every pair of players having
  played each other, the one placed higher winning that pair (most kills,
  then fewest deaths; equal is a draw). Each player's changes are averaged
  over their pairs, so a 4-player match moves a rating about as much as one
  duel. Each pair gives one player exactly what it takes from the other, so
  ratings in a match always add up to the same total (a test checks 1000
  random matches).
- **Leaving is a loss** to everyone who stayed, whatever the score.
  Otherwise leaving while ahead would protect a rating. (A match that
  ends in its first 30 seconds because players left isn't rated at all;
  see Matches.)
- **Guests** have no rating and don't count.

**Stored once, safely.** Ratings change in the same database save as the
match itself, so both are stored or neither is. A retried report is
recognised by its id and never rated twice. Two matches stored at the same
moment could both read a player's old rating and lose one change, so a match
first **locks its players' rows** (`SELECT ... FOR UPDATE`). Another match with
one of the same players waits for it; all other matches carry on. Rows are
always locked in id order, so two matches can't each hold a row the other
needs (a deadlock). Tests send overlapping matches all at once and check that
no change is lost; with the lock removed, they fail. Because the lock is in the
database, it also works with several copies of the web service running.

![The lobby with your rating and the top players](docs/lobby-ratings.png)

**Where it shows:** profiles and each match list ratings and changes;
`GET /leaderboard` ranks players who have played at least once (a new
account's 1000 says nothing yet); the game's lobby shows your rating and the
top 5; and the matchmaker groups players by rating.

## Stats site

A small React site ([`site/`](site)) shows the leaderboard, each player's
rating and history, every match with its rating changes, and which game
servers are up and playing. It reads from the web service and never logs in
or changes anything.

![The leaderboard and live game servers](docs/site-leaderboard.png)

| A player | A match |
|---|---|
| ![A player's page](docs/site-player.png) | ![A match's page](docs/site-match.png) |

- **No extra libraries:** besides React, all the code is the site's own. A
  small router reads the page from the `#` part of the address, so the built
  site is plain files any host can serve, and the back button just works.
- **One loading hook** ([`useApi`](site/src/useApi.ts)) handles loading,
  errors, refreshing and cancelling. Each answer is stored with the page it
  belongs to, so a slow answer for the last page can never appear on the
  new one. The leaderboard refreshes every 15 seconds and the server list
  every 5.
- **Clear failures:** a missing player says so, and if the web service is
  down, every page says where it tried to reach it.
- **Allowed to read, nothing more:** a browser lets a site read another
  address's answers only if that address agrees (CORS). The web service
  agrees for the site's address only (`Cors:AllowedOrigins`), and only for
  reading. Tests check that other sites are refused, and that even this one
  can't send a POST.
- **Tests:** 25, with a pretend web service in place of the network: every
  page with data, no data and errors; moving between pages; refreshing on a
  timer; and the router and formatting on their own.

## Measurements

Measured with [`Arena.Bench`](src/Arena.Bench/Program.cs) against the web
service in Release mode, on one Windows PC, with the tool on the same
machine. The database holds **10,000 players and 50,000 rated matches**,
made by the tool's `seed` command in 17 s: better players tend to place
higher, so ratings spread out as in real play.

| What | PostgreSQL (now) | Median / p99 | SQLite (step 3) |
|---|---|---|---|
| A player's page (`/accounts/{name}`) | 4,300/s | 1.7 / 2.8 ms | 14,200/s |
| A player's match history | 8,400/s | 0.9 / 1.6 ms | 14,900/s |
| One match (`/matches/{id}`) | 10,000/s | 0.8 / 1.3 ms | 17,400/s |
| Recent matches, 20 of them (`/matches`) | 3,500/s | 2.2 / 3.2 ms | 4,800/s |
| Leaderboard, top 20 | **6,000/s** | 1.3 / 2.0 ms | 640/s |
| Store and rate a 4-player match, 1 sender | 400/s | 2.3 / 3.5 ms | 510/s |
| Same, 8 senders | **2,900/s** | 2.6 / 3.8 ms | 660/s |
| Same, 32 senders | **4,500/s** | 6.4 / 19.1 ms | 660/s |

Reads used 8 requests at a time. Each PostgreSQL row ran for 6 seconds, each
SQLite row for 8.

**What the numbers say:**

- **Storing matches is about 7 times faster under load.** With SQLite, one
  lock stored matches one at a time, so more senders only made the queue
  longer. Locking just the players lets unrelated matches be stored side by
  side. After 49,000 matches sent this way, the 10,000 ratings still added up
  to exactly 10,000,000.
- **The worst case is still slow, as it must be.** With 32 senders and only 8
  players, nearly every match shares a player with another and has to wait:
  490 a second, and a p99 of 272 ms. A real player is in one match at a time.
- **Simple reads got slower.** SQLite runs inside the web service, while every
  PostgreSQL query is a trip to another program. A player's page makes four
  such trips, so it lost the most. All of them still take under 4 ms, and in
  return several web services can share the database.
- **The leaderboard is 9 times faster.** Besides the new database, it got an
  index in exactly the order it shows (rating, then who signed up first), so
  the top 20 don't need sorting.
- **A slow page found and fixed, in step 3.** Recent matches once took
  **4.7 seconds** and one match 145 ms. EF Core turned "a match with
  its players and their accounts" (`Include`) into a join on a subquery.
  SQLite couldn't narrow that subquery to the one match, so it joined all
  200,000 player lines with their accounts, then kept 4. It also read
  every player's password hash, which no page shows. Two plain queries that
  read only what's shown fixed it, and a test keeps it that way.

**Matchmaking**: from "Find match" to "matched", 4 players searching at
once, 20 rounds with a real game server:

| Players' ratings | Rounds | Wait |
|---|---|---|
| Close (up to 133 apart) | 9 | 0.3–1.6 s, median 1.2 s |
| Far apart (152–311 apart) | 11 | 0.5–5.3 s, median 1.7 s |

The wait has three parts:

- up to 0.25 s for the matchmaker's next pass;
- up to 2 s for the game server's next check-in to confirm the seats, since
  nobody is sent to a seat that isn't confirmed;
- for players far apart, extra time until the rating range has grown wide
  enough to put them together (100 points from the longest-waiting player,
  plus 25 for each second).

The second part could shrink if the web service could tell game servers
right away instead of waiting for their check-in.

## Load test

[`Arena.LoadTest`](src/Arena.LoadTest/Program.cs) runs bot players. They have
no screen, but use the same client code as the Unity game: they predict,
interpolate, run around and shoot at the nearest player. The test starts many
game servers, one per match as in real use, puts 4 bots in each, and measures
what the unluckiest player notices.

A step passes if every match runs at full speed (at least 29.4 of 30 ticks a
second) and no player waits over 100 ms for more than 1% of their updates.
100 ms is how far in the past other players are drawn, so a longer gap can
show as a stutter.

The game servers got **one logical processor**, and the bots the others. On my
Windows PC (Ryzen 7 7800X3D):

| Matches | Players | Slowest match | Update gap, median / p99 | Servers' processor | Keeps up |
|---|---|---|---|---|---|
| 100 | 400 | 29.9 ticks/s | 30 / 69 ms | 52% | yes |
| 150 | 600 | 29.8 ticks/s | 32 / 75 ms | 81% | yes |
| 175 | 700 | 29.8 ticks/s | 34 / 93 ms | 90% | yes |
| 200 | 800 | 29.7 ticks/s | 32 / 125 ms | 85% | **no** |

On GitHub's Linux machines, which are closer to a rented server:

| Matches | Players | Slowest match | Update gap, median / p99 | Servers' processor | Keeps up |
|---|---|---|---|---|---|
| 40 | 160 | 29.9 ticks/s | 28 / 46 ms | 58% | yes |
| 50 | 200 | 29.9 ticks/s | 28 / 48 ms | 100% | yes |
| 75 | 300 | 29.9 ticks/s | 28 / 48 ms | 100% | yes, with nothing to spare |

GitHub hands out different processors, so those rows aren't from the same
machine; another one was already 96% busy at 40 matches. About **40 matches
(160 players) per rented processor** is a sensible plan. Memory can run out
first: a match takes about 65 MB on Linux and 37 MB on Windows, so 40 need
2.6 GB. Running several matches in one program would share most of that.

Each step ran for 10 to 15 seconds, over the machine's own network. Real
players also need internet bandwidth, which this doesn't measure.

**What it found:**

- **A slow log could freeze a match.** The server printed its log from the game
  loop. When whatever reads the output fell behind, printing waited, and the
  match with it, for up to 14 seconds. Selecting text in a Windows console
  does the same. Now [a separate thread](src/Arena.Server/ServerLog.cs)
  prints, and the game never waits for it.
- **About 1 join in 250 to 600 failed on a busy machine.** LiteNetLib tells a
  player they're accepted just before it adds them to its list. If the server
  pauses right there, the player's first packets get the answer "I don't know
  you". The client now tries again, and a test forces this to happen every time.
- **Three mistakes in the test itself.** At first it measured speed only up to
  the last update, so a frozen match looked fine. Then it measured .NET
  compiling the servers' code in their first 20 seconds, instead of the game.
  And on Linux, it restricted only one thread of each server to the processor.
  Numbers that didn't fit together gave all three away.

## Docker and automatic checks

[`compose.yaml`](compose.yaml) starts five containers: PostgreSQL, the web
service, two game servers and the stats site.

- **Small images.** They are compiled in one stage with the full SDK, and only
  the result is copied into the final image. Nothing in our images runs as root.
- **Started in order.** The web service waits until the database answers, and
  the game servers wait until the web service does.
- **Only what's needed is open.** The database can't be reached from outside,
  and the rest only from this PC unless you say otherwise.
- **No secrets in Git.** Passwords and keys come from a `.env` file, which Git
  and Docker builds both ignore. Without them, nothing starts.
- **Stopping cleanly.** Docker stops a program with SIGTERM. The game server
  used to handle only Ctrl+C, so it would have been cut off with match results
  still waiting to be sent. Now it finishes sending them first.

On every push, [GitHub Actions](.github/workflows/checks.yml) runs four jobs:

1. All C# tests, on Linux, against a real PostgreSQL.
2. The stats site's lint, tests and build.
3. The Docker images: it builds them, starts everything, and
   [uses it](.github/smoke-test.sh). Eight bots sign up, find a match, play it
   to the end on the two game servers, and check that their results are stored.
   Then every container is replaced, and the data must still be there.
4. The [online setup](#online-setup), used from outside through HTTPS.

## Online setup

[`compose.online.yaml`](compose.online.yaml) turns the same containers into a
server for the internet. It isn't live yet, but GitHub starts it at every push
and [checks it from outside](.github/online-test.sh).

- **HTTPS for passwords.** [Caddy](Caddyfile) stands in front of the web
  service and the stats site. It gets and renews the certificate by itself,
  and sends `http://` visitors to `https://`. Both share one address, with the
  web service under `/api`.
- **A fair rate limit.** Behind a proxy, all visitors seem to have the proxy's
  address and would share one limit of 30 log-ins a minute. The proxy passes on
  each visitor's real address in a header. Anyone can send that header, so the
  web service believes it only from the proxy. The test claims a new address
  for each of 40 log-ins and is still stopped, while another visitor gets in.
- **Little is open.** Only the web ports and the two game ports. Sending match
  results or posing as a game server is refused at the door, before the secret
  key is even looked at.
- **Fits a small server.** After two matches, all six containers used about
  196 MB together. Limits add up to 736 MB, and old logs are thrown away
  before they fill the disk.

**Known gap:** the game itself talks over plain UDP, and the log-in token goes
with it when a player joins. Someone on the same network could read the token
and play as that player for up to an hour. They can't get the password, which
only travels over HTTPS. A token that works once, for one seat, would close
the gap.

## Network protocol

UDP via [LiteNetLib](https://github.com/RevenantX/LiteNetLib). Messages are
hand-written binary, little-endian; the first byte is the message type.

| Message | Direction | Delivery | Contents | Size |
|---|---|---|---|---|
| JoinRequest | client → server | reliable | protocol version, log-in token (empty for a guest) | 4 B + token (about 90 B) |
| Input | client → server | unreliable, 30/s | newest sequence number, keys held for that tick and up to 4 before it; aim and view time for ticks that fire | 7–11 B, +6 per firing tick |
| Welcome | server → client | reliable | your player id, tick rate | 6 B |
| JoinRejected | server → client | with disconnect | reason (full, wrong version, log-in required, bad token, logged in elsewhere, no matchmaking seat) | 2 B |
| WorldUpdate | server → client | latest only, 30/s | tick, each player's id, position, last input applied, health, kills | 6 + 19 per player |
| Shot | server → client | reliable | tick, shooter, start and end of the shot line, who was hit | 29 B |
| PlayerInfo | server → client | reliable, once per player | player id, name, whether a guest | 7 B + name |
| MatchState | server → client | reliable, on change and to newcomers | phase (waiting, playing, over), tick it ends | 6 B |
| MatchResults | server → client | reliable, at the end | whether it counts for ratings; each player: id, kills, deaths, guest or left early, name | 3 B + 10 B + name per player |
| PlayerLeft | server → client | reliable | player id | 5 B |

**Handling bad clients.** Every packet is treated as untrusted. The decoder
rejects anything cut short, oversized, with an unknown type, with extra bytes,
or with NaN or infinite numbers, and never throws; a fuzz test feeds it
50,000 random packets. Inputs the server already has (resent, late or out of
order) are skipped by sequence number, and sending too many can't speed a
player up. The server kicks a connection after 10 bad packets, or if it
doesn't join within 5 seconds. It listens only on this PC unless started with
`--public`.

## Project layout

| Folder | What it is |
|---|---|
| `src/Arena.Shared` | Movement rules, constants, account rules and signed tokens, used by both sides |
| `src/Arena.Shared/Protocol` | Message formats and safe decoding |
| `src/Arena.Client` | Client networking: joins, sends keys 30 times a second, predicts your own movement, smooths everyone else's. Unity uses it as a DLL |
| `client/ArenaClient` | Unity 6.3 project. Only reads keys and the mouse, and draws players, health bars and shot lines where the server says |
| `src/Arena.Server` | Console app that runs the game. `GameServer` holds the logic; `LiteNetTransport` is the only part that touches the network |
| `src/Arena.LagProxy` | Tool that adds ping, jitter and packet loss between clients and the server |
| `src/Arena.LoadTest` | Bot players: finds how many matches a machine can run, and plays real matches through the web service |
| `src/Arena.Bench` | Measuring tool for the web service: fills a test database, then times pages, match reports and matchmaking |
| `src/Arena.Api` | Web service (ASP.NET Core, EF Core, PostgreSQL): accounts, match results, matchmaking, ratings and the leaderboard |
| `compose.yaml`, `Dockerfile`, `site/Dockerfile` | Everything but the Unity game, in Docker |
| `compose.online.yaml`, `Caddyfile` | What changes on the internet: HTTPS, fewer open ports, memory and log limits |
| `.github` | The checks GitHub runs on every push |
| `site` | Stats website (React, TypeScript, Vite): leaderboard, players, matches and live game servers. 25 tests (Vitest, React Testing Library) |
| `tests/Arena.Tests` | 377 automated tests (xUnit), including the server and client talking over real UDP through the lag proxy, and the web service running in memory, where every test gets its own real PostgreSQL database. Real-network tests run one at a time so their timings stay accurate |

## Run it

**With Docker**, for everything but the Unity game. Make the secrets once, in
PowerShell:

```powershell
function New-Secret { $b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b) }
@("POSTGRES_PASSWORD=$([guid]::NewGuid().ToString('N'))", "ARENA_TOKEN_KEY=$(New-Secret)", "ARENA_SERVER_KEY=$(New-Secret)") | Set-Content .env -Encoding ascii
```

or in a Linux or Mac shell:

```bash
printf 'POSTGRES_PASSWORD=%s\nARENA_TOKEN_KEY=%s\nARENA_SERVER_KEY=%s\n' "$(openssl rand -hex 24)" "$(openssl rand -base64 32)" "$(openssl rand -base64 32)" > .env
```

Then start it all:

```
docker compose up --build
```

The stats site is on <http://localhost:5173>. Start the Unity game, log in and
press **Find match**. `docker compose down` stops everything and keeps the data;
adding `--volumes` deletes the data too. [`.env.example`](.env.example) shows
how to let other computers in.

**On a server on the internet**, point a domain at it, add
`ARENA_DOMAIN=your.domain` to `.env`, and open ports 80 and 443 (TCP) and
9050–9051 (UDP):

```
docker compose -f compose.yaml -f compose.online.yaml up --build --detach
```

**Without Docker:**

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download), and
[PostgreSQL](https://www.postgresql.org/download/) (18 used here) for the web
service and its tests. Playing as a guest needs no database.

**Database.** Once, make a login called `arena` that may create databases, and
choose its password:

```powershell
& "C:\Program Files\PostgreSQL\18\bin\createuser.exe" -h localhost -U postgres --createdb --pwprompt arena
```

Then add a line to PostgreSQL's password file,
`%APPDATA%\postgresql\pgpass.conf` (on Linux and Mac, `~/.pgpass`), so the
password never goes in the code: `localhost:5432:*:arena:<the password>`. The
web service makes its database and tables at first start. To use another
server, set `ConnectionStrings__Arena` for the web service and `ARENA_TEST_DB`
for the tests, for example `Host=db;Database=arena;Username=arena;Password=...`.

```powershell
dotnet test
dotnet run --project src/Arena.Server              # UDP port 9050, this PC only
dotnet run --project src/Arena.Server -- 9050 --public  # allow other computers
dotnet run --project src/Arena.Api                 # web service on http://localhost:5080
```

**With accounts.** The web service and the game server must share a signing
key. Make one random key, then set it in each terminal before starting either
program:

```powershell
$bytes = New-Object byte[] 32
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
[Convert]::ToBase64String($bytes)        # copy this key
$env:ARENA_TOKEN_KEY = "<the key>"       # in each terminal
```

Without the key, the game server lets everyone in as a guest, and the web
service makes a temporary key of its own (so its tokens won't work in game).
Add `--login-required` to the server to turn guests away.

**Storing match results.** Make a second random key the same way for
`ARENA_SERVER_KEY`, set it in both terminals, and point the server at the web
service:

```powershell
$env:ARENA_SERVER_KEY = "<the second key>"   # in both terminals
dotnet run --project src/Arena.Server -- --api http://localhost:5080
```

`--match-seconds 30` makes matches shorter for trying things out. After
changing the tables in `ArenaDb.cs`, add a migration:

```powershell
dotnet tool restore        # once, for the dotnet ef command
dotnet ef migrations add WhatChanged --project src/Arena.Api --output-dir Data/Migrations
```

**Matchmaking.** With both keys set, start one or more game servers with
`--matchmaking`, each on its own port:

```powershell
dotnet run --project src/Arena.Server -- 9050 --api http://localhost:5080 --matchmaking --name Arena-1
dotnet run --project src/Arena.Server -- 9051 --api http://localhost:5080 --matchmaking --name Arena-2
```

They appear at `http://localhost:5080/servers`. Log in from two or more game
windows and press **Find match**. A matchmaking server turns away anyone the
matchmaker didn't send, guests included. For servers on other machines, add
`--public` and `--address <IP or host name players can reach>`.

**Stats site.** Needs [Node.js](https://nodejs.org) (LTS). With the web
service running:

```powershell
cd site
npm install
npm run dev        # then open http://localhost:5173
```

**Measure it.** Make a test database, start the web service on it in
Release mode, then measure (keys as in [the matchmaking steps](#run-it),
set in every terminal):

```powershell
dotnet run -c Release --project src/Arena.Bench -- seed --db "Host=localhost;Username=arena;Database=arena_bench" --players 10000 --matches 50000
$env:ConnectionStrings__Arena = "Host=localhost;Username=arena;Database=arena_bench"
dotnet run -c Release --project src/Arena.Api
```

```powershell
dotnet run -c Release --project src/Arena.Bench -- read --api http://localhost:5080 --path /leaderboard
dotnet run -c Release --project src/Arena.Bench -- reports --api http://localhost:5080 --players 10000 --concurrency 8
dotnet run -c Release --project src/Arena.Bench -- matchmaking --api http://localhost:5080 --players 10000 --rounds 20
```

To repeat the load test, with the game servers on one logical processor (each step
takes about 40 seconds, and 37 to 65 MB of memory per match):

```
dotnet run -c Release --project src/Arena.LoadTest -- limit --matches 50,100,150 --processors 1
```

Or let bots play real matches on a running game, such as the Docker one:

```
dotnet run -c Release --project src/Arena.LoadTest -- online --api http://localhost:5080 --timeout 240
```

`matchmaking` needs a game server started with `--matchmaking`. The test
players can't log in, so `reports` and `matchmaking` make their tokens with
the shared keys, as the web service would.

**Play it.** `dotnet build` also copies the client libraries into the Unity
project, so build once before opening it.

1. Start the server (above).
2. Open `client/ArenaClient` in Unity 6.3 and press Play, or use
   **Arena → Build Windows Player** and run `Build/ArenaClient.exe`.
3. Start a second copy to see two players. Move with WASD or the arrow keys,
   aim with the mouse, and click or hold Space to shoot.

In game, **P** toggles prediction, **T** toggles smoothing, **M** goes back to
the lobby and **L** logs out.

A built copy also accepts `-server host:port`, `-api http://host:5080`, `-guest`, `-findMatch`, `-prediction off` and `-smoothing off`, plus
`-user name -password pw` (add `-createAccount` to make it first; for test accounts only, as other programs can see command lines),
`-autoMove right` (or `patrol`), `-autoFire` (aim at the nearest player and keep shooting), `-quitAfter 8` and `-screenshot shot.png` for
testing without a keyboard. Each copy logs a smoothness report every second.

## Roadmap

- [x] Shared movement: speed, diagonals, arena walls
- [x] Server loop at a fixed 30 ticks per second
- [x] Network messages (join, input, world update, leave)
- [x] Unity client showing players from the server
- [x] Two players seeing each other move smoothly
- [x] Disconnects and testing with fake lag
- [x] Step 2a: client-side prediction and server reconciliation
- [x] Step 2b: combat (shooting, health, lag-compensated hits)
- [x] Step 3: accounts, matchmaking and leaderboard
  - [x] Part 1: accounts web service (sign-up, log-in, signed tokens)
  - [x] Part 2: game server checks tokens; log-in screen in Unity
  - [x] Part 3: timed matches, results reported to the web service
  - [x] Part 4: matchmaking queue
  - [x] Part 5: skill ratings and leaderboard
  - [x] Part 6: React stats website
  - [x] Part 7: architecture diagram and measurements
- [ ] Step 4: deploy and load test
  - [x] PostgreSQL with migrations and row locks
  - [x] Docker images, built and tested by GitHub Actions
  - [x] Load test with bot players
  - [x] Online setup: HTTPS proxy, limits, tested on GitHub
  - [ ] Online
