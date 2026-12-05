<div align="center">

# ApocZ Native

A modern runtime for **ApocZ** (Xbox 360, Xbox Live Indie Games, 2014) that preserves the game and
runs it natively on Windows and Linux, with quality-of-life improvements.

[Quick start](#quick-start) · [What's different](#whats-different) · [Roadmap](#roadmap) ·
[How it works](docs/how-it-works.md) · [Building](#building-from-source)

</div>

> [!IMPORTANT]
> Unofficial and not affiliated with the original developer. You need **your own copy** of the game,
> taken from your own Xbox 360. This repository contains no game data or game code; the installer
> converts your copy on your machine.

<!-- Screenshots: add to docs/images/ and show two or three here. -->

## Quick start

### 1. Copy the game off your Xbox 360

You need a USB drive with at least 1 GB free.

1. **Set up the drive for the Xbox 360.** Plug it into the console, go to **Settings → System →
   Storage**, select the USB drive and choose **Configure Now** (erases the drive) or **Customize**
   (keeps your files and reserves part of the drive).
2. **Copy ApocZ to it.** In **Settings → System → Storage**, open the **Hard Drive**, then
   **Games and Apps**, select **ApocZ**, choose **Copy**, and pick the USB drive.
3. **Take the file to your PC.** Plug the drive into your PC and open the folder
   `Content/0000000000000000/584E07D2/00000002/`. The file inside, with a long name of letters and
   numbers, is the game: copy it off (you can rename it `ApocZ`). On Windows the Xbox's folders are
   hidden, so turn on **View → Show → Hidden items** first.

`584E07D2` is the folder all Xbox Live Indie Games share; if you have several, ApocZ is the file of
about 160 MB. If your drive shows only files named `Data0000`, `Data0001`… instead, it uses the
console's own container format; open it with [FATXplorer](https://fatxplorer.eaton-works.com) and
copy the file from the same folder.

### 2. Install and play

Download ApocZ Native from the [Releases](../../releases) page (a portable .zip for Windows or Linux),
unpack it to a folder you own (on Windows, not Program Files), and start `ApocZ-Native` (`ApocZ-Native.exe` on
Windows). The first time, it asks for your game file: drop it onto the window, or press Enter to pick it. It
converts your copy once, then starts the game.

From a terminal, the same install is `./ApocZ-Native install /path/to/ApocZ`.

## What's different

The game itself is unchanged: its files are never modified, and the **Console** settings keep its
original look, frame rate and behaviour. On top of that:

- **Keyboard and mouse**, with prompts drawn in the game's style and the mouse in menus
  ([controls](docs/controls.md)).
- **A Settings screen** in the game's style: resolution, 3D resolution, frame rate up to 1000 with
  smooth interpolation (the game still runs at its original 30 ticks a second), draw distance, shadow
  quality, anisotropic filtering up to 16x, field of view, brightness, a HUD toggle, music and effects
  volumes, and mouse options ([settings](docs/settings.md)).
- **Multiplayer again.** Xbox Live is gone; ApocZ Native brings back LAN play, with joining by address,
  private sessions, host migration, text chat and vicinity voice chat ([multiplayer](docs/multiplayer.md)).
- **Fixes**, including those promised for the never-released v1.3: character saves, tent limits and
  the save corruption behind "Code 4", saves that recover from damage, tents kept through host changes, the
  vehicle teleport, infinite ammo and more
  ([v1.3](docs/v1.3-goals.md), [known issues](docs/known-original-issues.md)).

Settings are in `settings.json` (`~/.config/ApocZ-Native/` on Linux, `%APPDATA%\ApocZ-Native\` on
Windows); saves in `~/.local/share/ApocZ-Native/` or `Documents\SavedGames\ApocZ-Native\`. Each save keeps the
one before it as a backup (`.bak`), which loads in its place if the save is damaged.

## Roadmap

Possible future work, with no set timeline:

- Bug fixes
- Rebindable keys
- Internet play without port forwarding
- An optional dedicated server

## How it works

Xbox Live Indie Games were XNA games compiled to .NET, not native Xbox code. The installer unpacks
your copy, rewrites the game's assemblies to run on [FNA](https://fna-xna.github.io) and modern .NET,
converts the Xbox-specific content and translates the game's 310 Xbox 360 shaders. Fixes and features
are patched in the same way, at install time.

The full story, pitfalls included: **[How ApocZ runs on a PC](docs/how-it-works.md)**.

More docs: [controls](docs/controls.md) · [multiplayer](docs/multiplayer.md) · [settings](docs/settings.md) ·
[v1.3 goals](docs/v1.3-goals.md) · [known issues](docs/known-original-issues.md) ·
[rendering](docs/rendering.md) · [shaders](docs/shaders.md) · [networking](docs/networking.md) ·
[developer guide](docs/developer.md)

## Building from source

Linux, with the .NET 10 SDK, CMake, Ninja, a C compiler, SDL3 and `vkd3d-compiler`:

```bash
git submodule update --init --recursive
./scripts/build-natives.sh    # FNA3D, FAudio, Theorafile
./scripts/build-shaders.sh
./scripts/build.sh            # -> dist/
```

Windows builds use FNA's prebuilt [fnalibs](https://github.com/FNA-XNA/fnalibs-dailies) and can be made
from Linux. Developer tools and switches: [docs/developer.md](docs/developer.md).

## Credits and licences

ApocZ is the work of its original developer; all rights to the game remain with its owners.
ApocZ Native uses [FNA](https://github.com/FNA-XNA/FNA) (Ms-PL), [FNA3D](https://github.com/FNA-XNA/FNA3D),
[FAudio](https://github.com/FNA-XNA/FAudio), [Theorafile](https://github.com/FNA-XNA/Theorafile) and
[SDL3](https://github.com/libsdl-org/SDL) (zlib), [Mono.Cecil](https://github.com/jbevain/cecil) (MIT) and
[Concentus](https://github.com/lostromb/concentus) (BSD, Opus voice).

FNA does not accept AI-generated contributions, so it is used **unmodified**, as a submodule; any fixes
live in this repository. The game's networking ([`src/ApocZ.Net`](src/ApocZ.Net)) is written from scratch.

ApocZ Native itself is released under the [MIT licence](LICENSE). The release zips include the licences of
everything they bundle, in `licenses/`.
