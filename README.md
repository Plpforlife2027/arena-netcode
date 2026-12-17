# Arena Netcode

A small online multiplayer arena game, built to learn and show how real-time
game networking works: a server that decides what happens, clients that only
send input, and code that hides network lag.

> **Status:** step 1 done. Unity clients join the server, see each other move
> smoothly, and stay playable on a laggy, lossy connection. Next: client-side
> prediction, so your own movement responds instantly.

![Two players in the arena; your own player has a white ring](docs/two-clients.png)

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
100 ms of extra delay. Other players' delay is hidden, but your own movement
also lags until step 2 adds prediction.

The logic lives in [`Interpolator`](src/Arena.Client/Interpolator.cs), which
reads no clock, so tests feed it exact timings: steady updates, random jitter,
1% clock drift, lost updates and long gaps.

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
| Other players' movement | Moved in 97–100% of frames; the 100 ms buffer never ran dry |
| Player speed with 5% of inputs lost | 5.00 units/s, unchanged (the server keeps using the last keys heard) |
| Key press to your own player moving on screen | 269 ms (ping + 100 ms smoothing + up to two 33 ms waits) |
| Closing a game window | Removed from the server and other screens at once |
| Crash or pulled cable (process killed) | Removed after the 5-second timeout |

Playable, but 269 ms from key press to movement feels sluggish. Step 2's
prediction removes most of that for your own player.

Two things the measurements showed:

- **Timer precision matters.** On Windows a normal wait can oversleep by up to
  15 ms, so the proxy first added ~115 ms instead of 100. It now uses a
  high-resolution waitable timer and stays within about a millisecond.
- **The ping display spikes after loss.** With 5% loss, LiteNetLib's round-trip
  estimate jumps to ~400 ms whenever one of its ping packets is lost, then takes
  about 10 seconds to settle. The real delay doesn't change, which a
  comparison run with no loss and a crashing client confirmed.

## Network protocol

UDP via [LiteNetLib](https://github.com/RevenantX/LiteNetLib). Messages are
hand-written binary, little-endian; the first byte is the message type.

| Message | Direction | Delivery | Contents | Size |
|---|---|---|---|---|
| JoinRequest | client → server | reliable | protocol version | 3 B |
| Input | client → server | unreliable | sequence number, held keys | 6 B |
| Welcome | server → client | reliable | your player id, tick rate | 6 B |
| JoinRejected | server → client | with disconnect | reason (full, wrong version) | 2 B |
| WorldUpdate | server → client | latest only, 30/s | tick, each player's id, position, last input applied | 6 + 16 per player |
| PlayerLeft | server → client | reliable | player id | 5 B |

**Handling bad clients.** Every packet is treated as untrusted. The decoder
rejects anything cut short, oversized, with an unknown type, with extra bytes,
or with NaN or infinite numbers, and never throws; a fuzz test feeds it
50,000 random packets. Inputs that arrive late or out of order are dropped by
sequence number. The server kicks a connection after 10 bad packets, or if it
doesn't join within 5 seconds. It listens only on this PC unless started with
`--public`.

## Project layout

| Folder | What it is |
|---|---|
| `src/Arena.Shared` | Movement rules and constants used by both sides |
| `src/Arena.Shared/Protocol` | Message formats and safe decoding |
| `src/Arena.Client` | Client networking: joins, sends keys 30 times a second, tracks positions. Unity uses it as a DLL |
| `client/ArenaClient` | Unity 6.3 project. Only reads keys and draws circles where the server says |
| `src/Arena.Server` | Console app that runs the game. `GameServer` holds the logic; `LiteNetTransport` is the only part that touches the network |
| `src/Arena.LagProxy` | Tool that adds ping, jitter and packet loss between clients and the server |
| `tests/Arena.Tests` | 121 automated tests (xUnit), including the server and client talking over real UDP through the lag proxy. Real-network tests run one at a time so their timings stay accurate |

## Run it

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet test
dotnet run --project src/Arena.Server              # UDP port 9050, this PC only
dotnet run --project src/Arena.Server -- 9050 --public  # allow other computers
```

**Play it.** `dotnet build` also copies the client libraries into the Unity
project, so build once before opening it.

1. Start the server (above).
2. Open `client/ArenaClient` in Unity 6.3 and press Play, or use
   **Arena → Build Windows Player** and run `Build/ArenaClient.exe`.
3. Start a second copy to see two players. Move with WASD or the arrow keys.

A built copy also accepts `-server host:port` and `-smoothing off`, plus
`-autoMove right` (or `patrol`), `-quitAfter 8` and `-screenshot shot.png` for
testing without a keyboard. Each copy logs a smoothness report every second.

## Roadmap

- [x] Shared movement: speed, diagonals, arena walls
- [x] Server loop at a fixed 30 ticks per second
- [x] Network messages (join, input, world update, leave)
- [x] Unity client showing players from the server
- [x] Two players seeing each other move smoothly
- [x] Disconnects and testing with fake lag
- [ ] Step 2: client-side prediction and combat
- [ ] Step 3: accounts, matchmaking and leaderboard
- [ ] Step 4: deploy and load test
