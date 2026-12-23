# Running it

Everything needed to play, test and measure the project. The short version is in
the [README](../README.md).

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
adding `--volumes` deletes the data too. [`.env.example`](../.env.example) shows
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
Release mode, then measure (keys as in the matchmaking steps above,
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

![Two players in the arena; your own player has a white ring](two-clients.png)

In game, **P** toggles prediction, **T** toggles smoothing, **M** goes back to
the lobby and **L** logs out.

A built copy also accepts `-server host:port`, `-api http://host:5080`, `-guest`, `-findMatch`, `-prediction off` and `-smoothing off`, plus
`-user name -password pw` (add `-createAccount` to make it first; for test accounts only, as other programs can see command lines),
`-autoMove right` (or `patrol`), `-autoFire` (aim at the nearest player and keep shooting), `-quitAfter 8` and `-screenshot shot.png` for
testing without a keyboard. Each copy logs a smoothness report every second.
