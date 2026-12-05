# How ApocZ Native works

ApocZ is an open-world zombie-survival game released on Xbox Live Indie Games in 2014. Players liked its
look, its day and night shadows, its large map and its co-op, and voted it the 4th best indie game on the
service that year. Development stopped in late 2014. The promised v1.3 update never shipped, so 1.2 is the
last version anyone has.

ApocZ Native takes your own copy of that Xbox 360 game and runs it natively on a Windows or Linux PC. This
article explains how, and which of the Xbox's habits made that hard.

## Why this is possible at all

**Xbox Live Indie Games** (XBLIG) was Microsoft's storefront for small developers on the Xbox 360. Games were
written with **XNA**, a C# game framework, and checked through a peer review before release. The store
closed in 2017.

The key detail is what an XBLIG game contains. A normal Xbox 360 game is machine code for the console's
PowerPC processor. An XNA game is **IL** (Intermediate Language), the portable bytecode of .NET, turned
into machine code only as the game runs. On the Xbox that was done by the **.NET Compact Framework**, a
slimmed-down .NET. So the game isn't tied to the Xbox's processor, only to two libraries, and both have
modern replacements: **FNA**, an open-source reimplementation of XNA 4.0, and modern **.NET** (version 10
here). That's why ApocZ Native is a native runtime rather than an emulator.

"Preserve" has a specific meaning here: the game's own files are never modified, everything ApocZ Native
changes lives in its own code, and the "Console" choice of each setting gives you the original picture and
frame rate.

```
 Your Xbox 360 package (STFS)
          │  extract
          ▼
 Game assemblies (IL) ──relink──▶ assemblies for FNA + .NET 10 ──▶ calls into ApocZ.Compat / ApocZ.Net
 Game content (XNB, XACT) ──convert──▶ PC-ready content, shaders translated
          │
          ▼
 ./ApocZ-Native   (FNA, .NET 10, SDL)
```

All of this happens once, on your machine, when you run `ApocZ-Native install`.

## Getting the files out

Indie games reached the console as **STFS** packages: Microsoft's container format for downloadable Xbox 360
content. The file starts with the magic word `LIVE` (or `PIRS` or `CON `). Inside is a small file system with
its own block layout. Data blocks are 4 KB each, with a table of hashes before every 170 of them.

The installer's reader (`src/ApocZ.Installer/Stfs.cs`) walks that layout and pulls the files out. The
package's thumbnail, the square icon the Xbox dashboard showed, becomes the window icon.

## Getting the code to run

What comes out is a handful of .NET assemblies (`ApocZ.exe`, the engine `EGEngine.dll` and a few more) plus
the content folders. The assemblies refer to XNA and the Compact Framework, neither of which exists on a PC.

The **relinker** (`src/ApocZ.Installer/Relinker*.cs`) fixes that. It uses Mono.Cecil, a library that reads
and rewrites .NET assemblies instruction by instruction. For each assembly it:

- points every XNA reference at FNA, and the networking parts at ApocZ.Net (more on that later);
- points the Compact Framework's libraries at the desktop ones, which modern .NET still ships;
- redirects calls that only made sense on the Xbox to `ApocZ.Compat`, ApocZ Native's own support library;
- applies the patches and fixes, then checks that every reference in the result resolves.

Some gaps are small. `Thread.SetProcessorAffinity` pinned threads to the Xbox's hardware threads; on a PC
it becomes a no-op. Others bite on Linux: Xbox paths use backslashes and ignore case, but on Linux
`Content\Models\Tree` and `content/models/tree` are different files. File opens go through a resolver that
fixes both, and FNA's own case-insensitive content lookup (a build option) is turned on.

Every patch is **matched by shape**. The relinker looks for the exact instruction pattern it expects. If
it isn't there, it logs a warning ("has changed shape") and leaves the code alone. It never guesses.

**Release vs Debug.** ApocZ Native builds FNA in Release mode, for behaviour as much as speed. Debug FNA adds
checks XNA never had, including one that throws on NaN ("not a number") effect parameters. The engine
produces those harmlessly when the sun is straight overhead, so in a Debug build the midday sun throws an
error.

## Getting the content right

The Xbox 360 is **big-endian**: it stores the most significant byte of a number first. PCs are
little-endian and store it last. Read one as the other and you get nonsense: a float of 20000 comes out
as 5.9 × 10⁻³⁹. Every place that reads Xbox data has to allow for it.

Content is stored as **XNB**, XNA's compiled content format, marked with its platform (`x` for Xbox). FNA
swaps colour and compressed Xbox textures itself, but not everything else:

| Content | Read unswapped | Fix |
|---|---|---|
| Model vertex and index buffers | Garbage positions and normals | Xbox-aware readers in ApocZ.Compat |
| Float textures | Scattered vegetation | Swapped at install |
| Navigation meshes | Read with raw byte copies | Swapping read helpers |
| Streaming wave banks (audio) | Full-volume static | Samples swapped at install |
| XACT sound settings | Distance-based sounds never fade | Those floats swapped at install |

Audio needs care. It goes through **XACT**, Microsoft's audio engine, reimplemented by FNA's FAudio.
FAudio swaps the samples of a wave bank loaded into memory, but plays a *streaming* bank straight from disk,
where unswapped samples come out as loud static. So only streaming banks are swapped; swapping the others
too would make FAudio swap them back into noise. FAudio also reads XACT's floats without swapping them. The
"Distance" variable's maximum of 20000 reads as almost zero, so the distance-controlled loops (Geiger
counter, ocean, forest, fire) would play at full volume everywhere. The installer swaps exactly those floats.

The game's sound settings define a "Music" category, but every sound, the theme song included, sits in "Default".
The installer moves the theme into "Music", so the Settings screen can set music and effects volumes apart.

## Shaders: the hardest part

A **shader** is a small program that runs on the graphics card and decides where each vertex goes (vertex
shaders) or what colour each pixel is (pixel shaders). ApocZ's look, with its deferred lighting, shadows,
water and fog, lives in them. The game's 12 effects (XNA bundles of shaders plus their settings) contain
**310 shaders**: 155 vertex and 155 pixel.

They were compiled for the Xbox 360's graphics chip, "Xenos", as **microcode**: the chip's own low-level
instructions. FNA expects Direct3D 9's **Shader Model 3** (SM3) bytecode, which its MojoShader library
converts for Vulkan and other modern APIs.

So every shader is **translated from your copy at install time** (`src/ApocZ.Installer/Xenos/`). The
repository holds only the translator. The instruction layout comes from the work of the Xenia and XenosRecomp
projects.

This is compiler work. Each Xenos instruction runs a vector and a scalar operation together, both reading
their inputs before either writes. There's a "previous scalar result" register and predicated (conditional)
instructions, which SM3 lacks. SM3 pixel shaders can't even index constants by a computed number, so those
reads become chains of selections.

Some problems only show up on screen or in the driver:

- **A crashed driver.** MojoShader's Vulkan output mishandles writes to SM3's predicate register in pixel
  shaders, producing invalid code that crashes the AMD driver. So the translator never uses that register:
  the Xbox predicate becomes a 1-or-0 value in an ordinary register.
- **Overlapping jumps.** Compiled if/else code jumps into the "else" part, and the "then" part ends with a
  jump over it. The regions overlap, and nesting `if`s gets that wrong, so the translator tracks where a taken
  jump is heading instead.
- **Unwritten targets.** On the Xbox, a render target a shader doesn't write stays unchanged; on Vulkan it
  becomes undefined. The props pass doesn't write depth, so the lighting pass would draw water and fog over
  props. Every pass gets explicit write masks.
- **NaN.** The Xbox GPU followed Direct3D 9's rule that 0 × anything = 0, so the engine's occasional NaN
  vanished. Modern GPUs carry it through, and geometry would disappear for whole frames. NaNs are replaced
  with 0 before upload.
- **Half a pixel.** The lighting pass applies Direct3D 9's classic half-pixel correction. Modern APIs sample
  at pixel centres, so the correction pushes reads almost a texel off, and the sky beside foliage glows
  with a speckled fringe at night. ApocZ Native adds the half pixel back.
- **Hard-coded screen sizes.** Some shaders have the console's resolution written in as a number. At any
  other resolution, smoke shows a shrunken copy of the picture (a "mini car" in the dust). The installer
  turns those numbers into parameters, set each frame.

Details: [shaders.md](shaders.md).

## Timing and threads

ApocZ runs its game logic (the **simulation**) on its own thread. The render thread draws. They meet in a
two-slot queue. The simulation computes one **tick** of the world into a free slot and waits. The renderer
draws a full slot and frees it.

```
 simulation thread:  [tick n → slot A]  wait  [tick n+1 → slot B]  wait  …
 render thread:            draw slot A, free it      draw slot B, free it  …
```

The original's main loop runs at a fixed 30 Hz, so one frame means one tick. Uncap it and the game simply runs
faster: at 120 fps, four times too fast.

ApocZ Native keeps the simulation at exactly **30 ticks a second** and draws as many frames as you like in
between (`src/ApocZ.Compat/FrameSync.cs`). A real-time clock, not the draw, frees a slot once every 1/30 s.
The simulation's time step is pinned to one tick, and draw-side timers (water scrolling, muzzle flash fades)
are scaled to the time each frame shows. If the PC can't keep up, the game slows down as it did on the Xbox
rather than fast-forwarding. Frames are capped at 1000 a second, above which the game's millisecond frame
time would read zero.

Frames between ticks are **interpolated** (`Interpolation.cs`). Only the drawing code's reads are
redirected, so hit detection and physics see exactly the original ticks. The camera, zombies and their
animation, player bodies, vehicles, the flashlight and ragdolls are blended between the last two ticks. The
first-person weapon is blended relative to the camera so it can't swim against it, and particles are moved
back along the step they took. Measured, walking speed is 180 units a second at 30, 60 and 144 fps, with no
frame repeated or skipped. The cost: input reaches the screen up to one tick (33 ms) later than at 30 fps.

Higher frame rates also expose races the 30 Hz rhythm hides. Menus are updated on the simulation thread and
drawn on the render thread, and at 30 fps the two happen to take turns. Faster, a draw can catch a half-done
update: the Set Character screen dims for a frame, its model flickers, and changing character can crash on a
half-swapped model. So menu updates and draws take turns under a lock (`MenuSync`, `MenuPose`); a draw waits
at most 50 ms, so the screen never freezes.

**Busy waiting.** On the Xbox the simulation and ragdoll threads each had a hardware thread to themselves,
so they wait by spinning in a tight loop. On a PC that keeps two cores busy for nothing. ApocZ Native makes
them sleep until a frame is drawn or the simulation steps, which takes in-game CPU use from about 205% to
about 35% (100% is one core).

Details: [rendering.md](rendering.md).

## Keyboard and mouse

The game only reads an Xbox controller, so most keys become controller buttons on player one. What a
controller expresses badly is added by a hook after the game's input step: mouse look that turns by the
mouse's movement (slowed while aiming, like the stick), hold-to-sprint and weapon slots. Menus get hover,
click and the wheel. Prompts show keys in the game's style, and the Xbox buttons return as soon as you touch
a controller.

## Multiplayer without Xbox Live

ApocZ's online play used XNA's peer-to-peer networking over Xbox Live, which is gone. FNA ships a stub for
that API, and the game hangs on it: opening "XBox Live" starts a session search that, in the stub, only
completes at process exit, so the picture freezes with one core at 100%. ApocZ Native replaces the stub with
**ApocZ.Net** (`src/ApocZ.Net`): XNA's networking and gamer-services API written from scratch, so the game's
own networking code runs untouched.

Underneath, TCP carries reliable messages and joining, and UDP carries discovery and fast messages. Every
machine connects to every other. A copy finds sessions by asking ports 31416–31431 on its own machine and on
the network's broadcast address. The usual design, one discovery port shared by every copy, can hear nothing
at all on a Linux desktop whose firewall drops looped-back broadcasts. If the host leaves, the earliest
remaining player to have joined takes over.

The game's expectations have to be matched exactly. Player ids run from 1 to 254, because the game writes an
empty vehicle seat as id 0, and a player with id 0 would be put in every empty seat. And the "host changed"
event must fire after the new host is in place, because the game sends to it from inside the event.

ApocZ Native then goes beyond the original:

- **Joining.** The original host sends the world at Xbox Live rates, 2 items a tick and a batch of 33 zombies
  a second, so "Syncing With Server" takes about 80 seconds. ApocZ Native sends 8 items a tick and a zombie
  batch every other tick, which on a LAN takes a few seconds.
- **Traffic.** The join download goes only to the joiner, each tick's messages are batched, and large ones
  are compressed. In a three-player test the host sends 25% less, and its busiest five seconds halve.
- **Smoother players.** The game predicts other players between updates from a speed sent as a whole
  number: 3.6 units a tick becomes 3, then a 14-unit lurch at each update. ApocZ Native measures the real
  velocity and eases corrections in, with no extra traffic.

Details: [networking.md](networking.md).

## Fixing the original's bugs

Reading the game's code turns up the causes of bugs players reported for years:

- **Tent "Code 4"** ("Code 4" was the Xbox's message for any unhandled error). With more than 8 tents or 192
  stored items, the save recorded the real counts but wrote at most 8 and 192, and the item count wrapped
  past 255, so loading read garbage. ApocZ Native enforces v1.3's promised limits, makes saves store what
  they write, and repairs over-full saves from the original.
- **Infinite ammo.** Reloading from an ammo item that couldn't fill the magazine counted the loaded rounds
  twice: 20 of 30 plus a 5-round item gave 30. The shotgun's loop stopped only at *exactly* zero or
  *exactly* full, so an empty item kept loading shells for free.
- **The vehicle teleport**, the bug that held back v1.3. A passenger's own position never moved with the
  car, so others saw them snap back to where they got in. Passengers now follow their vehicle every tick.
  Measured on the host, a seated passenger strayed up to 963 units from the car before the fix, and stays
  within 2 after it.
- **"Deploying Tents" stuck.** If another player dropped an item into your tent while yours were deploying,
  one of your items was skipped and never placed, so the message never cleared.
- Smaller ones: vehicle exits that dropped you 5 m away or on a dumpster, and a vehicle camera that swept in
  from under the map.

One bug comes from modern .NET itself. Since .NET 9, converting a negative floating-point number to an
unsigned integer gives 0 instead of wrapping around. FNA's `NormalizedByte4`, which packs four small signed
numbers into one integer, relied on the wrapping. The game packs vehicle directions with it, so a car facing
a negative direction reached joining players with a zero direction, which turned its position into NaN. The
game's constructions of that type go to a correct packer in ApocZ.Compat instead, and FNA stays unmodified.

Details: [known-original-issues.md](known-original-issues.md), [v1.3-goals.md](v1.3-goals.md).

## What it doesn't do, and why

- **No game data or code is shipped.** You supply your own dump, converted on your machine. The repository
  holds converters, the translator and ApocZ Native's own code.
- **The original files are never modified.** The relinker and converters write new copies.
- **FNA is used unmodified.** FNA doesn't accept AI-generated contributions, so it stays an untouched
  submodule, and every workaround (the audio float swap, the packed-vector fix, the NaN guard) lives here.
- **It isn't an emulator.** The game's code runs as .NET code on your PC, its Xbox assumptions translated one
  by one. That's why it runs at any resolution and frame rate, and why each Xbox quirk the game relied on had
  to be found by hand.

**Not yet:** LAN play has only been tested with several copies on one machine, and the "Deploying Tents" fix
hasn't yet been seen in normal play.

For building and the developer tools, see [developer.md](developer.md); for every option, see
[settings.md](settings.md). Back to the [README](../README.md).
