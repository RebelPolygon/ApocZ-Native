# Known issues from the original

Bugs that players reported in the Xbox 360 release of ApocZ (2014 to 2016), on fan sites and the official forum,
and where each one stands in ApocZ Native. For the fixes the unreleased v1.3 promised, see
[v1.3 goals](v1.3-goals.md).

## Fixed in ApocZ Native

**Character appearance not saved.** Skin and clothes reset at every launch. ApocZ Native saves them in
`profile.json`, next to the game saves (a v1.3 promise).

**"Code 4" from too many tents.** "Code 4" is the Xbox's message for any crash. More than 8 tents or 192 items in
tents corrupted the save: a 9th tent lost every stored item, and past 255 items the count wrapped around. ApocZ
Native enforces the v1.3 limits (8 tents, 192 items) and repairs over-full saves when it loads them.

**Tent items stored twice.** With two tents close together, an item put in one was stored once for each, so it
came back duplicated. It is now stored once.

**"Deploying Tents" stuck on screen (multiplayer).** If another player dropped an item into your tent while you
were joining, one of your own saved items was skipped: it vanished from the tent and the message never cleared.
It now clears. See [v1.3 goals](v1.3-goals.md#the-deploying-tents-message).

**Infinite or over-capacity ammo.** Reloading counted the rounds already in the magazine twice when an ammo item
couldn't fill it, so repeated reloads made ammo. The shotgun also kept loading shells from an empty ammo item.
Both are fixed. Reports about reloading in a vehicle with a gun drawn, or reloading and then pressing
Back, go through the same reload.

**Invisible axe swing.** Swinging the axe or punching just after you started to sprint showed no first-person
swing, though the hit still landed. The swing now plays during the sprint blend too.

**Shadow circle at low sun.** With the sun low, a sharp circle of lit ground appeared around the player, because
the shadows cut off hills and trees too far towards the sun. The shadows now include them.

**Shadows of distant characters detached from their feet.** Beyond a few metres, a zombie's or player's shadow
started a step away from their feet, further with a low sun. The original compares the distant shadow map with a
large depth offset. At High and Ultra shadow quality the offset is much smaller, so shadows meet the feet; Console
keeps the original.

**No brightness setting.** Nights could be too dark to see. The game had a brightness value, on a menu it never
showed; ApocZ Native's Settings screen sets it (**Settings → Graphics → Brightness**).

**Tents lost when the host changed (multiplayer).** Tents dropped when the session moved to a new host, reset when
the host left, or vanished from the save later. Tents now survive host changes; see
[v1.3 goals](v1.3-goals.md#tent-spawning).

**Characters lost to a damaged save.** A save cut short or garbled loaded as a fresh character at a new spawn
point, losing position, stats and tents without a word; the game empties the file before writing it, so a crash or
power cut at that moment was enough. One unknown item in the inventory stopped the load there, dropping every item
after it, with the raw error on screen. ApocZ Native writes each save to a temporary file first and keeps the
previous save as a backup (`.bak`, next to it). A damaged save loads its backup instead, and a damaged item is
removed on its own, so the rest of the inventory and tents still load; either way the game says so.

**Camera flying in when entering a vehicle.** In single-player, the camera swept in from wherever it last was,
often from under or across the map, for about a second. It now starts behind the vehicle, as it always did online.

**Getting out of a vehicle lands you far away.** The original put you about 5 m (17 ft) to the left of the
vehicle, sometimes on a dumpster or against a wall. ApocZ Native picks the first clear spot on the left, the right,
behind or in front, and keeps you out of the path of a vehicle that is still rolling. Set
`APOCZ_ORIGINAL_VEHICLE_EXIT=1` to get the original behaviour.

**Pressing X near a vehicle teleports you to it (multiplayer).** A passenger's position stayed where they got in,
so other players saw them snap back there and then jump to the car when they got out. Passengers now move with
their vehicle. This was the bug that held v1.3 back; see [v1.3 goals](v1.3-goals.md#the-vehicle-bugs-that-held-v13-back).

**Vehicles broken for joining players (ApocZ Native's own bug).** On modern .NET, FNA's `NormalizedByte4` (a
compact format the game uses to send vehicle directions) turned negative values into 0. A car facing some
directions reached joining players with a wrong or zero direction, which made its position invalid. ApocZ Native
now packs those values itself; FNA stays unmodified.

**Low frame rate, low resolution, short draw distance, coarse shadows.** ApocZ Native's Settings screen adds frame
rate with smooth interpolation, 3D resolution, draw distance and shadow quality. See [settings](settings.md).

## Still open (single-player)

**Other "Code 4" crashes.** Besides tents, players hit "Code 4" with only 3 tents, after slipping into a building
with a lot stored in tents, while driving, and after the "modified save data" warning. The causes aren't known.

**Status or inventory lost, or respawning without cause.** Listed as fixed in v1.2, but still reported afterwards.
Not fixed.

**"Connect" removes a vehicle's wheels.** Reported once; not reproduced.

**Faster running by clicking the stick while turning.** Reported on the forum; on keyboard that would be Shift
while turning. Not yet checked.

**Zombies floating.** Zombies far from the player skip collision with the ground. Distance mostly hides it, but a
longer draw distance makes it easier to see. Not fixed.

**Clipping into houses.** Gaps in the buildings' collision let players walk into walls. Not fixed.

**Zombies spawning inside buildings, or hitting from out of reach.** Not fixed.

**Sound range.** Long-range sniper shots are silent, and a vehicle crash can be heard anywhere on the map (which
matters only in multiplayer). Not fixed.

## Still open (multiplayer)

These were reported on Xbox Live. ApocZ Native has no fix for them yet, and whether each still happens in LAN
play hasn't been checked.

- **Host migration regenerating the world.** Changing host could rebuild the world from scratch.
- **Desync.** Players popping in and out, zombies standing idle, loot floating in the air.
- **Vehicle state not shared.** Wheels, fuel and tyres could differ between players: the player who fitted a
  wheel saw 4, others saw 3.
- **Vehicles floating or sinking.** After a desync, vehicles could float or sink, and stop when someone joined.
- **One host driving two cars.** A host could drive two parked cars at once.
- **Other multi-passenger problems.** Beyond the teleport (fixed above), vehicles with several passengers had
  other glitches.
- **Passengers see the driving prompts.** The on-screen prompts show Steer, Forward and the rest to passengers
  too.
- **Invisible players.** Players could turn invisible after using or dying in a vehicle.
- **Floating blood.** Hitting the spot where another player died sprays blood until they respawn. The cause isn't
  confirmed.
- **Loot duplication.** Hopping between sessions could duplicate loot.
- **Clan invite crash.** Accepting a clan invite as a player left could crash the game.
- **Server list freeze.** The server list could freeze.

## Left as the original (design choices)

These are the game as it shipped, not bugs. ApocZ Native leaves them as they are; anything changed here would be
an option, with the original as the default.

- Slow walking.
- Most buildings can't be entered.
- A fixed 2,000 zombies, and loot that doesn't respawn.
- A strong starting axe.
- Every car has four tyres (since v1.2).
- The inventory can't be rearranged.
- The game becoming "too easy" late on.
