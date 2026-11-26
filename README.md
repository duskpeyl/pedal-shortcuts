<div align="center">

# 🦶 Pedal Shortcuts

**Use your PC with your feet.**
Two USB foot pedals become keyboard shortcuts, with layers and a menu you drive entirely with the pedals: no typing, no mouse, no config files.

![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D6?logo=windows&logoColor=white) ![C#](https://img.shields.io/badge/C%23-.NET%20Framework%204-512BD4?logo=dotnet&logoColor=white) ![No dependencies](https://img.shields.io/badge/dependencies-none-2ea44f) ![Self-test](https://img.shields.io/badge/self%20test-55%20checks-2ea44f)

<img src="docs/images/menu-root.png" alt="The pedal menu" width="640">

</div>

---

## Why

Pedal Shortcuts was made for someone with tendonitis who can't comfortably type or use a mouse. Foot pedals already exist for dictation and gaming, but setting them up usually needs a keyboard. Here **everything**, including the setup, is done with the pedals:
- choosing what each pedal does
- finding an app's shortcuts
- creating layers
- undoing mistakes

## Features

| Feature | What it does |
|---|---|
| 🎚️ **Layers** | Each layer gives every pedal a job. A short tap on the left pedal switches layers, and a pop-up shows the new layer's name. |
| 📋 **Pedal menu** | Hold the left pedal for 1 second. Change pedal jobs, add, copy, rename, switch or delete layers, all by pedal. |
| 🔍 **Find shortcuts** | Reads the shortcuts of the app in front from its own menus. If there are few, Claude can search the web and read the official help pages. |
| ✨ **Recommended layer** | Claude picks the best found shortcut for each pedal. You review and adjust before anything is saved. |
| 🎮 **Browser games** | A game or web app in a browser tab is treated separately from the browser. Movement keys are held while the pedal is pressed. |
| ↩️ **Undo** | Every change can be undone from the first page. *Recent changes…* goes back up to 10 steps, deleted layers included. |
| 🛡️ **Safety** | Shortcuts that close, quit, lock or delete need confirming and are never repeated. *Release stuck keys* fixes a stuck Ctrl or Shift. |
| 🖼️ **Look** | Optional photo background, with a *blend with photo* style whose colours always meet 4.5:1 contrast. |

## Screenshots

<table>
  <tr>
    <td width="50%"><img src="docs/images/menu-recommend.png" alt="Recommended layer"><br><sub><b>Recommended layer.</b> One shortcut per pedal, reviewed before saving.</sub></td>
    <td width="50%"><img src="docs/images/menu-assign.png" alt="Choosing a pedal"><br><sub><b>Choosing a pedal.</b> Move to it, then select. Nothing changes by accident.</sub></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/images/menu-ask.png" alt="Web search question"><br><sub><b>Asked once per app.</b> The answer is remembered.</sub></td>
    <td width="50%"><img src="docs/images/menu-root.png" alt="First page"><br><sub><b>First page.</b> Undo sits one step above where the menu opens.</sub></td>
  </tr>
</table>

## Hardware

| Pedal set | Pedals | How it's read |
|---|---|---|
| **OM System RS-31N** | left · middle · right · small top | Sends F13–F16; caught by a keyboard hook so apps never see them |
| **Infinity IN-USB-3** | left · middle · right | Read directly over HID (treated as F17–F19) |

The **RS-31N left pedal is reserved**: tap = next layer, hold 1 s = open the menu.

### Default layers

| Layer | 4-pedal middle | 4-pedal right | 4-pedal top | 3-pedal left | 3-pedal middle | 3-pedal right |
|---|---|---|---|---|---|---|
| **Typing** | Ctrl+C | Ctrl+V | Enter | Backspace | Ctrl+Z | – |
| **Mouse** | – | – | – | right click | Space | hold left button |
| **Drawing** | Z | C | Up | Left | Down | Right |
| **Browser tabs** | – | – | – | Ctrl+Shift+Tab | Space | Ctrl+Tab |
| **WSD** | E | P | M | hold W | hold S | hold D |

A pedal can **send a key once**, **repeat it while held**, **hold it down** until released, or **click or hold a mouse button**.

## Using the menu

| | Down | Up | Select | Back |
|---|---|---|---|---|
| **4-pedal (RS-31N)** | middle | top | right | left |
| **3-pedal (Infinity)** | right | left | middle | the *Back* row at the end of every page |

The menu never takes focus, so the app you were using stays in front. Holding up or down scrolls, and lists wrap around.

## Finding shortcuts

```mermaid
flowchart LR
    A[App in front] --> B[Read its own menus]
    B -->|15 or more| D[Pick one, put it on a pedal]
    B -->|fewer| C{Search the web?<br/>asked once per app}
    C -->|yes| E[Claude searches and reads<br/>the official help page]
    E --> D
    D --> F[Or: make a recommended layer]
```

- **What is sent:** only the app's name, file name, maker and version. For a browser tab, only the tab's title and site, and only after you choose that tab and answer yes. Never window titles or document names.
- **What Claude can do:** web search and page reading for finding shortcuts. No tools at all for recommending, so it can only pick from shortcuts already found.
- **Checked before use:** results are checked by the app. Only real key combinations are kept, and risky shortcuts are never chosen for you.
- **Saved:** results go to `shortcuts-cache.json`, so each app is searched once.

## Install

**Requirements:**
- Windows 10 or 11. The C# compiler (`csc.exe`, .NET Framework 4) ships with Windows.
- WSL to run `build.sh`.
- Optional: the [Claude Code](https://claude.com/claude-code) CLI in WSL, for web search.

```bash
./build.sh --start
```

This compiles `PedalShortcuts.exe` into `%LOCALAPPDATA%\PedalShortcuts`, runs the self-test, and starts the app in the tray. An existing `pedal-shortcuts.json` there is **never overwritten**; the repo copy is only used for a first install. To start with Windows, put a shortcut to the exe in your Startup folder.

**Tray menu** (right-click): Open pedal menu · Next layer · Reload config · Open config · Exit.

## Configuration

Everything can be set from the pedal menu. For reference, `pedal-shortcuts.json` looks like this (the comments are only for explanation; the real file is plain JSON):

```jsonc
{
  "layerSwitch": "F13",            // the reserved pedal
  "menuHoldMs": 1000,              // hold this long to open the menu
  "repeatByDefault": true,         // plain strings repeat while held
  "layers": [
    { "name": "Typing", "pedals": {
        "F14": "Ctrl+C",                           // tap (repeats while held)
        "F15": { "keys": "Ctrl+V", "repeat": false }, // once per press
        "F17": { "hold": "W" },                    // held until released
        "F19": { "click": "Right" }                // mouse click
    } }
  ]
}
```

Also stored here, all set from the menu:
- `menuBackground`, `menuBackgroundDim` and `menuStyle` (`dark` / `blend`)
- `webSearch`: the remembered answers to "search the web for this app?"
- `claude`: the WSL distro, user, CLI path and model (default `claude-haiku-5-5`)

## Diagnostics

| Command | What it does |
|---|---|
| `PedalShortcuts.exe --selftest` | Runs the 55 built-in checks and writes `selftest.txt` |
| `--menu-preview out.png <page> [photo] [dark\|blend]` | Renders a menu page (`root`, `found`, `assign`, `ask`, `recommend`) to an image |
| `--search-test "App" app.exe out.txt [maker] [version]` | Runs one real web search plus a recommended layer (`web:<site>` for a browser tab) |
| `--tab-test 5 out.txt` | After 5 s, writes what the menu sees for the window in front |

## Project layout

```
PedalShortcuts.cs   engine (keyboard hook, Infinity HID, layers, repeat/hold), config, tray app, self-test
Menu.cs             the pedal menu: pages, drawing, undo, safety checks, recommended layer
Discovery.cs        finding shortcuts: app menus, UI Automation, browser tabs, Claude search
ConfigDoc.cs        editing and saving pedal-shortcuts.json (keeps a .bak)
pedal-shortcuts.json  default layers
build.sh            build, install, self-test
Capture-*.ps1, RawKeys.cs, PedalHid.cs   tools used to capture what the pedals send
docs/images/        screenshots for this README
```
