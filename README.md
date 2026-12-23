# Arena Netcode

[![Checks](https://github.com/Plpforlife2027/arena-netcode/actions/workflows/checks.yml/badge.svg?branch=main)](https://github.com/Plpforlife2027/arena-netcode/actions/workflows/checks.yml)

An online multiplayer arena shooter built to stay playable on a bad connection.
The server decides everything, and the client hides the network lag.

![The same game twice, side by side. With the network fixes off, your player reacts late and every shot misses. With them on, it reacts at once and the shots hit.](docs/netcode.webp)

*Both sides get the same key presses and the same simulated connection: 100 ms
ping, with 5% of packets lost. A script presses the keys and always aims at the
target as that side's screen shows it.*

## What the network code does

| Problem | Fix | Before | After |
|---|---|---|---|
| Your player reacts late | **[Prediction](docs/how-it-works.md#instant-own-movement-client-side-prediction):** the client moves you at once, and corrects itself if the server disagrees | 245–279 ms | **6–43 ms** |
| Shots miss moving targets | **[Lag compensation](docs/how-it-works.md#shooting-lag-compensation):** the server checks each shot against what the shooter saw | 4–9% hit | **96–100% hit** |
| Other players jump around | **[Interpolation](docs/how-it-works.md#smooth-movement-interpolation):** others are drawn 100 ms in the past, blended between updates | move in 16% of frames | **100% of frames** |

The first two were measured with 100 ms ping, ±10 ms jitter and 5% packet loss,
the third with two game windows on one PC. Clients only send the keys they hold,
so a modified client can't teleport or speed up.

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

- **Game server** (C#, .NET 10): 30 updates a second over UDP, with a hand-written
  binary protocol.
- **Game client** (Unity 6): runs the same movement code as the server.
- **Web service** (ASP.NET Core, PostgreSQL): accounts, a matchmaker that groups
  players of similar skill, and Elo ratings.
- **Stats site** (React, TypeScript): leaderboard, players, matches and live servers.
- **Docker and GitHub Actions:** every push runs 377 C# tests and 25 site tests,
  then starts everything in containers, where bots play a real match.

![The leaderboard and live game servers](docs/site-leaderboard.png)

## How much it can take

- **One processor thread runs 175 matches (700 players)** at full speed on my PC
  (Ryzen 7 7800X3D). The [load test](docs/how-it-works.md#load-test) uses bots that
  run the real client code, and it found two bugs, now fixed.
- **The web service stores and rates 4,500 matches a second**, with 10,000 players
  and 50,000 matches in the database
  ([measurements](docs/how-it-works.md#measurements)).

## Try it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Unity 6.3.

```powershell
dotnet build                             # also copies the client code into the Unity project
dotnet run --project src/Arena.Server    # start the game server
```

Then open `client/ArenaClient` in Unity, press Play and choose to play as a guest.
Move with WASD, aim with the mouse and click to shoot. Press **P** to turn
prediction on or off, and **T** for interpolation.

It runs on your own PC; there is no public server. [Running it](docs/running.md)
covers a second player, accounts, matchmaking, Docker and the tests.

## Read more

- [How it works, in detail](docs/how-it-works.md): every part, the reasons behind
  it, the measurements and the known gaps
- [Running it](docs/running.md)
