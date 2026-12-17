# Arena Netcode

A small online multiplayer arena game, built to learn and show how real-time
game networking works: a server that decides what happens, clients that only
send input, and code that hides network lag.

> **Status:** step 1 in progress. Two Unity clients can join the server and see
> each other move. Smoothing between server updates is next.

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
| `tests/Arena.Tests` | 95 automated tests (xUnit), including the server and client talking over real UDP |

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

A built copy also accepts `-server host:port`, plus `-autoMove right`,
`-quitAfter 8` and `-screenshot shot.png` for testing without a keyboard.

## Roadmap

- [x] Shared movement: speed, diagonals, arena walls
- [x] Server loop at a fixed 30 ticks per second
- [x] Network messages (join, input, world update, leave)
- [x] Unity client showing players from the server
- [ ] Two players seeing each other move smoothly (they see each other; smoothing is next)
- [ ] Disconnects and testing with fake lag
- [ ] Step 2: client-side prediction and combat
- [ ] Step 3: accounts, matchmaking and leaderboard
- [ ] Step 4: deploy and load test
