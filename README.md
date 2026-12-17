# Arena Netcode

A small online multiplayer arena game, built to learn and show how real-time
game networking works: a server that decides what happens, clients that only
send input, and code that hides network lag.

> **Status:** step 1 in progress. The shared movement rules and the server's
> game loop are done and tested. Networking and the Unity client are next.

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
  .NET Standard 2.1 so the Unity client can run the same code to predict its
  own movement later.

## Project layout

| Folder | What it is |
|---|---|
| `src/Arena.Shared` | Movement rules and constants used by both sides |
| `src/Arena.Server` | Console app that runs the game |
| `tests/Arena.Tests` | Automated tests (xUnit) |

## Run it

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet test
dotnet run --project src/Arena.Server
```

## Roadmap

- [x] Shared movement: speed, diagonals, arena walls
- [x] Server loop at a fixed 30 ticks per second
- [ ] Network messages (join, input, world update, leave)
- [ ] Unity client showing players from the server
- [ ] Two players seeing each other move smoothly
- [ ] Disconnects and testing with fake lag
- [ ] Step 2: client-side prediction and combat
- [ ] Step 3: accounts, matchmaking and leaderboard
- [ ] Step 4: deploy and load test
