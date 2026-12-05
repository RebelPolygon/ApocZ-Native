# Settings

What every option on the **Settings** screen does, and how the same options are stored in `settings.json`.
Open **Settings** from the main menu (under **Set Character**) or from the pause menu (under **Controller**).
Changes apply at once, while you play, and are saved when you close the screen. For the keys and buttons that
work on the screen, see [controls](controls.md#settings).

## What "Console" means

A choice marked **Console** is the original Xbox 360 release's own value: pick it and that part of the game
looks and runs as it did on the console. Draw Distance, Shadow Quality and Anisotropic Filtering start at
Console; the frame rate and the 3D resolution start higher (they follow your monitor and window).

No option goes below the original's look and performance. The lowest frame rate is the original's 30, the
smallest 3D resolution is the console's 1040x600, and the lowest draw distance, shadows and texture filtering are
the original's.

## Display

| Option | Choices | Default |
|---|---|---|
| Display Mode | Windowed, Fullscreen | Windowed |
| Resolution | Window (or Display), then sizes from 1280x720 up | Window |
| 3D Resolution | 1040x600 (Console), Match resolution, larger sizes | Match resolution |
| Frame Rate | 30 (Console), 60, 120, 144, Match display, Unlimited | Match display |
| Vertical Sync | On, Off | On |
| HUD | Shown, Hidden | Shown |

### Display Mode

**Fullscreen** is borderless full screen on the monitor the window is on. F11 or Alt+Enter switches it too.

### Resolution

The size of the picture the game draws. **Window** (shown as **Display** in full screen) follows the window or
the monitor. The other choices are 16:9 sizes that fit on your monitor: 1280x720, 1366x768, 1600x900,
1920x1080, 2560x1440, 3200x1800, 3840x2160 and 5120x2880. In a window, picking a size resizes the window to
it.

The menus and the HUD keep the original's 1280x720 layout, scaled to fit. A screen of another shape gets black
bars at the sides or top and bottom. Text uses the game's own fonts, made for 720p, so it looks soft at high
resolutions.

### 3D Resolution

The size the 3D world is drawn at before it's scaled into the picture; the menus and HUD aren't affected.

- **1040x600 (Console)** is what the Xbox 360 drew, scaled up as it was on the console.
- **Match resolution** (the default) draws the world at the same size as the picture: one pixel per pixel.
- **Larger sizes**, up to twice the picture's width, draw more pixels than the screen has and shrink them,
  which smooths jagged edges. They cost more graphics power and video memory: about 0.7 GB at the largest,
  5120x2880.

### Frame Rate

The game always runs at its original 30 updates per second, so it plays at the same speed at any frame rate.
Above 30, the frames in between are drawn by blending smoothly between those updates.

- **30 (Console)** is the original: one frame per update, nothing blended.
- **60, 120, 144** cap the frame rate at that number.
- **Match display** (the default) draws at your monitor's refresh rate.
- **Unlimited** draws as fast as your computer can, but never above 1000 frames per second.

A few things still move at 30 steps per second at any frame rate: particles such as smoke, ragdolls, distant
zombies (drawn as flat images) and spinning wheels.

### Vertical Sync

Only with **Match display**; otherwise it's greyed out. **On** waits for the monitor before showing each frame,
so the picture never tears. **Off** still caps at the refresh rate but doesn't wait: a little less delay, and
the picture may tear. The fixed caps never wait for the monitor.

### HUD

**Hidden** takes the HUD off the screen: your stats, the button prompts, the crosshair, the compass and ammo
count, hit markers, messages and the vehicle's controls. The inventory, the death screen, scopes, menus, chat and
a vehicle's own menu still show. F1 shows or hides it at any time.

## Graphics

| Option | Choices | Default |
|---|---|---|
| Draw Distance | Console, High, Ultra | Console |
| Shadow Quality | Console, High, Ultra | Console |
| Anisotropic Filtering | Console, 2x, 4x, 8x, 16x | Console |
| Field of View | Console, 95° to 120° | Console |
| Brightness | -3 to +5 | Console |

### Draw Distance

How far away things are drawn, and how far they keep their full detail. Distances are in the game's units; a
person is about 180 units tall.

| | Console | High | Ultra |
|---|---|---|---|
| Fog ends at | 32000 | 36000 | 40000 |
| Towns and props | 22000 | 30000 | 36000 |
| Vehicles | 20000 | 30000 | 36000 |
| Distant zombies | 10000 | 15000 | 20000 |
| Grass | 4000 | 6000 | 8000 |
| Full trees (flat images beyond) | 5500 | 8250 | 11000 |
| Full-detail buildings | 2000 | 4000 | 6000 |

High and Ultra also draw more distant zombies and more copies of each prop at once. The land itself reaches
as far as in the original in every preset; the presets fill it in. Nothing about play changes: zombies, loot,
pickups and collisions behave the same in every preset.

### Shadow Quality

The shadows the sun casts. Above Console, shadows are sharper and reach further, the shadows of trees have
smooth outlines instead of jagged ones, and the shadows of distant people and zombies start at their feet instead
of a step away.

| | Console | High | Ultra |
|---|---|---|---|
| Near you: one shadow pixel covers | 2 units | 1 unit | 0.5 units |
| Further out: one shadow pixel covers | 5 units | 2 units | 1.5 units |
| Further out: area covered (across) | 5120 units | 8192 units | 12288 units |
| Video memory | 10 MB | 160 MB | 640 MB |

On a high-end graphics card at 1280x720, High adds under 0.4 ms per frame and Ultra 0.4–0.7 ms.

### Anisotropic Filtering

How sharp textures stay when you see them at a low angle: a road ahead of you, a field, a wall beside you.
**Console** is the original's filtering, where the ground blurs a few metres ahead. **2x** to **16x** keep the
texture's detail further into the distance; higher is sharper.

### Field of View

How wide you see, in degrees across a 16:9 screen. **Console** is the original's: about 91° across (60° top to
bottom). The wider choices widen every view by the same proportion, so aiming, scopes, third person and vehicles
keep their zoom relative to the normal view. The gun in your hands keeps its original size.

### Brightness

The game's own brightness, which the original never offered on its menus: it scales the light from the sun, the
sky and lamps. Each step up makes lit surfaces brighter, up to twice as bright at +5, while shadows and the night
sky stay dark; steps down make everything darker. It doesn't change the HUD or menus.

## Audio

| Option | Choices | Default |
|---|---|---|
| Master Volume | 0% to 100% | 100% |
| Music Volume | 0% to 100% | 100% |
| Effects Volume | 0% to 100% | 100% |
| Voice Chat | Push to talk, Voice activation, Off | Push to talk |
| Voice Quality | Modern, Classic, Uncompressed | Modern |
| Voice Volume | 0% to 100% | 100% |

100% is the original's level. Master sets everything; Music sets the theme song; Effects sets everything else
(weapons, zombies, vehicles, the world, menu sounds). Each step changes the loudness evenly: 50% sounds about half
as loud.

**Voice Chat** is how you talk in multiplayer: hold B or the mouse's side button (push to talk), or talk whenever
your microphone hears you (voice activation). **Voice Quality** is what you send: Modern, Classic (like an Xbox 360
headset) or Uncompressed (for a local network). **Voice Volume** is how loud other players are, together with
Master. See [multiplayer](multiplayer.md#voice-chat).

## Controls

| Option | Choices | Default |
|---|---|---|
| Mouse Sensitivity | 1–50 | 12 |
| Invert Mouse | On, Off | Off |
| Sprint | Hold, Toggle | Hold |
| Controller In Background | On, Off | Off |

- **Mouse Sensitivity:** how far the view turns for each movement of the mouse (12 is 0.12 degrees per mouse
  count). The view still turns slower while aiming and through scopes, as it does with a controller.
- **Invert Mouse:** moving the mouse forward looks down. This is for the mouse only.
- **Sprint:** **Hold** sprints while Shift is held; **Toggle** makes Shift switch sprinting on and off, like
  clicking the controller's left stick.
- **Controller In Background:** **Off** ignores the controller while the game's window isn't in front, so you
  can use it elsewhere. **On** lets it keep playing the game.

The controller's own look sensitivity and invert are in the original's **Controller** screen in the pause
menu. As in the original, they reset each time the game starts.

## settings.json

The same settings, plus two that only the file has, are kept in `settings.json`:

- **Linux:** `~/.config/ApocZ-Native/settings.json` (or under `$XDG_CONFIG_HOME` if it's set)
- **Windows:** `%APPDATA%\ApocZ-Native\settings.json`

The game creates the file on first start. A missing key gets its default, and the game writes the file back so
every key is there to edit. If the file can't be read, the game starts with the defaults and saves them over
it. Edit the file while the game is closed: the game writes the whole file whenever you close **Settings**,
switch full screen or add an address, which replaces changes made by hand in the meantime.

With every value at its default, the file looks like this:

```json
{
  "Controls": {
    "KeyboardAndMouse": true,
    "MouseSensitivity": 0.12,
    "InvertMouseY": false,
    "ToggleSprint": false,
    "ControllerInBackground": false
  },
  "Detail": {
    "DrawDistance": "Console",
    "ShadowQuality": "Console",
    "AnisotropicFiltering": 1,
    "FieldOfView": 0,
    "Brightness": 0
  },
  "Graphics": {
    "FrameRate": 0,
    "VSync": true,
    "Fullscreen": false,
    "Width": 0,
    "Height": 0,
    "SceneWidth": 0,
    "SceneHeight": 0,
    "ShowHud": true
  },
  "Network": {
    "Addresses": []
  },
  "Audio": {
    "Master": 100,
    "Music": 100,
    "Effects": 100,
    "VoiceChat": "PushToTalk",
    "VoiceQuality": "Modern",
    "VoiceVolume": 100
  }
}
```

### Controls

| Key | Default | Meaning |
|---|---|---|
| `KeyboardAndMouse` | `true` | Keyboard and mouse input (file only) |
| `MouseSensitivity` | `0.12` | Degrees of turn per mouse count |
| `InvertMouseY` | `false` | Invert Mouse |
| `ToggleSprint` | `false` | Sprint: `false` Hold, `true` Toggle |
| `ControllerInBackground` | `false` | Controller In Background |

With `KeyboardAndMouse` set to `false`, the game ignores the keyboard and mouse (F11 and Alt+Enter included)
and always shows the controller's button prompts. The Settings screen still works with the controller, and the
keyboard can still type a name on **Set Character** or an address in **Add Address**.

### Detail

| Key | Default | Values |
|---|---|---|
| `DrawDistance` | `"Console"` | `"Console"`, `"High"`, `"Ultra"` |
| `ShadowQuality` | `"Console"` | `"Console"`, `"High"`, `"Ultra"` |
| `AnisotropicFiltering` | `1` | `1` (Console), `2`, `4`, `8`, `16` |
| `FieldOfView` | `0` | `0` (Console), or degrees across at 16:9: `95` to `120` (the file accepts 80 to 130) |
| `Brightness` | `0` | `0` (Console), `-3` to `5` |

### Graphics

| Key | Default | Meaning |
|---|---|---|
| `FrameRate` | `0` | Frame Rate (see below) |
| `VSync` | `true` | Vertical Sync, used with `FrameRate` `0` |
| `Fullscreen` | `false` | Display Mode |
| `Width`, `Height` | `0`, `0` | Resolution; `0` follows the window or monitor |
| `SceneWidth`, `SceneHeight` | `0`, `0` | 3D Resolution; `0` matches the Resolution |
| `ShowHud` | `true` | HUD |

- **`FrameRate`:** `30` is Console, `0` is Match display and `-1` is Unlimited. Any other number is a cap, so
  the file can hold caps the screen doesn't offer, such as `75` or `165`. A cap below 30 counts as 30, and
  nothing goes above 1000.
- **`SceneWidth`, `SceneHeight`:** from 1040x600 (the console's) up to 5120x2880.

### Network

| Key | Default | Meaning |
|---|---|---|
| `Addresses` | `[]` | Hosts to look for sessions at, beyond your local network |

Each entry is `"host"` or `"host:port"`, where host is an IPv4 address or a host name, for example
`["192.168.1.20", "friend.example.org:31417"]`. **Multiplayer → Add Address** adds entries here. See
[multiplayer](multiplayer.md#joining-by-address).

### Audio

| Key | Default | Meaning |
|---|---|---|
| `Master`, `Music`, `Effects` | `100` | Volumes in percent, `0` to `100` |
| `VoiceChat` | `"PushToTalk"` | `"PushToTalk"`, `"VoiceActivation"`, `"Off"` |
| `VoiceQuality` | `"Modern"` | `"Modern"`, `"Classic"`, `"Uncompressed"` |
| `VoiceVolume` | `100` | Other players' voices, in percent |
