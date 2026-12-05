# Networking

How multiplayer works in ApocZ Native: what the game itself sends and expects, and how `ApocZ.Net` carries it
between machines. For hosting, joining, ports and firewall rules as a player, see [multiplayer](multiplayer.md).

## Overview

The original's online play used XNA's networking API (`Microsoft.Xna.Framework.Net`) over Xbox Live, plus a few
gamer-services calls for the player's name and sign-in. Xbox Live is gone, and the stub FNA ships for that API
hung the game as soon as the "XBox Live" menu opened ([how-it-works](how-it-works.md) tells that story).

ApocZ Native ships its own implementation of that API, **ApocZ.Net** (`src/ApocZ.Net`), written from scratch. At
install, the relinker points the game's references to XNA's networking and gamer-services types at it, so the
game's own networking code runs unchanged. The main menu's "XBox Live" entry is relabelled **Multiplayer**.

Today ApocZ.Net covers play on the local network and joining a host by its address.

## How the game networks

### Sessions

- A session holds up to 15 players, one per machine.
- The host creates it and starts the game at once: there is no lobby. Joining a game in progress and host
  migration are always on.
- Every session carries the game's build number and two fixed flags as session properties. The game searches
  with the same values, so only identical builds see each other.
- The game searches for sessions when the Multiplayer menu opens and again about every 10 seconds, and re-reads
  each listed session's player count and ping about once a second.
- When the host's own player joins, the host builds a fresh world: world items, every zombie, and 5 vehicles.
  The world itself is never saved.
- Each player's inventory, character and tents are saved on their own machine, under their name and apart from
  single-player saves. Their tents are put back into the host's world every time they join.
- When a player leaves, everyone removes that player's tents, takes them out of any vehicle, and drops them from
  their team.

### Topology and authority

The game expects a **full mesh**: every machine can send to every player. Each machine sends its player state to
every other player one by one, not through the host, and team invitations go from player to player.

The host decides:
- world items: who gets an item that two players reach for, and the ids of new items;
- the world download for each joiner;
- vehicle seats;
- zombies: the host simulates every zombie within range of any player and sends their state changes;
- relaying damage, deaths, respawns and appearance to everyone.

Each player decides:
- their own movement and animation;
- hits from their own shots (the shooter works out the damage and sends it to the host to relay);
- their own death and respawn, inventory, character and tents.

The driver's machine simulates a vehicle and streams it to the host, which passes it on. Other machines only
interpolate zombies, and report which zombies they can see so the host's zombies can target them. A zombie's
death can start on any machine; it is re-sent about every second until the other side confirms it. There is no
anti-cheat: the game trusts every player.

### The join download

When a player joins, the host sends them the world, a little every tick, in this order:

1. "Reset your world" together with the time of day.
2. The vehicles, one per tick.
3. The world items.
4. "Deploy your tents": the joiner starts dropping its saved tents and their contents into the world.
5. The zombies, in batches of up to 33.
6. "Done": the joiner's "Syncing With Server" overlay goes away.

Every message of the download is broadcast to every player, with the joiner's Id inside; the others ignore it.
The zombie batches are sent unreliably, as they were on the Xbox.

The original sent 2 items a tick and one zombie batch a second, so a join took more than a minute. ApocZ Native
sends them faster (see [Fixes outside ApocZ.Net](#fixes-outside-apocznet)).

### Host migration

When the host changes, every machine shows "Host Migrating..." for 6 seconds. During that time local input is
overridden, saves are held back and world downloads pause. Players are matched to the new host by name.

- If the new host had finished its own download, it carries on with the world it already has.
- If it hadn't, it builds the world from scratch and sends a download to every other player.
- Players still in the middle of their own download ask the new host to start it again.

### Send rates

The game counts every interval in **ticks**, and runs 30 ticks a second. ApocZ Native keeps the simulation at 30
ticks a second at any frame rate, so the game sends at the original rates:

| What | How often |
|---|---|
| Player state, to each other player | every 8 ticks (3.75 a second) |
| Player position, with the state | every 3rd state (1.25 a second) |
| A driven vehicle | every tick |
| A wandering zombie / a hunting zombie | about every 8 s / every 1 s |
| Ping to the host | about every 10 s |
| Time of day, appearance | every 30 s |

### Messages

Every message starts with a one-byte type, 100 to 154. `APOCZ_NET_LOG` counts messages by this number.
Delivery uses XNA's options: **Reliable** (always arrives), **InOrder** (may be lost; late ones are dropped),
**ReliableInOrder** (both). "Rides along" means the message is written into a shared buffer without a send of its
own, and leaves with that machine's next send.

| Id | Message | From → to | Delivery |
|---|---|---|---|
| 100 | Player state | each player → each other player | InOrder |
| 101 | Player position | sent with 100 | InOrder |
| 103 | Damage from a zombie | host → all | rides along |
| 104 | Reset world (download start) | host → all | ReliableInOrder |
| 105 | World item (download) | host → all | ReliableInOrder |
| 106 / 107 | Pick-up request / granted | player → host / host → all | ReliableInOrder |
| 108 / 109 | Drop an item or tent / dropped | player → host / host → all | ReliableInOrder |
| 111 | Download done | host → all | ReliableInOrder |
| 112 | Deploy your tents | host → all | ReliableInOrder |
| 113 / 114 | Seat request / seat granted | player → all / host → all | ReliableInOrder |
| 115 | Leave a seat | player → host → all | ReliableInOrder |
| 116 | Vehicle movement | driver → host → all | InOrder |
| 117 | Vehicle wheels, fuel, damage | driver → host → all | InOrder |
| 118 | Vehicle (download) | host → all | ReliableInOrder |
| 119 | Zombie batch (download) | host → all | InOrder |
| 120 / 121 | Zombie position / route | host → all | InOrder |
| 122 / 126 | Zombie state / area | host → all | rides along |
| 124 / 128 | Zombie death / confirmation | any → host → all | Reliable, re-sent |
| 125 | Zombie in sight | player → host | rides along |
| 129 / 130 | Player damage | player → host → all | mixed |
| 132 / 133 | Death / respawn | player → host → all | mixed |
| 134 | Time of day | host → all | with 104; rides along |
| 135 | Appearance | everyone → all | ReliableInOrder at join |
| 146 | Restart my download | player → new host | ReliableInOrder |
| 149 | Ping | player → host → all | InOrder |
| 151–153 | Team invite, accept, remove | player → player | ReliableInOrder |

The other numbers in the range are never sent.

### What a transport must keep

The game relies on details of XNA's behaviour. ApocZ.Net reproduces them rather than "fixing" them:

- **One send arrives as exactly one receive.** The host reads only the first message in each received unit
  (other players read them all), so messages that ride along reach the host only when they happen to come first.
  Merging two sends into one receive, or splitting one, would change what the host sees.
- **Broadcasts come back to the sender.** A send with no recipient also reaches the sending machine; the host
  skips its own.
- **Sending empties the writer.** The game checks the writer's length to decide whether anything is left to send.
- **Receiving replaces the reader's contents** with exactly one message, at position 0.

## ApocZ.Net

### The API surface

ApocZ.Net implements the parts of XNA's API the game and the port use, with the same names and signatures:

- **Sessions:** `NetworkSession` (`Find`, `Create`, `BeginJoin`/`EndJoin`, `Update`, `Dispose`, the gamer lists,
  `Host`, `IsHost`, `FindGamerById`, the `GamerJoined`, `GamerLeft`, `HostChanged` and `SessionEnded` events),
  `AvailableNetworkSession` and its collection, `QualityOfService`, `NetworkSessionProperties`.
- **Gamers:** `NetworkGamer` and `LocalNetworkGamer` (`SendData`, `ReceiveData`, `IsDataAvailable`).
- **Messages:** `PacketWriter` and `PacketReader`.
- **Gamer services:** `Gamer`, `SignedInGamer`, `GamerCollection` (with its nested struct enumerator, which the
  game's compiled code names directly), `GamerPrivileges`, `GamerPresence`, `Guide`, `GamerServicesComponent`,
  `GamerServicesDispatcher`.

There is one signed-in player. Their name (`Gamertag`) comes from the name chosen on the Set Character screen,
and the game names its online saves after it. They are always "signed in to Live" with online sessions allowed,
the trial mode is off, and the `Guide` calls do nothing.

### Threads and events

The game calls ApocZ.Net from its simulation thread. Socket threads never touch session state: they queue work,
and `NetworkSession.Update()` applies it on the caller's thread, which is where every event is raised. Work is
applied in arrival order, and a player's link starts delivering only once their `GamerJoined` is queued, so no
message from a player arrives before that player's `GamerJoined`.

`Find` never blocks for long. The first call after a pause sends queries and waits 100 ms; after that it reads a
cache that a background thread keeps fresh. `Create` is instant and local. `BeginJoin` connects on a background
task, which the game polls through `IsCompleted`.

### Gamers and Ids

- **Ids run from 1 to 254.** The host is 1, and each joiner gets the next one; an Id is never reused within a
  session. The game uses 0 for "nobody" (an empty vehicle seat, an unowned tent) and 255 as a marker, so a
  player with either would break it.
- **The local player's Id is valid as soon as `Create` or `EndJoin` returns.** The game reads it straight away.
- **`AllGamers` is in join order**, host first. On a joiner, it holds only the joiner at first; each other player
  enters it when their `GamerJoined` is raised, during the first `Update()`: the host first, then the others in
  join order, then the joiner itself. The game updates every listed player before it calls `Update()`, and
  expects `GamerJoined` to have attached a player object to each.
- **The host's own `GamerJoined` is raised as soon as the game subscribes**, right after `Create`. The game
  attaches its player in that handler, and the player can spawn before the first `Update()`.
- **`Host` is the very `LocalNetworkGamer` the game sends through** when this machine hosts, and `Host` and
  `IsHost` are already switched when `HostChanged` is raised: the game sends to the new host from inside the
  event.

### Transport

Each copy of the game opens a TCP listener and a UDP socket on the same port: the first free one from 31416 to
31431 (so up to 16 copies can run on one machine), or `APOCZ_NET_PORT`. Every machine in a session keeps one TCP
connection to every other, a full mesh as the game expects.

- **TCP** carries the join handshake, heartbeats, chat and the game's reliable messages. Frames are
  `[u32 length][u8 kind][body]`. A game message is `[sender Id][options][message]`.
- **UDP** carries discovery and the game's unreliable messages. Datagrams are `[u32 "APZ1"][u8 kind][body]`. A
  game datagram adds the session's 64-bit id, the sender's Id, the options byte and a 16-bit sequence number;
  a batch datagram carries several messages, each with its own options, sequence and length.

"APZ1" is the protocol version: copies with a different one don't see each other. **InOrder** messages are
numbered per sender, and one older than the last delivered is dropped. An unreliable message too large for a
datagram (over 60,000 bytes) goes over TCP instead. The high bit of the options byte marks a compressed message
(see [Efficiency](#efficiency)).

### Discovery

While the game is looking for sessions, a background thread sends a small query every 1.5 seconds to:
- every game port (31416–31431) on this machine (loopback);
- the same ports on the broadcast address of each network this machine is on;
- every **known address**: the addresses added with **Multiplayer → Add Address** (saved in `settings.json` under
  `Network.Addresses`) or given in `APOCZ_JOIN`. An address without a port is asked on all 16 game ports.

A host that is accepting players answers with its session id, player count, open slots, port, session properties
and host name, and echoes the query's timestamp; the round trip becomes the ping in the game's list. Sessions are
keyed by their id, so a host seen both on loopback and on the LAN is listed once. An entry expires after 6
seconds without an answer, and the queries stop 15 seconds after the game last asked.

Asking each game port, instead of one shared discovery port, means nothing has to share a port: the classic
shared-port design received nothing on a Linux desktop with a firewall. Host names are looked up at most once a
minute. Addresses are IPv4 only.

### Joining and the mesh

1. The joiner connects to the host and sends **Hello**: the protocol version, the session id, its name and its
   port.
2. The host checks the version, that the session is still open, that there is room, and that nobody in it has
   the same name (names are compared without case; the game tells players apart by name). If anything fails it
   answers **Reject** with a reason, which ApocZ.Net logs; the game shows "Could Not Join".
3. Otherwise the host answers **Welcome**: the joiner's Id, its place in the join order, and every member with
   their Id, name, address, port, join order and whether they are host.
4. The joiner connects to every other member and introduces itself (**PeerHello**, answered by **PeerAck**). A
   member the host sees on its own machine is reached at the host's address.
5. The join succeeds only when every link is up. Each connection gets 3 seconds, and each answer 5.

Each member raises `GamerJoined` for the newcomer at the first `Update()` after its connection arrives.

### Leaving, timeouts and host migration

- `Dispose()` sends **Leave** on every link and closes them; the others raise `GamerLeft`.
- A background timer sends a ping on every link each second, even while the game is busy. A link that has heard
  nothing for 10 seconds is closed, and that player leaves.
- If the host leaves, every machine picks the same new host without voting: the remaining player who joined
  earliest, since all have the same member list. Each raises `GamerLeft` for the old host, then `HostChanged`.
  The session keeps its id, and the new host starts answering discovery.
- If host migration is off, losing the host ends the session (`SessionEnded`, "host ended session").

### Private sessions

A private session (`ApocZ.Net.Privacy`) has a six-character code from an alphabet without look-alikes (no 0, O, 1,
I or L). Discovery queries end with the codes the player has entered, and a private host answers only a query that
holds its code, so it is missing from other lists. **Hello** carries the same codes, and a private host answers
**Reject** ("That session is private") without its code. **Welcome** ends with the code, so every member knows it
and a member that becomes host keeps answering and refusing the same way. Messages from older copies, which end
before the codes, read as "no codes".

### Voice

Vicinity voice chat (`ApocZ.Compat.VoiceChat`) sends 20 ms frames, unreliably, straight to every other member
(`ApocZ.Net.Voice`): a UDP datagram of its own kind, `[u64 session][u8 sender Id][u16 sequence][frame]`, outside the
game's messages. The frame's first byte says how it is encoded: 16-bit PCM at 48 kHz (Uncompressed), Opus at
32 kbit/s full band (Modern), or Opus at 8 kbit/s narrow band (Classic), using Concentus, a C# port of Opus. Datagrams
from outside the session or from non-members are dropped; received frames queue until the main thread plays them.

Each talker gets its own stream (`DynamicSoundEffectInstance`), started once 60 ms are queued to ride out jitter.
Everything positional is done on the samples and the stream's volume and pan, so FNA stays unmodified:
- full volume within 1000 units, linearly down to silence at 9144 (100 yards);
- a floor of 0.7 for party members (`ClanCls.IsInClan`), and silence for a talker whose player can't be found;
- pan from the talker's side relative to the listener's facing;
- a low-pass and -4 dB when `LevelOutside.RayCast` finds the level's collision between them (every 250 ms);
- a 100 ms echo, mixed in with distance.

### Chat

Text chat isn't part of XNA or the original. It travels on ApocZ.Net's own channel: a TCP frame sent reliably to
every other player, up to 120 characters, never seen by the game's message handling. `ApocZ.Net.Chat` raises each
line during `Update()`, and `ApocZ.Compat.ChatBox` shows it in the game's message list and draws the input line.

## Efficiency

The game's steady traffic is small, about 1 KB/s per player. The bursts come from the join download. ApocZ.Net
reduces traffic without changing a byte of what the game sends or receives; `APOCZ_NET_PLAIN=1` turns all of it
off for comparison.

- **Per-tick batching.** Sends wait until the next `Update()`, which the game calls once a tick. Then, per
  machine, the reliable messages go out in one TCP write, and the unreliable ones are packed into datagrams of at
  most 1,200 bytes (small enough never to need IP fragmentation). Each message still arrives as its own receive.
- **The download goes only to the joiner.** A broadcast that consists entirely of world-item records (type 105,
  20 bytes each) or zombie records (119, 18 bytes each), all naming the same player, is sent to that player only.
  Anything else still goes to everyone, as the game sent it.
- **Lossless compression.** A message of 128 bytes or more is deflated, and sent that way if it saves at least
  15%; the receiver restores the exact bytes. A run of world-item or zombie records is first regrouped field by
  field (every record's first byte, then every second byte, and so on). That puts like values side by side: the
  type and recipient bytes collapse, and the floats' exponent bytes line up. The low bytes of a float are close to
  random, which limits how far positions compress.
- **Rounded zombie positions in the download.** Zombie positions in the join download are rounded to whole units
  before packing, at most half a unit (about 1.3 cm) off on each axis. The game's own zombie updates keep only
  whole units (truncated) and no height, so each zombie snaps to the game's own rounding at its first update
  anyway. Whole-number floats compress far better. `APOCZ_NET_ROUND=0` sends them exactly.

Measured results, original behaviour (`APOCZ_NET_PLAIN=1`) against ApocZ Native:

| Measurement | Original | ApocZ Native |
|---|---|---|
| 3 players, 170 s, host upload (batching and routing) | 191 KB | 144 KB (−25%) |
| Same run, upload's busiest 5 s at the host | 74 KB | 38 KB (−49%) |
| Same run, first joiner's download | 132 KB | 86 KB (−35%) |
| 2 players, 2 min, host upload (batching and compression) | 66.7 KB | 55.5 KB (−17%) |
| Same run, upload's busiest 5 s | 35.7 KB | 24.2 KB (−32%) |
| One batch of 33 zombies | 594 B | about 380 B |
| One batch of 8 world items | 160 B | about 127 B |

With rounding, zombie records come out about 60% smaller instead of 35%. Measured on a real join, 1,928 rounded
positions moved by 0.47 units on average and 0.81 at most, with no visible difference in play.

Sending zombie updates only to players near each zombie was considered and left out: they are about 2% of the
host's traffic, and players draw far zombies out to 20,000 units, so the radius would have to be about that large,
where it almost never applies.

## Smoother remote players

Between position updates (1.25 a second), the game moves another player's target along their facing at their
"speed", which it sends as a whole number: 3.6 units a tick is predicted as 3. Each position update then snapped
the target forward. Measured tick by tick on a player walking a circle, the drawn player stepped 3 units a tick
with a 14-unit lurch every 24 ticks.

`ApocZ.Compat.RemoteMotion`, hooked in by the relinker (`PatchRemoteMotion`), adds no traffic:
- It measures each player's velocity from consecutive position updates (4 to 90 ticks apart), turned by half
  their turn over that interval so it points along their current heading, and blended with the previous
  estimate.
- Between updates it runs the target ahead from the last known position along that velocity, turning with the
  player (an arc), for at most 36 ticks (1.2 seconds).
- It carries each correction as an offset that fades by 15% a tick, mostly gone within half a second, instead
  of jumping.
- When the player's state says they stopped, the target stops too. That can briefly overshoot; the next update
  eases it back.

The game's own follower then moves the drawn player towards the target, as before.

| | Before | After |
|---|---|---|
| Step per tick | 3, with 14-unit lurches | 3.3 to 4.2 units |
| Standard deviation | 2.3 | 0.23 |
| Largest step | 14 | 4.8 |

## Fixes outside ApocZ.Net

Some multiplayer problems sit in the game's own code, or in how it runs on modern .NET. They are fixed by the
relinker and `ApocZ.Compat`:

- **Vehicle directions on modern .NET.** The game packs vehicle directions with FNA's `NormalizedByte4`, which
  relied on a negative number wrapping when converted to an unsigned integer. Since .NET 9 it gives 0, so a car
  facing a negative direction reached joining players with a zero direction and a NaN position. The game's
  constructions of that type now go to `ApocZ.Compat.PackedFix`; FNA stays unmodified.
  See [known-original-issues](known-original-issues.md).
- **Passengers follow their vehicle** (`VehicleSeats` in `VehicleExit.cs`). A passenger's own position stayed
  where they got in, so others saw them snap back there: the "vehicle teleport" that held back v1.3. Every tick,
  a local passenger's position now follows the vehicle. See [v1.3 goals](v1.3-goals.md).
- **Tent deploy.** If another player dropped an item into your tent while yours were being deployed, the
  original skipped one of your own items, which vanished and left "Deploying Tents" on screen. Items the host
  has already confirmed are now skipped instead (`TentLimits.Deploy`). See [v1.3 goals](v1.3-goals.md).
- **Tents through host changes** (`TentMigration`, `Relinker.TentMigration.cs`). Every world item received raises
  the item-id counter to at least its id, and a machine that becomes host adds a margin of 512, so the new host
  never gives out an id already in use. "Reset your world" marks the player as syncing, and the tent save is refused
  until the saved lists are loaded again. Removing a saved tent also needs its kind and place to match. After any
  player leaves, once the migration overlay is over, each machine checks its own saved tents and contents against
  the world: present ones keep their ids, late confirmations are claimed, missing ones are deployed again (and a
  second pass follows 5 s later). A download that starts again first removes that player's tents on the host.
- **A faster join download** (`Relinker.Network.cs`). The host sends 8 world items a tick instead of 2, and a
  zombie batch every other tick instead of once a second: about 240 items and 500 zombies a second. "Syncing With
  Server" takes a few seconds instead of about 80.

## Testing

- **`ApocZ-Native dev-net-selftest`** runs three sessions in one process over loopback, each on its own port. It
  checks discovery and build filtering, joining, the mesh, Ids, event order, delivery options, loopback,
  compression, chat, leaving, host migration and finding a session by address.
- **Several copies on one machine.** `APOCZ_NET_AUTO=host` and `APOCZ_NET_AUTO=join` drive the menus to create
  or join a session on their own. On Linux, give each copy its own `XDG_DATA_HOME` (saves and player name) and
  `XDG_CONFIG_HOME` (`settings.json`), and pick a different name for each.
- **`APOCZ_NET_LOG=1`** logs, every 5 seconds, how many messages of each type were sent and received, and the
  bytes, datagrams and TCP writes on the wire. ApocZ.Net's own events (joins, leaves, host changes, refused
  connections) are always logged with a `[net]` prefix.

The full list of switches is in the [developer guide](developer.md).

## Not yet

Internet play without port forwarding, a dedicated server, and IPv6.
