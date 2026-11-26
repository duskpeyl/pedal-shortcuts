# Pedal Shortcuts

Turns two USB foot pedals into keyboard shortcuts on Windows, with layers and a menu that is driven entirely by the pedals: no typing and no config files needed. Made for controlling a PC with the feet (tendonitis).

## Hardware

- **OM System RS-31N** (4 pedals): sends F13 left, F14 middle, F15 right, F16 top.
- **Infinity IN-USB-3** (3 pedals): read directly over HID and treated as F17 left, F18 middle, F19 right.

The RS-31N left pedal is reserved: a short tap switches to the next layer, and holding it for 1 second opens the pedal menu.

## Features

- **Layers**: each layer gives every pedal a job (a key combination, sent once, repeated while held, or held down; or a mouse click or hold). Defaults: Typing, Mouse, Drawing, Browser tabs, WSD.
- **Pedal menu** (no keyboard needed):
  - Navigate: RS-31N middle = down, top = up, right = select, left = back. Infinity: left = up, middle = select, right = down.
  - Change what each pedal does, add, copy, rename, switch and delete layers.
  - Undo for every change (last 10), a Back row on every page, and "Release stuck keys".
  - Optional photo background, with a "blend with photo" style.
- **Finding shortcuts** for the app in front:
  - First it reads the app's own menus.
  - If it finds few, it can ask Claude (Claude Code CLI in WSL, Haiku 5.5) to search the web and read the official help pages. It asks once per app and remembers the answer.
  - Only the app's name, file name, maker and version are sent. For a browser tab, only the tab's title and site are sent, and only after you choose that tab.
- **Recommended layer**: Claude picks one found shortcut per pedal. You review or change the picks before the layer is created.
- **Browser tabs** (games and web apps) are handled separately from the browser itself. In games, movement keys are held while the pedal is pressed.
- **Safety**: shortcuts that close, quit, lock or delete (Alt+F4, Ctrl+W, Ctrl+F4, Ctrl+Q, Win+L, Shift+Delete…) need confirming and are never repeated.

## Build and install

Requirements: Windows with the .NET Framework 4 compiler (`csc.exe`, part of Windows), and WSL for `build.sh` and the optional Claude search.

```bash
./build.sh --start
```

`build.sh` compiles `PedalShortcuts.exe` into `%LOCALAPPDATA%\PedalShortcuts`, runs the self-test (`--selftest`), and starts the app. It never overwrites an existing `pedal-shortcuts.json` there; the repo copy is only used for a first install.

## Files

| File | What it is |
|---|---|
| `PedalShortcuts.cs` | Engine (keyboard hook, Infinity HID, layers, repeat/hold), config, tray app, self-test |
| `Menu.cs` | The pedal menu: pages, drawing, undo, safety checks, recommended layer |
| `Discovery.cs` | Finding shortcuts: app menus, UI Automation, browser tabs, Claude search |
| `ConfigDoc.cs` | Editing and saving `pedal-shortcuts.json` (keeps a `.bak`) |
| `pedal-shortcuts.json` | Default layers |
| `Capture-*.ps1`, `RawKeys.cs`, `PedalHid.cs` | Tools used to capture what the pedals send |

## Diagnostics

- `PedalShortcuts.exe --selftest`: runs the built-in checks and writes `selftest.txt`.
- `PedalShortcuts.exe --menu-preview out.png [found|assign|root|ask|recommend] [photo] [dark|blend]`: renders a menu page to an image.
- `PedalShortcuts.exe --search-test "App name" app.exe out.txt [maker] [version]`: runs one real web search plus a recommended layer. Use `web:<site>` as the exe for a browser tab.
- `PedalShortcuts.exe --tab-test 5 out.txt`: after 5 s, shows what the menu sees for the window in front.
