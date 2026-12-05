# Developer guide

Building ApocZ Native, its developer commands and test switches, and where the code lives. Players don't need
anything here; see the [README](../README.md) for installing and playing.

- [Building](#building)
- [Developer commands](#developer-commands)
- [Environment variables for test runs](#environment-variables-for-test-runs)
- [Install-time switches](#install-time-switches)
- [Crashes](#crashes)
- [Repository layout](#repository-layout)
- [Rules for contributors](#rules-for-contributors)
- [Other docs](#other-docs)

## Building

On Linux you need the .NET 10 SDK, CMake, Ninja, a C compiler, SDL3 and `vkd3d-compiler` (from vkd3d):

```bash
git submodule update --init --recursive
./scripts/build-natives.sh    # FNA3D, FAudio and Theorafile into build/native/out
./scripts/build-shaders.sh    # the hand-written shader overrides into build/shaders
./scripts/build.sh            # the runtime into dist/
```

### Windows

`build-natives.sh` is Linux only. Windows builds use FNA's prebuilt
[fnalibs](https://github.com/FNA-XNA/fnalibs-dailies): put the `x64` DLLs (`FNA3D.dll`, `FAudio.dll`, `SDL3.dll`,
`libtheorafile.dll`) in `build/native/win-x64/`. Leave out the fnalibs `D3D12` folder (Microsoft's Agility SDK): it
can only be redistributed under extra licence obligations, and the game runs on Windows' own D3D12 or on Vulkan
without it.

A self-contained build bundles .NET, so the player needs nothing installed. It works from Windows or Linux:

```bash
dotnet publish src/ApocZ.Launcher -c Release -r win-x64 --self-contained -o dist-win -p:SolutionDir=<repository root>/
```

The project picks the native libraries by the platform being built for, so a Windows build made on Linux gets the
DLLs. On Linux, the Windows build also runs under Wine; leave Wine's `mscoree` enabled, since .NET can't load its
own libraries without it.

### Release zips

`scripts/package.sh [version]` builds the two portable release zips into `build/package/`:
`ApocZ-Native-<version>-windows-x64.zip` and `ApocZ-Native-<version>-linux-x64.zip`. The version defaults to the
tag on the current commit (such as `v1.3`), or else the date. The version the game shows (in Settings, on the
first-run screen and in `crash.log`) is set once, in `Directory.Build.props`. Each is self-contained (.NET
included), carries FNA's prebuilt native libraries and the licences of everything bundled (`licenses/`), and needs
nothing installed beyond a graphics driver. Put the fnalibs in place first: the `x64` DLLs (not `D3D12`) in
`build/native/win-x64/`, and `lib64` in `build/native/linux-x64/`. The Linux libraries are built against glibc 2.31,
so the zip runs on most distributions from 2020 on.

Always build in Release. Debug FNA adds checks XNA never had, including one that throws on NaN effect parameters,
which the engine produces harmlessly when the sun is straight overhead.

`build.sh` refuses to run while the game is running from `dist/`, because overwriting the files of a running game
can crash it. `install` refuses for the same reason.

Then install your copy of the game into `dist/` and run it:

```bash
dist/ApocZ-Native install /path/to/ApocZ    # the package, or a folder extracted from it
dist/ApocZ-Native
```

Run with nothing installed, `ApocZ-Native` opens the first-run screen instead (`SetupScreen.cs`): a plain SDL
window that takes the game file by drag-and-drop or the system's file dialog, installs it (logging to
`install.log`) and starts the game in a fresh process.

## Developer commands

```bash
ApocZ-Native dev-xnb-survey <content dir>           # which content readers each XNB uses
ApocZ-Native dev-xnb-unpack <file.xnb> <out>        # write an XNB's decompressed payload
ApocZ-Native dev-fx-dump <file.xnb>                 # an effect's parameters, techniques and states
ApocZ-Native dev-fx-objects <file.xnb> <out dir>    # each data object of an effect (shader bytecode, names)
ApocZ-Native dev-fx-test                            # load, clone and apply every installed effect
ApocZ-Native dev-content-test                       # load every installed content file; check model vertices
ApocZ-Native dev-xenos-survey <title dir>           # what the Xbox shaders use
ApocZ-Native dev-xenos-translate <title dir> <out>  # translate every shader to a .d3dbc file
ApocZ-Native dev-xenos-cf <title dir> <name>        # control flow of the shaders whose name contains <name>
ApocZ-Native dev-net-selftest                       # three LAN sessions in one process, over loopback
```

`<title dir>` is a folder extracted from the game's package. `dev-fx-test` and `dev-content-test` check the game
installed next to the executable.

## Environment variables for test runs

Times are in seconds after the start of the run unless noted. Paths should be absolute.

### General

| Variable | Effect |
|---|---|
| `SDL_AUDIO_DRIVER=dummy` | Mute |
| `SDL_VIDEO_DRIVER=offscreen` | No window; pair with scripted input |
| `SDL_GAMECONTROLLER_IGNORE_DEVICES_EXCEPT=0x0000/0x0000` | Ignore real controllers |
| `APOCZ_SETUP_DROP=path` | First-run screen: act as if this file were dropped on it, after 2 s |
| `APOCZ_TRACE_EXCEPTIONS=1` | Print every exception when thrown, caught or not |
| `APOCZ_TRACE_SAVES=1` | Log every save written and loaded, and what was repaired |
| `APOCZ_TEST_DAMAGE_TENT=1` | Garble the first saved tent as it loads, to test the repair |
| `APOCZ_TRACE_DISPOSE=1` | Stack trace whenever an effect is disposed |
| `APOCZ_TRACE_NAN=1` | Log NaN effect parameters as they are replaced |
| `APOCZ_TRACE_INPUT=1` | Log input mode changes, button pulses, clicks, melee swings |
| `APOCZ_TRACE_AMMO=1` | Log the player's weapon and ammo on every change |
| `APOCZ_TRACE_VEHICLES=1` | Twice a second: vehicle 0, its seats, every player |

The game reads controllers even when its window isn't focused, so a controller in use elsewhere disturbs a test
run; the `SDL_GAMECONTROLLER_...` line prevents that.

### Screenshots

| Variable | Effect |
|---|---|
| `APOCZ_SCREENSHOT_DIR=path` | Save the finished frame as PNG |
| `APOCZ_SCREENSHOT_EVERY=s` | Interval (default 3) |
| `APOCZ_SCREENSHOT_FROM=s` | Time of the first capture |
| `APOCZ_GBUFFER=1` | Also save the G-buffer |
| `APOCZ_SHADOW_DUMP=path` | Save both sun shadow maps at the same interval |

Screenshots include ApocZ Native's overlays. The G-buffer is saved as PNG (normal, diffuse, material, composite)
plus raw floats for depth. A tiny `APOCZ_SCREENSHOT_EVERY` with `APOCZ_SCREENSHOT_FROM` gives consecutive frames.

### Scripted input and positions

| Variable | Effect |
|---|---|
| `APOCZ_INPUT="4:Start,20-60:LSUp"` | Controller presses on player one |
| `APOCZ_KEYS="10:Enter,20-24:W,25:LMB"` | Keys, mouse buttons, movement, wheel |
| `APOCZ_TELEPORT="45:Prosetin00"` | Move player one to a world area |
| `APOCZ_TELEPORT_VEHICLE=s` | Put player one next to a vehicle |
| `APOCZ_SUN_ANGLE="40:4.71"` | Hold the time of day from then on |
| `APOCZ_KILL_ZOMBIES_AT="52,56"` | Kill every zombie within 2000 units (ragdoll tests) |

- `APOCZ_INPUT`: each entry is `seconds:button` (a 0.25 s press) or `start-end:button` (held). Stick directions
  (`LSUp`, `RSRight`, ...) take an optional `=amount`.
- `APOCZ_KEYS`: the same timing. `MouseX=n` and `MouseY=n` move the mouse n counts per frame, `Wheel=n` scrolls
  once, and `PointerX=n` / `PointerY=n` hold the menu pointer at a back-buffer position.
- `APOCZ_TELEPORT`: `45:x,y,z` moves to a position instead; `:yaw:pitch` (degrees) after either sets the view.
  Separate several with `;`.
- `APOCZ_SUN_ANGLE`: radians; 1.57 is midday, 4.71 midnight.

### Graphics and performance

| Variable | Effect |
|---|---|
| `APOCZ_PERF_STATS=1` | Every 5 s: fps, frame times, CPU, allocations, GCs |
| `APOCZ_PERF_ALLOC=1` | With `PERF_STATS`: most-allocated types |
| `APOCZ_TRACE_FRAMES=file.csv` | Per-frame log, plus a per-second summary |
| `APOCZ_GRAPHICS="40:FrameRate=60"` | Change `Graphics` settings at a time |
| `APOCZ_DRAWDIST_AT="60:High,80:Console"` | Switch the draw-distance preset |
| `APOCZ_SHADOWS_AT="60:High,80:Console"` | Switch the shadow-quality preset |
| `APOCZ_ANISO_AT="60:16,66:1"` | Switch the anisotropic filtering level |
| `APOCZ_SHADOW_BIAS=n` | Near shadow map depth bias in world units, above Console (default 7) |
| `APOCZ_SHADOW_FAR_EXTRA=n` | Far shadow map depth divisor beyond 20000, above Console (default 0) |
| `APOCZ_INTERPOLATE=camera` | Interpolate only the camera |
| `APOCZ_TRACE_RIGID=1` | Every 5 s: how many blended matrices weren't rigid |
| `APOCZ_WEAPON_VIEW=tick` | Draw the weapon with the tick's view |
| `APOCZ_CONSOLE_TEXELS=1` | Keep the shaders' console texel sizes |

Installed with `APOCZ_PERF_COUNTERS=1`, `APOCZ_PERF_STATS` also counts draws, render-target switches, clears,
effect applies and `SetValue`, `GetData` and `SetData` calls per frame. In `APOCZ_GRAPHICS`, separate several
settings at one time with `;` (`50:Width=1920;Height=1080`). The last three switches exist for comparison. More
in [rendering.md](rendering.md).

### Fixes off, for comparison

| Variable | Effect |
|---|---|
| `APOCZ_ORIGINAL_MELEE=1` | The original melee animation start |
| `APOCZ_ORIGINAL_VEHICLE_EXIT=1` | The original spot for getting out of a vehicle |
| `APOCZ_ORIGINAL_PASSENGERS=1` | Passengers stay where they got in (the vehicle teleport) |

### Multiplayer

| Variable | Effect |
|---|---|
| `APOCZ_NET_AUTO=host` | Create a session from the title screen |
| `APOCZ_NET_AUTO=join` | Join the first session listed |
| `APOCZ_NET_AUTO=bot` | Host, walk in circles, visit each joiner, answer chat |
| `APOCZ_BOT_RETURN=units` | With `bot`: how far a joiner can get before the bot comes back (default 4000) |
| `APOCZ_NET_AUTO=spectate` | Host and stand near each joiner |
| `APOCZ_NET_AUTO=browse` | Stop in the Multiplayer menu |
| `APOCZ_JOIN=host[:port],...` | Extra addresses to search this run |
| `APOCZ_NET_PORT=n` | Use this port |
| `APOCZ_NET_LOG=1` | Log traffic every 5 s |
| `APOCZ_NET_PLAIN=1` | No batching, routing, compression or smoothing |
| `APOCZ_NET_ROUND=0` | Send join-download zombie positions exactly |
| `APOCZ_PRIVATE=code` | With `APOCZ_NET_AUTO=host`: host privately with this code; otherwise know it |
| `APOCZ_PLACE_TENT=s` | With `APOCZ_NET_AUTO`: put up a tent that long after joining |
| `APOCZ_TRACE_TENTS=1` | Every 3 s: the tent re-deploy check's state |
| `APOCZ_TEST_LOSE_TENT=1` | On becoming host, delete this player's own tents, to test the re-deploy |
| `APOCZ_VOICE_TEST=tone` | Voice chat sends a test tone (1 s on, 1 s off) instead of the microphone |
| `APOCZ_VOICE_TEST=file.wav` | Voice chat loops a 16-bit WAV file instead of the microphone |
| `APOCZ_TRACE_VOICE=1` | Every 5 s: voice frames sent, received, played, and each talker's level |

`APOCZ_NET_PORT` replaces the first free port in 31416–31431. `APOCZ_JOIN` works like **Add Address**, for one
run.

These need `APOCZ_NET_AUTO`, and most act once a joiner's download is done:

| Variable | Effect |
|---|---|
| `APOCZ_CHAT_SAY="5:hello;9:bye"` | Say each line that long after joining |
| `APOCZ_TRACE_REMOTE=1` | Log the first remote player's position each tick |
| `APOCZ_GO_TO_ZOMBIE=1` | Joiner: stand next to the nearest zombie |
| `APOCZ_DIE_AFTER=s` | Joiner: die, through the game's own death |
| `APOCZ_VEHICLE_ROLE=driver\|passenger` | Joiner: share vehicle 0 with another copy |
| `APOCZ_DRIVER_GONE=quit\|lag` | How the driver leaves (default `quit`) |
| `APOCZ_PASSENGER_EXIT_AFTER=s` | Passenger gets out after s (default 20) |

With `APOCZ_VEHICLE_ROLE`, the driver gets in first, drives once the passenger is seated, then either quits the
game (`quit`) or stops sending anything (`lag`, so the others time it out after 10 s). More in
[networking.md](networking.md).

## Install-time switches

Set these when running `install`:

| Variable | Effect |
|---|---|
| `APOCZ_DEBUG_TINT=1` | Geometry effects draw in flat identifying colours |
| `APOCZ_DEBUG_PLACEHOLDER=PointLight,...` | The listed effects draw nothing |
| `APOCZ_PERF_COUNTERS=1` | Count the game's draw and state calls for `APOCZ_PERF_STATS` |

## Crashes

A crash writes `crash.log` next to the executable, and so does the game's own error screen. The game catches its
errors and tears itself down, and a thread still running often dies on the torn-down game first, hiding the real
cause, so the log records the engine's original error as well. The game's assemblies have no symbols; the log
gives IL offsets for their frames instead.

## Repository layout

| Path | What |
|---|---|
| `src/ApocZ.Launcher/` | The `ApocZ-Native` executable: `install`, play, `dev-*` commands, crash log |
| `src/ApocZ.Installer/` | Package reader, relinker, content and audio conversion, shader translator |
| `src/ApocZ.Compat/` | Runtime code the relinked game calls into |
| `src/ApocZ.Net/` | XNA's Net and GamerServices API, written from scratch, with LAN play |
| `tools/ApocZ.ShaderBuild/` | Compiles the shader overrides (used by `build-shaders.sh`) |
| `shaders/` | Shader overrides (`<Effect>.json`) and the fallback `_placeholder.hlsl` |
| `scripts/` | `build-natives.sh`, `build-shaders.sh`, `build.sh`, `package.sh` |
| `licenses/` | Licences of bundled components that aren't in a submodule (SDL3, .NET, Mono.Cecil) |
| `external/FNA/` | FNA, an unmodified submodule |
| `FNA.Settings.props` | FNA build options (case-insensitive content paths) |
| `docs/` | Player guides and design notes |

In `src/ApocZ.Installer/`: `Stfs.cs` reads the Xbox 360 package, `Relinker*.cs` rewrites the game's assemblies,
`ContentInstaller.cs` and `Audio/` convert content, `Effects/` rebuilds the effects, and `Xenos/` translates the
Xbox shaders. `src/ApocZ.Compat/` holds PC input and mouse, button glyphs, the Settings screen, frame pacing and
interpolation, draw distance, shadows and the fixes.

## Rules for contributors

- No game data or game code in the repository. Decompiled code can help as a reference, but it stays on your own
  machine.
- FNA stays unmodified. FNA doesn't accept AI-generated contributions, so every fix lives in this
  repository.
- The game's files are never modified on disk. The installer writes relinked and converted copies; everything else
  lives in `ApocZ.Compat` and `ApocZ.Net`.
- Patches match the code they expect by shape. If it isn't there, the relinker logs a warning ("has changed
  shape") and leaves the code alone.

## Other docs

| Document | Topic |
|---|---|
| [how-it-works.md](how-it-works.md) | The long-form article: from an Xbox 360 package to a PC game |
| [rendering.md](rendering.md) | Frame rate and interpolation, resolution, draw distance, shadows |
| [shaders.md](shaders.md) | The Xbox 360 shader translator |
| [networking.md](networking.md) | How multiplayer works: the game's protocol and ApocZ.Net |
| [settings.md](settings.md) | Every option on the Settings screen and in `settings.json` |
| [controls.md](controls.md) | Keyboard, mouse and controller |
| [multiplayer.md](multiplayer.md) | Hosting, joining, chat, ports |
| [v1.3-goals.md](v1.3-goals.md) | What v1.3 promised and where each item stands |
| [known-original-issues.md](known-original-issues.md) | Bugs players reported in the original, and where each stands |
