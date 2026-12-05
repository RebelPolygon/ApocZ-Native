# Rendering

How ApocZ Native draws the game: frame rates above 30 without changing the game's speed, interpolation, output
and 3D resolution, draw distance, shadow quality, anisotropic filtering, field of view and brightness.
Player-facing descriptions of the options are in [settings.md](settings.md); test switches and measuring tools
are in [developer.md](developer.md).

Runtime code lives in `src/ApocZ.Compat/` (`FrameSync.cs`, `Interpolation.cs`, `VirtualScreen.cs`,
`DrawDistance.cs`, `Shadows.cs`, `TextureFiltering.cs`); the patches that route the game's code there are in
`src/ApocZ.Installer/Relinker.*.cs`.

## How the engine runs

### Threads

The game splits its work over several threads:

- **Main thread.** XNA's game loop (FNA's `Game.Tick`). It runs the menus before a level is loaded and draws
  every frame.
- **Simulation thread** (`LevelBaseMenu.UpdateThreadNew`). One pass is one **tick** of the world: input, the
  menus shown inside a level, players, zombies, culling, particles, terrain and vegetation lists, networking
  and audio. It starts once the first level is preloaded and keeps running for the whole session, main menu
  included: the level stays loaded behind the menus.
- **Ragdoll thread** (`LevelGame.UpdateThreadPhysics`). Steps the ragdolls of the local and network players,
  once per tick, when the simulation asks.
- **Loading threads.** Load a level and draw the loading screen.

### The two-slot frame queue

The simulation and the renderer meet in a queue of two slots. Everything the renderer needs is kept twice,
once per slot: the camera, zombie and vehicle transforms, animation poses, draw lists, particle vertices,
lights (about 85 arrays). The simulation computes a tick into a free slot, marks it full and waits for the
other slot to be free. The renderer draws a full slot and frees it. While the renderer draws slot A, the
simulation writes slot B.

### How the game was tied to 30 fps

On the Xbox the main loop ran at a fixed 30 Hz, and every frame drew one full slot and freed it. A freed slot
let the simulation run one more tick, so there was exactly one tick per frame. Uncapping the loop would make
the whole game faster: at 120 fps, four times too fast. When the console couldn't keep up, the game slowed
down instead of dropping frames.

Two more things assumed 30 fps:

- The simulation read its time step from the main loop (`currentTimeStep`, `currentEleapsedTime`), which only
  equals one tick when the loop runs at 30 Hz.
- Some draw code stepped timers once per frame: water scrolling, HUD fades, muzzle flashes, menu animations.

A frame that found no full slot skipped the 3D pass and re-posted the previous picture.

## High frame rates

### The simulation stays at 30 ticks a second

`DrawLevel`'s "is the slot full?" test is replaced by `FrameSync.BeginLevelFrame`, and the code that freed the
slot after drawing is removed. The slot on screen is kept, and a real-time clock frees it once per 1/30 s of
display time, and only when the next slot is ready. Each freed slot lets the simulation compute one tick, so it
runs at 30 ticks a second whatever the frame rate. Every frame renders the full 3D scene.

If the simulation falls behind, the newest tick stays on screen and the game slows down, as on the Xbox. The
clock's debt is capped at two ticks, so there is no fast-forward after a hitch.

The time the simulation reads is pinned. While the simulation thread runs, `currentTimeStep` is 0.033 s (what
the original computed from whole milliseconds) and `currentEleapsedTime` is exactly one tick, advanced once
per tick. Before a level is loaded (title screen, first menus) they carry the real frame time.

Draw code that stepped something once per frame is patched in one of two ways:

- **Scaled to the time shown** (`FrameSync.PerDraw`): water, stream and prop UV scrolling, muzzle flash fades,
  hit indicators, HUD messages and blinkers, the online day clock, vehicle HUD timers, menu background drift
  and busy icons.
- **Kept to once per tick** (`FrameSync.PerTick`), because it gates gameplay or spawns things: the black fade
  after getting into or out of a vehicle (the vehicle waits for it), the sniper rifle's recoil and its scope
  shake, and the smoke a hot third-person weapon gives off.

### The frame limiter

`FrameSync.EndFrame` runs after each Present. It turns off XNA's fixed time step and paces frames to a
deadline: it sleeps most of the way and spins for the last fraction of a millisecond, with a margin that
adapts to how late the sleeps wake up.

| `FrameRate` | Label | Behaviour |
|---|---|---|
| `30` | 30 (Console) | Lockstep: one tick per frame, nothing interpolated, as on the Xbox |
| `0` (default) | Match display | The display's refresh rate |
| `-1` | Unlimited | As fast as possible, up to the hard cap |
| `60`, `120`, `144`, ... | the number | A cap; values below 30 count as 30 |

Vertical sync is used only with **Match display** and `VSync` on. The limiter then sits at 1.1 × refresh + 2 fps
as a backstop: vsync does the pacing, and the backstop only matters where vsync doesn't block. With `VSync`
off, Match display caps at the refresh rate without waiting for vertical blank. Fixed caps never use vsync.

Nothing ever runs above **1000 fps** (`FrameRates.HardCap`). The ceiling applies on every path: Unlimited,
menus and the title screen included, and no setting turns it off. Above 1000 fps the game's own
millisecond-based frame time would read 0.

## Interpolation

Between ticks, each frame shows the world part of the way from the previous tick to the shown one. How far is
the frame's **alpha** (0 to 1), from the real-time clock. Only what the draw reads changes, and only for that
draw: the simulation, hit detection and physics see exactly the ticks, so gameplay is the same as at 30 fps.

### The camera

When a slot is freed, each local player's camera is recorded: eye position, orientation and projection. Each
frame, the shown slot's camera data and view frustum are replaced, for the draw only, by a copy with the
camera blended between that record and the slot. Position is linearly interpolated, orientation is slerped
(spherical interpolation of rotations) and the projection is interpolated too, so scope zoom is smooth. The
originals go back right after the draw. The simulation never writes the shown slot, so the swap can't
disturb it. The frustum matters because the lighting pass rebuilds world positions from its corners.

Most of the world is drawn relative to a per-slot render origin near the player. The blended eye is expressed
relative to that origin, which itself isn't changed. A camera that jumps more than 400 units in a tick (spawn,
teleport) isn't blended. The one camera mode not interpolated is a position override without a camera
override, whose view isn't relative to the render origin; the vehicle chase camera is interpolated.

### Everything else that moves

The relinker routes the draw methods' reads of per-slot state through `Interpolation`; the simulation's reads
are untouched. Each value is recorded the first time it's drawn in a tick and blended with its record from the
previous tick. A transform that is a scale, a rotation and a translation is blended as those (rotations by slerp);
one that isn't, such as a ragdoll bone, is blended element by element, so it matches the game's exactly on every
tick. Something not drawn in the previous tick (just came into view, a reused zombie body) is shown
as its tick says, and jumps of several hundred units aren't blended.

- **Zombies and the bear.** World transform (scale and position interpolated, rotation slerped). The zombies'
  GPU animation frame is blended too; their skinning shader already blends neighbouring keyframes by the
  fractional frame. A wrap or a new clip isn't blended. Animation crossfades are blended. The bear's bones are
  blended one by one.
- **Players.** Third-person bodies, split-screen partners and network players: each bone, the hand that holds
  the weapon, and the body's position.
- **First-person arms and weapon.** The arms, the weapon, its magazine, bolt, knife, grenade launcher, scope
  and sights. Their pose is blended relative to the camera and put back with the view they're drawn with, so
  on screen they move only by their own animation and never swim against the camera.
- **Vehicles.** Chassis and body, which the game stores relative to the slot's render origin: blended in world
  space and returned relative to the shown origin.
- **Flashlight.** Each dynamic spot light is drawn as a copy with its position and direction blended.
- **Ragdolls** of zombies and the bear. The simulation keeps a copy of each tick's pose per slot, because the
  live pose is rewritten for the next tick while a frame is drawn. The first ragdoll tick is shown as is. The game
  builds each ragdoll bone from the body's simulated points, with axes that aren't perpendicular and some mirrored,
  and draws that shear as it is; about half of a ragdoll's bones are like this, so they're blended element by
  element rather than as rotations.
- **World particles.** The game copies particles between slots when one dies, so they can't be followed from
  tick to tick. Instead, as the simulation builds a slot's particle quads, it records how far each particle
  moved in that tick. The draw moves each quad back along that step by 1 − alpha.

Still stepped at 30 Hz: screen-space distortion particles, player ragdolls, far zombie billboards, wheel spin,
particle growth and facing, and lights other than dynamic spot lights (muzzle flashes last a single tick).

### Latency

The screen shows the state between the last two ticks while the simulation computes the next one. Input
therefore reaches the screen up to one tick (33 ms) later than at 30 fps, about half a tick on average.

### Measurements

Measured on one machine with scripted input, walking in a town:

| | 30 (Console) | 60 | 144 |
|---|---|---|---|
| Simulation ticks per second | 30.0 | 30.0 | 30.0 |
| Walking speed, shown camera | 180.0 u/s | 180.0 u/s | 180.0 u/s |

Per-frame camera speed at 144 fps stayed at 180 units a second (5th to 95th percentile: 178 to 182), so every
frame is interpolated and none is repeated or skipped. Zombie animation ran at 15.00 keyframes a second at
30 fps and 15.01 at 144, and zombie positions and animation frames showed no repeated frames while moving.

## Resolution

### Output resolution: a virtual 1280×720 screen

The back buffer (the image presented to the window) follows the window, the display in full screen, or a size
set with `Width` and `Height`. The game, however, lays out every menu and HUD element in 1280×720 pixels and
reads the viewport to size things. So while the back buffer is bound, the relinker sends these calls through
`VirtualScreen`, with s = min(width / 1280, height / 720):

| Call | On the back buffer |
|---|---|
| Set `Viewport` | Scaled by s and centred; black bars outside |
| Get `Viewport` | Back in 1280×720 terms |
| Switch to the back buffer | Viewport reset to the whole screen, as XNA did |
| `SpriteBatch.Begin` | A scale of s added |

Draws into render targets are untouched, and full-screen passes follow the viewport. At 1280×720 everything
passes straight through. The mouse pointer is mapped back into 1280×720 coordinates. Fonts are the game's 720p
bitmap fonts, scaled: correct but soft at high resolutions.

### 3D resolution

On the Xbox the 3D scene was rendered at 1040×600 and scaled into the 1280×720 picture. The **3D resolution**
sets the size of the G-buffer (the set of render targets the deferred renderer draws normals, colour, material
and depth into) and the composite. The game sizes these from `GBufferSize` and its post passes from
`BackBufferSize`; both are set to the 3D resolution, as in the original where they were equal.

- `0 × 0` (default) matches the output's 16:9 area pixel for pixel. The range is 1040×600 to 5120×2880.
- A change recreates the level's render targets on the main thread, between frames, once the size has been
  stable for 0.3 s (a window being dragged), and never while a level is loading.
- The HUD scale, the loading screen and video playback also read `BackBufferSize`; they keep the console
  value.
- Set Character draws the character and its labels into a G-buffer target and scales that onto the screen, so
  it gets its own console-sized target and its text keeps its size.
- The smaller bloom targets keep their fixed sizes; the shadow maps follow Shadow Quality.

Some Xbox pixel shaders had the console's screen size written in as a number. Those numbers are now effect
parameters, set each frame from the 3D and output resolution (see [shaders.md](shaders.md)).

## Draw distance

The game has no data-driven level of detail: its distances are numbers in the code, mostly squared. The
relinker replaces each visual one with a call to `DrawDistance`, which returns the value for the current
preset. Each group of sites (fog, trees, props, and so on) is matched by its exact shape and patched whole or
not at all, so a changed game can't end up half-patched. Arrays whose size limits a distance are allocated at
install for the largest preset, so presets can be switched while playing, without a reload.

Distances in world units (the player is about 180 tall):

| | Console | High | Ultra |
|---|---|---|---|
| Fog end | 32000 | 36000 | 40000 |
| Tree billboards: cells | 5×5 | 7×7 | 7×7 |
| Tree billboards fade out | 32768 | 36000 | 40000 |
| Towns and props | 22000 | 30000 | 36000 |
| Instanced props per model | 128 | 238 | 342 |
| Vehicles | 20000 | 30000 | 36000 |
| Zombie billboards | 10000 | 15000 | 20000 |
| Zombie billboard cap | 512 | 1024 | 2048 |
| Grass fades out | 3000–4000 | 4500–6000 | 6000–8000 |
| Mesh trees dissolve | 4500–5500 | 6750–8250 | 9000–11000 |
| Full-detail buildings | 2000 | 4000 | 6000 |
| Full-detail props | 6000 | 12000 | 18000 |
| Small props, full model | 1000 | 2000 | 3000 |
| Instanced prop shadows | 5000 | 10000 | 15000 |

Notes:

- **Console** is the original game, unchanged. Fog starts at 1500 in every preset.
- The mesh-tree queue grows with the tree distance (128, 288, 512 trees), and the billboards fade in where the
  mesh trees dissolve.
- The zombie billboard cap rises with the distance: the cap is checked first, and only zombies that got a
  billboard can become full models.
- Grass and mesh-tree fades are constants inside their shaders. The installer adds copies of those two passes
  with the fade moved out, and the draw code picks the copy for the preset (see [shaders.md](shaders.md)).
  Console draws the original passes.
- Fog and the terrain shader's billboard fade distances are pushed again between frames when the preset
  changes.

**Why nothing goes past 48000.** The far plane stays at the game's 60000 in every preset: the sky dome is
scaled to it, so a larger far plane changes the sky. The deferred lighting pass treats any pixel deeper than
0.8 × the far plane (48000) as sky and leaves it unlit, which at night shows as a pale band on distant hills.
The sky dome's own depth sits just beyond that, so the threshold can't move either. The console's terrain ends
at ±32768 (about 46000 at the corners), so the terrain stays at its 3 rings in every preset, and fog,
billboards and props stay inside it.

**Unchanged in every preset:** loot, particles, and every distance the simulation uses: zombie simulation and
promotion ranges, tree collision, pickups. A preset changes what you see, not how the game plays.

## Shadow quality

The sun lights the world with two orthographic shadow maps. The **near map** is centred on the player and
used within a short distance of the camera. The **far map** is centred ahead of the player and turns with the
view. Shadow casters store their distance to the light, and the lighting pass compares with a small bilinear
filter whose texel size is a constant in its shader.

| | Console | High | Ultra |
|---|---|---|---|
| Near map | 512², ±512 | 2048², ±1024 | 4096², ±1024 |
| Near texel | 2 units | 1 unit | 0.5 unit |
| Near map used within | 500 | 950 | 950 |
| Far map | 1024², ±2560 | 4096², ±4096 | 8192², ±6144 |
| Far texel | 5 units | 2 units | 1.5 units |
| Far map centred ahead | 2600 | 4000 | 6000 |
| Depth range past the player | 3125 | 12500 | 12500 |
| Far map depth offset | about 27 units | 2 units | 2 units |
| Tree shadow outlines | point-sampled | filtered | filtered |

- The relinker points the game's map sizes, extents and far plane at `Shadows`. The installer turns the
  lighting pass's matching constants into effect parameters (see [shaders.md](shaders.md)).
- A preset change recreates both maps between frames and sets those parameters.
- In Console an empty shadow-map texel reads as "in shadow" for surfaces far from the light. The larger far
  maps reach such surfaces, so High and Ultra clear the maps to a value nothing reaches.
- The far map compares depths with an offset, so a surface doesn't shadow itself. The console's offset is about
  27 units along the sun's direction, which its 5-unit texels need, but it lifts the shadows of distant characters
  off their feet, more so with a low sun. High and Ultra, with finer texels, use 2 units.
- Trees cast shadows only as billboards, whose outlines come from a small texture atlas. Above Console the
  atlas is read with filtering, so the outlines are smooth instead of stepped.
- Cost on a high-end GPU at 1280×720: High adds under 0.4 ms of GPU time per frame, Ultra 0.4 to 0.7 ms. The
  maps take 160 MB (High) or 640 MB (Ultra) of video memory, against 10 MB for Console.

## Anisotropic filtering

Ground and walls seen at a glancing angle cover many texels per pixel in one direction and few in the other.
Trilinear filtering picks a mipmap for the larger of the two, so the asphalt of a road or the dirt of a field blurs
into a smear a few metres ahead. Anisotropic filtering takes several samples along the long direction instead,
up to the chosen level, and keeps the texture's grain into the distance.

The game's effects ask for linear filtering almost everywhere. The terrain's ground textures ask for anisotropic
minification but set no level; FNA maps that to trilinear too, so the game as it ships, and the Console setting,
is trilinear throughout.

The relinker puts a call to `TextureFiltering.BeforeDraw` in front of each of the game's draw calls (about 100
sites). Above Console it checks every pixel sampler: one that reads a mipmapped texture with linear or anisotropic
filtering gets a copy of its sampler state set to anisotropic at the chosen level, with the same addressing and
mipmap settings. Everything else keeps its state:

- render targets (the G-buffer, shadow maps, bloom) have no mipmaps;
- point-filtered lookups stay point-filtered.

The copies are cached per sampler state, so after the first frame a draw costs a few array reads per sampler.
The level can be changed while playing; a sampler picks up the new level at its next draw.

## Busy waiting

On the Xbox the simulation and ragdoll threads each had a hardware thread to themselves, so they waited by
spinning in a tight loop. On a PC that keeps two cores busy doing nothing. The relinker points their "nothing
to do yet" branches at a wait (`XboxThread`): the simulation sleeps until a frame has been drawn and a slot
freed, the ragdoll thread until the simulation asks for a step. A 5 ms timeout only covers a missed signal; it
doesn't pace anything. In-game CPU use fell from about 205% to about 35% (percent of one core).

## Game fixes found along the way

- **Entering a vehicle offline.** The online paths place the chase camera behind the car; the offline one
  didn't, so the camera flew in from wherever it last was (often under the map) for about a second, at any
  frame rate. The offline path now places it too.
- **Melee swing not shown.** Swinging the axe or punching right after starting to sprint showed no swing,
  because the animation system refused the clip during the walk-to-run crossfade. The hit and sound still
  happened. The swing now starts in that case (`MeleeAnimation`). This happened at 30 fps too.
- **A circle of light around the player.** With a low sun, the near shadow map's near plane clipped hills and
  trees uphill toward the sun, leaving a sharp ring of lit ground. The near plane now sits behind the light,
  in every preset. At midday the maps are unchanged.
- **Menu races.** Menus are updated on the simulation thread and drawn on the main thread; at 30 fps the two
  took turns. Faster, a draw could catch a half-done update: Set Character dimmed for a frame, its model
  flickered, and changing character could crash. Menu updates and draws now take turns under a lock
  (`MenuSync`, `MenuPose`). A draw waits at most 50 ms, so the screen never freezes.
- **Smoke at other resolutions.** Particles read the screen with the console's size built in, and showed a
  shrunken copy of the picture at other resolutions. Fixed in the shader translation (see
  [shaders.md](shaders.md)).

## Field of view

The game builds every gameplay view from the player's `Zoom`, a vertical angle it sets per state (60° at the hip,
45° on iron sights, down to about 9° through the strongest scope, about 51° in third person, 45° in a vehicle) and
eases between. All of those views and their sky dome are made by nine `Matrix.CreatePerspectiveFieldOfView` calls
in `PlayerBase.Update`, which the relinker sends to `FieldOfView.GameplayProjection` (`Relinker.FieldOfView.cs`).
It widens each angle by the same factor on its tangent, tan(new / 2) = k × tan(old / 2), so every zoom level keeps
its magnification relative to the hip view, and the game's own state stays in console units. Console is k = 1,
bit for bit the original projection.

Left alone: the first-person gun and arms (their own projection, whose zoom the scope overlay tests against fixed
values), the menus and Set Character, and the shadow maps. Frustum culling and the lighting follow the drawn
projection, so a wider view draws more of the world.

## Brightness

The game has a brightness value of its own, `LevelOutside.VideoBrightness`: a multiplier on the sun, ambient and
point lights in the lighting pass, with a slider from 0.5 to 2 on a menu ApocZ never shows. `Brightness` sets it
every frame from the setting: 1 at Console, up to 2 at +5, down to 0.55 at -3. Because it scales the light, black
stays black and the HUD is untouched; a full-screen brightening pass would lift black to grey instead.

## Not yet

Anti-aliasing, ultrawide layouts (the
1280×720 screen is letterboxed), sharper fonts, and look input applied at the display rate to remove the extra
latency.
