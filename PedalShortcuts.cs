// PedalShortcuts: turns foot-pedal presses into keyboard/mouse shortcuts, with layers.
//
// - OM System RS-31N sends F13 (left), F14 (middle), F15 (right), F16 (top) as normal keys. A low-level keyboard
//   hook swallows those keys so apps never see them, and runs the action for the current layer instead.
// - Infinity IN-USB-3 (USB 05F3:00FF) sends raw HID reports, not keys. They are read directly and treated as
//   virtual keys F17 (left), F18 (middle), F19 (right), matching the old pedal-profiles layout.
// - Pedal auto-repeat from Windows is ignored; this program does its own repeat while a pedal is held.
//
// Build (from Windows, .NET Framework 4 compiler, C# 5 syntax only):
//   csc /target:winexe /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll PedalShortcuts.cs
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace PedalShortcuts
{
    // ---------------------------------------------------------------- actions

    enum ActionKind { None, Tap, Hold, Click, NextLayer }

    class PedalAction
    {
        public ActionKind Kind;
        public List<ushort> Keys = new List<ushort>();   // for Tap/Hold: modifiers first, main key last
        public MouseButton Button = MouseButton.None;     // for Click, or Hold of a mouse button
        public bool Repeat;                               // Tap only
        public string Text;                               // original config text, for logs

        public override string ToString() { return Kind + " " + Text + (Kind == ActionKind.Tap && Repeat ? " (repeats)" : ""); }
    }

    enum MouseButton { None, Left, Right, Middle }

    static class KeyNames
    {
        static readonly Dictionary<string, ushort> Named = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            {"Ctrl",0x11},{"Control",0x11},{"Shift",0x10},{"Alt",0x12},{"Win",0x5B},
            {"Enter",0x0D},{"Return",0x0D},{"Backspace",0x08},{"Tab",0x09},{"Space",0x20},{"Esc",0x1B},{"Escape",0x1B},
            {"Up",0x26},{"Down",0x28},{"Left",0x25},{"Right",0x27},{"Home",0x24},{"End",0x23},
            {"PgUp",0x21},{"PageUp",0x21},{"PgDn",0x22},{"PageDown",0x22},{"Delete",0x2E},{"Del",0x2E},{"Insert",0x2D},
            {"Menu",0x5D},{"PrintScreen",0x2C},
            // US-layout symbol keys, so shortcuts like "Ctrl+=" or "Ctrl+/" work.
            {"-",0xBD},{"Minus",0xBD},{"=",0xBB},{"Plus",0xBB},{"[",0xDB},{"]",0xDD},{";",0xBA},{"'",0xDE},
            {",",0xBC},{"Comma",0xBC},{".",0xBE},{"Period",0xBE},{"/",0xBF},{"\\",0xDC},{"`",0xC0},
            {"Del.",0x2E},{"Ins",0x2D},{"PageDn",0x22},{"Page Up",0x21},{"Page Down",0x22},{"Spacebar",0x20},{"Windows",0x5B},
        };

        static readonly Dictionary<int, string> Display = new Dictionary<int, string>
        {
            {0x11,"Ctrl"},{0x10,"Shift"},{0x12,"Alt"},{0x5B,"Win"},{0x0D,"Enter"},{0x08,"Backspace"},{0x09,"Tab"},{0x20,"Space"},
            {0x1B,"Esc"},{0x26,"Up"},{0x28,"Down"},{0x25,"Left"},{0x27,"Right"},{0x24,"Home"},{0x23,"End"},{0x21,"PgUp"},
            {0x22,"PgDn"},{0x2E,"Delete"},{0x2D,"Insert"},{0x5D,"Menu"},{0x2C,"PrintScreen"},
            {0xBD,"-"},{0xBB,"="},{0xDB,"["},{0xDD,"]"},{0xBA,";"},{0xDE,"'"},{0xBC,","},{0xBE,"."},{0xBF,"/"},{0xDC,"\\"},{0xC0,"`"},
        };

        static readonly Dictionary<int, string> Pedals = new Dictionary<int, string>
        {
            {0x7C,"4-pedal left (RS-31N)"},{0x7D,"4-pedal middle (RS-31N)"},{0x7E,"4-pedal right (RS-31N)"},{0x7F,"4-pedal top (RS-31N)"},
            {0x80,"3-pedal left (Infinity)"},{0x81,"3-pedal middle (Infinity)"},{0x82,"3-pedal right (Infinity)"},
        };

        public static string PedalName(int vk) { string n; return Pedals.TryGetValue(vk, out n) ? n : VkName(vk); }

        // Config/display name of one key, chosen so ParseKey reads it back to the same key.
        public static string Name(int vk)
        {
            string n;
            if (Display.TryGetValue(vk, out n)) return n;
            if ((vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9')) return ((char)vk).ToString();
            return VkName(vk);
        }

        // "ctrl + shift + s" -> "Ctrl+Shift+S"; modifiers first in a fixed order. Null if it is not a real key combination.
        public static string TryCanonical(string combo)
        {
            if (string.IsNullOrWhiteSpace(combo)) return null;
            combo = combo.Trim();
            if (combo.EndsWith("++")) combo = combo.Substring(0, combo.Length - 2) + "+Plus";
            else if (combo == "+") combo = "Plus";
            List<ushort> keys;
            try { keys = ParseCombo(combo); } catch { return null; }
            int[] modOrder = { 0x11, 0x10, 0x12, 0x5B };
            var mods = keys.Where(k => modOrder.Contains(k)).Distinct().OrderBy(k => Array.IndexOf(modOrder, (int)k)).ToList();
            var rest = keys.Where(k => !modOrder.Contains(k)).ToList();
            if (rest.Count > 1) return null;                       // two non-modifier keys is not a single shortcut
            if (rest.Count == 0 && mods.Count != 1) return null;   // e.g. "Win" alone is fine, "Ctrl+Shift" is not
            return string.Join("+", mods.Concat(rest).Select(k => Name(k)));
        }

        // Keys Windows needs flagged as "extended" when sent, or they arrive as numpad keys.
        public static readonly HashSet<ushort> Extended = new HashSet<ushort>
        { 0x21,0x22,0x23,0x24,0x25,0x26,0x27,0x28,0x2C,0x2D,0x2E,0x5B,0x5C,0x5D,0x6F,0x90,0xA3,0xA5 };

        public static MouseButton ParseMouse(string s)
        {
            switch (s.Trim().ToLowerInvariant())
            {
                case "left": case "lbutton": case "mouseleft": return MouseButton.Left;
                case "right": case "rbutton": case "mouseright": return MouseButton.Right;
                case "middle": case "mbutton": case "mousemiddle": return MouseButton.Middle;
                default: return MouseButton.None;
            }
        }

        public static ushort ParseKey(string s)
        {
            s = s.Trim();
            ushort vk;
            if (Named.TryGetValue(s, out vk)) return vk;
            if (s.Length == 1)
            {
                char c = char.ToUpperInvariant(s[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
            }
            if (s.Length >= 2 && (s[0] == 'F' || s[0] == 'f'))
            {
                int n;
                if (int.TryParse(s.Substring(1), out n) && n >= 1 && n <= 24) return (ushort)(0x6F + n);
            }
            Keys k;
            if (Enum.TryParse(s, true, out k) && (int)k > 0 && (int)k < 256) return (ushort)k;
            throw new FormatException("Unknown key name '" + s + "'");
        }

        // "Ctrl+Shift+Tab" -> [Ctrl, Shift, Tab]
        public static List<ushort> ParseCombo(string combo)
        {
            var list = new List<ushort>();
            foreach (var part in combo.Split('+'))
            {
                if (part.Trim().Length == 0) throw new FormatException("Bad shortcut '" + combo + "'");
                list.Add(ParseKey(part));
            }
            return list;
        }

        public static string VkName(int vk)
        {
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            return ((Keys)vk).ToString();
        }
    }

    // ---------------------------------------------------------------- config

    class Layer
    {
        public string Name;
        public Dictionary<int, PedalAction> Actions = new Dictionary<int, PedalAction>();   // pedal vk -> action
    }

    class Config
    {
        public int RepeatDelayMs = 500;
        public int RepeatRateMs = 60;
        public int LayerSwitchVk = 0x7C;   // F13
        public bool RepeatByDefault = true;
        public int InfinityStateByte = 1;  // byte index of the pedal bitmask in a Windows HID read (byte 0 = report ID)
        public int MenuHoldMs = 1000;      // hold the layer-switch pedal this long to open the pedal menu
        public string MenuBackground = ""; // photo file name in the "backgrounds" folder, or "" for plain
        public double MenuBackgroundDim = 0.6;   // 0 = photo at full strength, 0.9 = almost hidden behind the dark tint
        public string MenuStyle = "dark";        // "dark" = white text on the darkened photo, "blend" = light card coloured from the photo
        // Remembered answers to "search the web for this app's shortcuts?", by program file (e.g. "claude.exe").
        public Dictionary<string, bool> WebSearch = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public ShortcutFinder.ClaudeSettings Claude = new ShortcutFinder.ClaudeSettings
        // Pinned to Haiku 5.5 (not the "haiku" alias, which moves to newer models). It is the fastest model;
        // Claude Code's fast mode only exists for Opus models, so there is no faster setting to add here.
        { Distro = "Ubuntu-Recovered", User = "dusk_peyl", Command = "/home/dusk_peyl/.local/bin/claude", Model = "claude-haiku-5-5" };
        public List<Layer> Layers = new List<Layer>();
        public HashSet<int> PedalKeys = new HashSet<int>();   // every vk the hook should swallow

        public static Config Load(string path) { return Parse(File.ReadAllText(path)); }

        public static Config Parse(string json)
        {
            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            var cfg = new Config();
            if (root.ContainsKey("menuHoldMs")) cfg.MenuHoldMs = Math.Max(300, Convert.ToInt32(root["menuHoldMs"]));
            if (root.ContainsKey("menuBackground"))
            {
                cfg.MenuBackground = Convert.ToString(root["menuBackground"]) ?? "";
                if (cfg.MenuBackground.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || cfg.MenuBackground.Contains(".."))
                    throw new FormatException("menuBackground must be a file name inside the backgrounds folder");
            }
            if (root.ContainsKey("menuBackgroundDim")) cfg.MenuBackgroundDim = Math.Max(0, Math.Min(0.95, Convert.ToDouble(root["menuBackgroundDim"])));
            if (root.ContainsKey("menuStyle"))
            {
                cfg.MenuStyle = (Convert.ToString(root["menuStyle"]) ?? "dark").Trim().ToLowerInvariant();
                if (cfg.MenuStyle != "dark" && cfg.MenuStyle != "blend") throw new FormatException("menuStyle must be \"dark\" or \"blend\"");
            }
            var web = root.ContainsKey("webSearch") ? root["webSearch"] as Dictionary<string, object> : null;
            if (web != null) foreach (var kv in web) cfg.WebSearch[kv.Key] = Convert.ToBoolean(kv.Value);
            var claude = root.ContainsKey("claude") ? root["claude"] as Dictionary<string, object> : null;
            if (claude != null)
            {
                if (claude.ContainsKey("wslDistro")) cfg.Claude.Distro = (string)claude["wslDistro"];
                if (claude.ContainsKey("wslUser")) cfg.Claude.User = (string)claude["wslUser"];
                if (claude.ContainsKey("command")) cfg.Claude.Command = (string)claude["command"];
                if (claude.ContainsKey("model")) cfg.Claude.Model = (string)claude["model"];
            }
            foreach (var v in new[] { cfg.Claude.Distro, cfg.Claude.User, cfg.Claude.Command, cfg.Claude.Model })
                if (string.IsNullOrEmpty(v) || v.Any(c => char.IsWhiteSpace(c) || c == '"' || c == '&' || c == '|' || c == ';'))
                    throw new FormatException("claude settings must be single words without spaces or shell symbols");
            // Built-in pedal names are always swallowed, so a pedal with nothing assigned never leaks its F-key to apps.
            foreach (int vk in new[] { 0x7C, 0x7D, 0x7E, 0x7F, 0x80, 0x81, 0x82 }) cfg.PedalKeys.Add(vk);
            if (root.ContainsKey("repeatDelayMs")) cfg.RepeatDelayMs = Convert.ToInt32(root["repeatDelayMs"]);
            if (root.ContainsKey("repeatRateMs")) cfg.RepeatRateMs = Math.Max(15, Convert.ToInt32(root["repeatRateMs"]));
            if (root.ContainsKey("repeatByDefault")) cfg.RepeatByDefault = Convert.ToBoolean(root["repeatByDefault"]);
            if (root.ContainsKey("infinityStateByte")) cfg.InfinityStateByte = Convert.ToInt32(root["infinityStateByte"]);
            if (root.ContainsKey("layerSwitch")) cfg.LayerSwitchVk = KeyNames.ParseKey((string)root["layerSwitch"]);
            cfg.PedalKeys.Add(cfg.LayerSwitchVk);

            var layers = root["layers"] as System.Collections.ArrayList;
            if (layers == null || layers.Count == 0) throw new FormatException("Config needs at least one layer");
            foreach (Dictionary<string, object> l in layers)
            {
                var layer = new Layer { Name = (string)l["name"] };
                foreach (var kv in (Dictionary<string, object>)l["pedals"])
                {
                    int vk = KeyNames.ParseKey(kv.Key);
                    layer.Actions[vk] = ParseAction(kv.Value, cfg);
                    cfg.PedalKeys.Add(vk);
                }
                cfg.Layers.Add(layer);
            }
            return cfg;
        }

        static PedalAction ParseAction(object value, Config cfg)
        {
            var a = new PedalAction();
            var s = value as string;
            if (s != null)
            {
                a.Text = s;
                if (s.Equals("next-layer", StringComparison.OrdinalIgnoreCase)) { a.Kind = ActionKind.NextLayer; return a; }
                a.Kind = ActionKind.Tap; a.Keys = KeyNames.ParseCombo(s); a.Repeat = cfg.RepeatByDefault;
                return a;
            }
            var o = (Dictionary<string, object>)value;
            if (o.ContainsKey("keys"))
            {
                a.Kind = ActionKind.Tap; a.Text = (string)o["keys"]; a.Keys = KeyNames.ParseCombo(a.Text);
                a.Repeat = o.ContainsKey("repeat") ? Convert.ToBoolean(o["repeat"]) : cfg.RepeatByDefault;
            }
            else if (o.ContainsKey("hold"))
            {
                a.Kind = ActionKind.Hold; a.Text = "hold " + o["hold"];
                a.Button = KeyNames.ParseMouse((string)o["hold"]);
                if (a.Button == MouseButton.None) a.Keys = KeyNames.ParseCombo((string)o["hold"]);
            }
            else if (o.ContainsKey("click"))
            {
                a.Kind = ActionKind.Click; a.Text = "click " + o["click"];
                a.Button = KeyNames.ParseMouse((string)o["click"]);
                if (a.Button == MouseButton.None) throw new FormatException("Unknown mouse button '" + o["click"] + "'");
            }
            else throw new FormatException("Pedal action needs \"keys\", \"hold\" or \"click\"");
            return a;
        }
    }

    // ---------------------------------------------------------------- output

    interface IOutput
    {
        void KeysDown(IList<ushort> keys);
        void KeysUp(IList<ushort> keys);
        void Mouse(MouseButton b, bool down);
    }

    class SendInputOutput : IOutput
    {
        public static readonly IntPtr Magic = new IntPtr(0x50454441);   // "PEDA": marks our own injected input

        [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
        [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion u; }

        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);

        static INPUT Key(ushort vk, bool up)
        {
            var i = new INPUT { type = 1 };
            i.u.ki.wVk = vk;
            i.u.ki.wScan = (ushort)MapVirtualKey(vk, 0);
            i.u.ki.dwFlags = (up ? 2u : 0u) | (KeyNames.Extended.Contains(vk) ? 1u : 0u);
            i.u.ki.dwExtraInfo = Magic;
            return i;
        }

        static void Send(List<INPUT> inputs)
        {
            if (inputs.Count > 0) SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }

        public void KeysDown(IList<ushort> keys) { Send(keys.Select(k => Key(k, false)).ToList()); }
        public void KeysUp(IList<ushort> keys) { Send(keys.Reverse().Select(k => Key(k, true)).ToList()); }

        public void Mouse(MouseButton b, bool down)
        {
            uint flag = b == MouseButton.Left ? 0x02u : b == MouseButton.Right ? 0x08u : 0x20u;
            if (!down) flag <<= 1;
            var i = new INPUT { type = 0 };
            i.u.mi.dwFlags = flag; i.u.mi.dwExtraInfo = Magic;
            Send(new List<INPUT> { i });
        }
    }

    // ---------------------------------------------------------------- engine

    // All pedal logic runs on one worker thread, fed by a queue, so hook callbacks stay fast.
    // Left pedal (layerSwitch): a tap moves to the next layer when released; holding it for MenuHoldMs opens the menu.
    // While the menu is open every pedal press goes to the menu instead of sending shortcuts.
    class Engine : IDisposable
    {
        enum EvType { Down, Up, RepeatTick, HoldTick, NextLayer, SetLayer, Reload, ReleaseAll, ReleaseStuck, Stop }
        struct Ev { public EvType Type; public int Vk; public int Generation; public object Payload; public ManualResetEventSlim Done; }

        class Held
        {
            public PedalAction Action; public int Generation; public System.Threading.Timer Timer;
            public bool LayerKey;   // the layer-switch pedal, waiting to see if it is a tap or a hold
            public bool MenuNav;    // a menu up/down pedal: repeats while held
        }

        static readonly HashSet<int> MenuNavKeys = new HashSet<int> { 0x7D, 0x7F, 0x80, 0x82 };   // down/up on both pedals

        readonly BlockingCollection<Ev> _queue = new BlockingCollection<Ev>();
        readonly Dictionary<int, Held> _held = new Dictionary<int, Held>();
        readonly IOutput _out;
        readonly Thread _thread;
        Config _cfg;
        volatile int _layer;
        int _generation;

        public event Action<int, Layer> LayerChanged;   // raised on the worker thread
        public event Action OpenMenuRequested;          // raised on the worker thread
        public event Action<int> MenuPedal;             // raised on the worker thread, for presses while the menu is open
        public volatile bool MenuOpen;                  // set true by the engine when opening; set false by the menu on close
        public Action<string> Log = delegate { };

        public Engine(Config cfg, IOutput output)
        {
            _cfg = cfg; _out = output;
            _thread = new Thread(Run) { IsBackground = true, Name = "PedalEngine" };
            _thread.Start();
        }

        public int LayerIndex { get { return _layer; } }
        public Config Config { get { return _cfg; } }

        public void PedalDown(int vk) { _queue.Add(new Ev { Type = EvType.Down, Vk = vk }); }
        public void PedalUp(int vk) { _queue.Add(new Ev { Type = EvType.Up, Vk = vk }); }
        public void NextLayer() { _queue.Add(new Ev { Type = EvType.NextLayer }); }
        // These two wait until the worker has applied the change, so callers can rely on LayerIndex/Config afterwards.
        public void SetLayer(int index) { AddAndWait(new Ev { Type = EvType.SetLayer, Vk = index }); }
        public void Reload(Config cfg, int layer) { AddAndWait(new Ev { Type = EvType.Reload, Payload = cfg, Vk = layer }); }

        void AddAndWait(Ev ev)
        {
            using (var done = new ManualResetEventSlim())
            {
                ev.Done = done;
                _queue.Add(ev);
                done.Wait(3000);
            }
        }

        void Run()
        {
            foreach (var ev in _queue.GetConsumingEnumerable())
            {
                try { Handle(ev); } catch (Exception ex) { Log("error: " + ex.Message); }
                finally { if (ev.Done != null) try { ev.Done.Set(); } catch (ObjectDisposedException) { } }
                if (ev.Type == EvType.Stop) break;
            }
        }

        System.Threading.Timer After(int ms, int period, EvType type, int vk, int gen)
        {
            return new System.Threading.Timer(_ => _queue.Add(new Ev { Type = type, Vk = vk, Generation = gen }), null, ms, period);
        }

        void Handle(Ev ev)
        {
            Held h;
            switch (ev.Type)
            {
                case EvType.Down:
                    if (_held.ContainsKey(ev.Vk)) return;   // Windows auto-repeat from the pedal: ignore
                    if (MenuOpen)
                    {
                        h = new Held { Generation = ++_generation, MenuNav = MenuNavKeys.Contains(ev.Vk) };
                        _held[ev.Vk] = h;
                        RaiseMenuPedal(ev.Vk);
                        if (h.MenuNav) h.Timer = After(_cfg.RepeatDelayMs, Math.Max(_cfg.RepeatRateMs, 120), EvType.RepeatTick, ev.Vk, h.Generation);
                        return;
                    }
                    if (ev.Vk == _cfg.LayerSwitchVk)
                    {
                        h = new Held { Generation = ++_generation, LayerKey = true };
                        _held[ev.Vk] = h;
                        h.Timer = After(_cfg.MenuHoldMs, Timeout.Infinite, EvType.HoldTick, ev.Vk, h.Generation);
                        return;
                    }
                    if (_layer >= _cfg.Layers.Count) _layer = 0;
                    PedalAction a;
                    if (!_cfg.Layers[_layer].Actions.TryGetValue(ev.Vk, out a)) { _held[ev.Vk] = new Held(); Log(KeyNames.VkName(ev.Vk) + ": nothing on this layer"); return; }
                    h = new Held { Action = a, Generation = ++_generation };
                    _held[ev.Vk] = h;
                    Log(KeyNames.VkName(ev.Vk) + " down -> " + a);
                    Start(a);
                    if (a.Kind == ActionKind.Tap && a.Repeat) h.Timer = After(_cfg.RepeatDelayMs, _cfg.RepeatRateMs, EvType.RepeatTick, ev.Vk, h.Generation);
                    break;

                case EvType.Up:
                    if (!_held.TryGetValue(ev.Vk, out h)) return;
                    _held.Remove(ev.Vk);
                    Finish(h);
                    if (h.LayerKey) SwitchLayer((_layer + 1) % _cfg.Layers.Count);   // released before the hold time: a tap
                    break;

                case EvType.RepeatTick:
                    if (!_held.TryGetValue(ev.Vk, out h) || h.Generation != ev.Generation) return;
                    if (h.MenuNav) { if (MenuOpen) RaiseMenuPedal(ev.Vk); }
                    else if (h.Action != null) Start(h.Action);
                    break;

                case EvType.HoldTick:
                    if (!_held.TryGetValue(ev.Vk, out h) || h.Generation != ev.Generation || !h.LayerKey) return;
                    ReleaseAll();          // also turns this pedal into "ignored until released"
                    MenuOpen = true;
                    Log("menu requested");
                    var open = OpenMenuRequested;
                    if (open != null) open();
                    break;

                case EvType.NextLayer: SwitchLayer((_layer + 1) % _cfg.Layers.Count); break;
                case EvType.SetLayer: SwitchLayer(Math.Max(0, Math.Min(ev.Vk, _cfg.Layers.Count - 1))); break;

                case EvType.Reload:
                    ReleaseAll();
                    _cfg = (Config)ev.Payload;
                    _layer = Math.Max(0, Math.Min(ev.Vk, _cfg.Layers.Count - 1));
                    var changed = LayerChanged;
                    if (changed != null) changed(_layer, _cfg.Layers[_layer]);
                    break;

                case EvType.ReleaseAll:
                case EvType.Stop:
                    ReleaseAll();
                    break;
                case EvType.ReleaseStuck:
                    ReleaseAll();
                    // Only keys Windows reports as down get a key-up, so a stray Alt/Win release can't open a menu.
                    var stuck = new ushort[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C }   // L/R Shift, Ctrl, Alt, Win
                        .Where(k => (GetAsyncKeyState(k) & 0x8000) != 0).ToList();
                    if (stuck.Count > 0) { _out.KeysUp(stuck); Log("released stuck keys: " + string.Join(",", stuck.Select(k => KeyNames.VkName(k)))); }
                    break;
            }
        }

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

        // Menu "Release stuck keys": lets go of anything a pedal holds plus any Ctrl/Shift/Alt/Win Windows thinks is down.
        public void ReleaseStuckKeys() { _queue.Add(new Ev { Type = EvType.ReleaseStuck }); }

        void RaiseMenuPedal(int vk) { var m = MenuPedal; if (m != null) m(vk); }

        void Start(PedalAction a)
        {
            switch (a.Kind)
            {
                case ActionKind.Tap: _out.KeysDown(a.Keys); _out.KeysUp(a.Keys); break;
                case ActionKind.Hold:
                    if (a.Button != MouseButton.None) _out.Mouse(a.Button, true); else _out.KeysDown(a.Keys);
                    break;
                case ActionKind.Click: _out.Mouse(a.Button, true); _out.Mouse(a.Button, false); break;
                case ActionKind.NextLayer: SwitchLayer((_layer + 1) % _cfg.Layers.Count); break;
            }
        }

        void Finish(Held h)
        {
            if (h.Timer != null) h.Timer.Dispose();
            if (h.Action != null && h.Action.Kind == ActionKind.Hold)
            {
                if (h.Action.Button != MouseButton.None) _out.Mouse(h.Action.Button, false); else _out.KeysUp(h.Action.Keys);
            }
        }

        // Releases anything a pedal is holding down. Pedals still physically held are kept as "ignored until released".
        void ReleaseAll()
        {
            foreach (var vk in _held.Keys.ToList())
            {
                Finish(_held[vk]);
                _held[vk] = new Held();
            }
        }

        void SwitchLayer(int index)
        {
            ReleaseAll();
            _layer = index;
            Log("layer " + (_layer + 1) + ": " + _cfg.Layers[_layer].Name);
            var handler = LayerChanged;
            if (handler != null) handler(_layer, _cfg.Layers[_layer]);
        }

        public void Dispose()
        {
            _queue.Add(new Ev { Type = EvType.Stop });
            _thread.Join(2000);
        }
    }

    // ---------------------------------------------------------------- inputs

    // Swallows pedal keys (F13...) system-wide and forwards them to the engine. Runs on its own thread with its own
    // message loop, so a busy window can never delay typing (Windows drops hooks that respond slowly).
    class KeyboardHook : IDisposable
    {
        delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
        [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

        readonly HookProc _proc;   // keep alive
        IntPtr _hook;
        uint _threadId;
        readonly Func<Config> _cfg;
        readonly Engine _engine;
        readonly bool _acceptInjected;

        public KeyboardHook(Engine engine, Func<Config> cfg, bool acceptInjected)
        {
            _engine = engine; _cfg = cfg; _acceptInjected = acceptInjected;
            _proc = Callback;
            var ready = new ManualResetEventSlim();
            int error = 0;
            var t = new Thread(() =>
            {
                _threadId = GetCurrentThreadId();
                _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero) error = Marshal.GetLastWin32Error();
                ready.Set();
                if (_hook == IntPtr.Zero) return;
                MSG m;
                while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
                UnhookWindowsHookEx(_hook);
            }) { IsBackground = true, Name = "KeyboardHook" };
            t.Start();
            ready.Wait();
            if (_hook == IntPtr.Zero) throw new InvalidOperationException("Keyboard hook failed: " + error);
        }

        IntPtr Callback(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(KBDLLHOOKSTRUCT));
                bool injected = (k.flags & 0x10) != 0;
                bool ours = k.dwExtraInfo == SendInputOutput.Magic;
                if (!ours && (!injected || _acceptInjected) && _cfg().PedalKeys.Contains((int)k.vkCode))
                {
                    int msg = w.ToInt32();
                    if (msg == 0x100 || msg == 0x104) _engine.PedalDown((int)k.vkCode);
                    else if (msg == 0x101 || msg == 0x105) _engine.PedalUp((int)k.vkCode);
                    return new IntPtr(1);   // swallow: apps never see the pedal's own key
                }
            }
            return CallNextHookEx(_hook, code, w, l);
        }

        public void Dispose() { PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero); }
    }

    // Reads the Infinity IN-USB-3 directly (it sends HID reports, not keys) and maps L/M/R to F17/F18/F19.
    class InfinityReader : IDisposable
    {
        const ushort Vid = 0x05F3, Pid = 0x00FF;
        static readonly int[] PedalVks = { 0x80 /*F17*/, 0x81 /*F18*/, 0x82 /*F19*/ };

        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
        [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr hwnd, int flags);
        [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, int i, ref SP_DEVICE_INTERFACE_DATA d);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr detail, int size, out int req, IntPtr info);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string n, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);
        [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid g; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, Version; }

        readonly Engine _engine;
        readonly Func<Config> _cfg;
        readonly Thread _thread;
        volatile bool _stop;
        FileStream _stream;
        public Action<string> Log = delegate { };

        public InfinityReader(Engine engine, Func<Config> cfg)
        {
            _engine = engine; _cfg = cfg;
            _thread = new Thread(Run) { IsBackground = true, Name = "Infinity" };
            _thread.Start();
        }

        static List<string> FindPaths()
        {
            var paths = new List<string>();
            Guid g; HidD_GetHidGuid(out g);
            IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12 /* PRESENT|INTERFACEDEVICE */);
            try
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d); i++)
                {
                    int req; SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    IntPtr detail = Marshal.AllocHGlobal(req);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref d, detail, req, out req, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4));
                        using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                        {
                            if (h.IsInvalid) continue;
                            var a = new HIDD_ATTRIBUTES(); a.Size = Marshal.SizeOf(a);
                            if (HidD_GetAttributes(h, ref a) && a.VendorID == Vid && a.ProductID == Pid) paths.Add(path);
                        }
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return paths;
        }

        void Run()
        {
            bool reportedMissing = false;
            while (!_stop)
            {
                try
                {
                    var paths = FindPaths();
                    if (paths.Count == 0)
                    {
                        if (!reportedMissing) { Log("Infinity pedal not connected (checking every 3 s)"); reportedMissing = true; }
                        Thread.Sleep(3000); continue;
                    }
                    var handle = CreateFile(paths[0], 0xC0000000 /* read|write */, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (handle.IsInvalid) { Log("Infinity pedal found but could not be opened: " + Marshal.GetLastWin32Error()); Thread.Sleep(3000); continue; }
                    reportedMissing = false;
                    Log("Infinity pedal connected");
                    using (_stream = new FileStream(handle, FileAccess.Read, 64, false))
                    {
                        var buf = new byte[64];
                        int prev = 0;
                        int n;
                        while (!_stop && (n = _stream.Read(buf, 0, buf.Length)) > 0)
                        {
                            int idx = _cfg().InfinityStateByte;
                            int state = idx < n ? buf[idx] & 0x07 : 0;
                            for (int bit = 0; bit < 3; bit++)
                            {
                                bool was = (prev & (1 << bit)) != 0, now = (state & (1 << bit)) != 0;
                                if (now && !was) _engine.PedalDown(PedalVks[bit]);
                                if (!now && was) _engine.PedalUp(PedalVks[bit]);
                            }
                            prev = state;
                        }
                        for (int bit = 0; bit < 3; bit++) if ((prev & (1 << bit)) != 0) _engine.PedalUp(PedalVks[bit]);
                    }
                    Log("Infinity pedal disconnected");
                }
                catch (Exception ex) { if (!_stop) { Log("Infinity: " + ex.Message); Thread.Sleep(3000); } }
            }
        }

        public void Dispose()
        {
            _stop = true;
            try { if (_stream != null) _stream.Dispose(); } catch { }
        }
    }

    // ---------------------------------------------------------------- UI

    // Large, click-through-safe banner that shows the layer name without taking focus.
    class LayerBanner : Form
    {
        readonly Label _label;
        readonly System.Windows.Forms.Timer _hide;

        public LayerBanner()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.Manual; BackColor = Color.FromArgb(32, 32, 32); Opacity = 0.92;
            _label = new Label
            {
                Dock = DockStyle.Fill, ForeColor = Color.White, TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 22f, FontStyle.Bold)
            };
            Controls.Add(_label);
            _hide = new System.Windows.Forms.Timer { Interval = 1400 };
            _hide.Tick += delegate { _hide.Stop(); Hide(); };
            var h = Handle;   // create the window now so other threads can BeginInvoke
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 /* NOACTIVATE */ | 0x00000080 /* TOOLWINDOW */ | 0x00000008 /* TOPMOST */;
                return cp;
            }
        }

        public void ShowText(string text)
        {
            _label.Text = text;
            var size = TextRenderer.MeasureText(text, _label.Font);
            var area = Screen.PrimaryScreen.WorkingArea;
            Width = size.Width + 60; Height = size.Height + 30;
            Left = area.Left + (area.Width - Width) / 2; Top = area.Bottom - Height - 40;
            Show();
            _hide.Stop(); _hide.Start();
        }
    }

    class TrayApp : ApplicationContext
    {
        readonly NotifyIcon _tray;
        readonly LayerBanner _banner = new LayerBanner();
        readonly Engine _engine;
        readonly KeyboardHook _hook;
        readonly InfinityReader _infinity;
        readonly ConfigDoc _doc;
        readonly MenuController _menu;
        readonly string _configPath;
        readonly Logger _log;
        int _shownLayer = -1;

        public TrayApp(string configPath, bool acceptInjected, Logger log)
        {
            _configPath = configPath; _log = log;
            var cfg = Config.Load(configPath);
            _doc = new ConfigDoc(configPath);
            _engine = new Engine(cfg, new SendInputOutput());
            _engine.Log = log.Write;
            var cache = new ShortcutCache(Path.Combine(Path.GetDirectoryName(configPath), "shortcuts-cache.json"));
            _menu = new MenuController(_engine, _doc, cache, () => _engine.Config.Claude, ApplyDoc, _banner.ShowText, log.Write);
            _engine.LayerChanged += (i, layer) => _banner.BeginInvoke(new Action(() => OnLayer(i, layer)));
            _engine.OpenMenuRequested += () => _menu.Ui.BeginInvoke(new Action(() => _menu.Open()));
            _engine.MenuPedal += vk => _menu.Ui.BeginInvoke(new Action(() => _menu.HandlePedal(vk)));
            _hook = new KeyboardHook(_engine, () => _engine.Config, acceptInjected);
            _infinity = new InfinityReader(_engine, () => _engine.Config);
            _infinity.Log = log.Write;

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open pedal menu", null, delegate { _engine.MenuOpen = true; _menu.Open(); });
            menu.Items.Add("Next layer", null, delegate { _engine.NextLayer(); });
            menu.Items.Add("Reload config", null, delegate { Reload(); });
            menu.Items.Add("Open config", null, delegate { System.Diagnostics.Process.Start("notepad.exe", "\"" + _configPath + "\""); });
            menu.Items.Add("Exit", null, delegate { ExitThread(); });
            _tray = new NotifyIcon { Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
            OnLayer(0, cfg.Layers[0]);
            log.Write("started; config " + configPath + "; layers: " + string.Join(", ", cfg.Layers.Select(l => l.Name)));
        }

        // Called by the menu after it edits the config: save, reload, stay on (or move to) the given layer.
        void ApplyDoc(int layer)
        {
            _doc.Save();
            _engine.Reload(Config.Load(_configPath), layer);
        }

        void OnLayer(int i, Layer layer)
        {
            string text = "Layer " + (i + 1) + ": " + layer.Name;
            _tray.Text = ("Pedals - " + text).Length > 63 ? text : "Pedals - " + text;
            if (i != _shownLayer) _banner.ShowText(text);   // a reload on the same layer keeps the menu's own message
            _shownLayer = i;
        }

        void Reload()
        {
            try { _engine.Reload(Config.Load(_configPath), _engine.LayerIndex); _doc.Reload(); _banner.ShowText("Config reloaded"); _log.Write("config reloaded"); }
            catch (Exception ex) { MessageBox.Show(ex.Message, "Pedal config error"); }
        }

        protected override void ExitThreadCore()
        {
            _hook.Dispose(); _infinity.Dispose(); _engine.Dispose();
            _tray.Visible = false; _tray.Dispose(); _banner.Dispose(); _menu.Ui.Dispose();
            _log.Write("stopped");
            base.ExitThreadCore();
        }
    }

    class Logger
    {
        readonly string _path; readonly object _lock = new object();
        public Logger(string path) { _path = path; try { if (File.Exists(path) && new FileInfo(path).Length > 1000000) File.Delete(path); } catch { } }
        public void Write(string line)
        {
            lock (_lock) { try { File.AppendAllText(_path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line + Environment.NewLine); } catch { } }
        }
    }

    // ---------------------------------------------------------------- self-test

    class RecordingOutput : IOutput
    {
        public readonly ConcurrentQueue<string> Calls = new ConcurrentQueue<string>();
        static string Names(IEnumerable<ushort> keys) { return string.Join("+", keys.Select(k => KeyNames.VkName(k))); }
        public void KeysDown(IList<ushort> keys) { Calls.Enqueue("down " + Names(keys)); }
        public void KeysUp(IList<ushort> keys) { Calls.Enqueue("up " + Names(keys)); }
        public void Mouse(MouseButton b, bool down) { Calls.Enqueue("mouse " + b + (down ? " down" : " up")); }
        public List<string> Drain() { var l = new List<string>(); string s; while (Calls.TryDequeue(out s)) l.Add(s); return l; }
    }

    static class SelfTest
    {
        public static int Run(string configPath, TextWriter w)
        {
            int failures = 0;
            Action<string, bool> check = (name, ok) => { w.WriteLine((ok ? "PASS  " : "FAIL  ") + name); if (!ok) failures++; };
            var cfg = Config.Load(configPath);
            cfg.RepeatDelayMs = 100; cfg.RepeatRateMs = 25;   // fast timings for the test
            var rec = new RecordingOutput();
            int layerSeen = -1;
            using (var e = new Engine(cfg, rec))
            {
                e.LayerChanged += (i, l) => layerSeen = i;
                Func<List<string>> settle = () => { Thread.Sleep(60); return rec.Drain(); };

                check("config has 5 layers, first is Typing", cfg.Layers.Count == 5 && cfg.Layers[0].Name == "Typing");

                e.PedalDown(0x7D); e.PedalUp(0x7D);   // F14 tap on Typing
                var c = settle();
                check("Typing: middle pedal tap -> Ctrl+C once  [" + string.Join(", ", c) + "]",
                      c.SequenceEqual(new[] { "down ControlKey+C", "up ControlKey+C" }));

                e.PedalDown(0x7E); for (int i = 0; i < 5; i++) e.PedalDown(0x7E);   // F15 + Windows auto-repeats
                Thread.Sleep(220); e.PedalUp(0x7E);
                c = settle();
                int taps = c.Count(x => x == "down ControlKey+V");
                check("Typing: right pedal held -> Ctrl+V repeats (own timer, device repeats ignored)  [" + taps + " pastes]", taps >= 3 && taps <= 8);

                e.PedalDown(0x7C); e.PedalUp(0x7C); Thread.Sleep(60);
                check("left pedal tap -> layer 2 (Mouse)", e.LayerIndex == 1 && layerSeen == 1);

                e.PedalDown(0x82); Thread.Sleep(30); c = settle();
                check("Mouse: F19 down -> left button held  [" + string.Join(", ", c) + "]", c.SequenceEqual(new[] { "mouse Left down" }));
                e.PedalUp(0x82); c = settle();
                check("Mouse: F19 up -> left button released", c.SequenceEqual(new[] { "mouse Left up" }));

                e.PedalDown(0x80); Thread.Sleep(250); e.PedalUp(0x80); c = settle();
                check("Mouse: F17 held -> one right-click, no repeat  [" + string.Join(", ", c) + "]",
                      c.SequenceEqual(new[] { "mouse Right down", "mouse Right up" }));

                e.PedalDown(0x7D); c = settle(); e.PedalUp(0x7D);
                check("Mouse: middle pedal has no action -> nothing sent", c.Count == 0);

                e.PedalDown(0x7C); e.PedalUp(0x7C); e.PedalDown(0x7C); e.PedalUp(0x7C); e.PedalDown(0x7C); e.PedalUp(0x7C);
                Thread.Sleep(60); rec.Drain();
                check("three more taps -> layer 5 (WSD)", e.LayerIndex == 4);
                e.PedalDown(0x80); c = settle();
                check("WSD: F17 down -> W held", c.SequenceEqual(new[] { "down W" }));
                e.PedalDown(0x7C); e.PedalUp(0x7C); c = settle();
                check("WSD: switching layer while W held releases W first  [" + string.Join(", ", c) + "]", c.SequenceEqual(new[] { "up W" }) && e.LayerIndex == 0);
                e.PedalUp(0x80); c = settle();
                check("WSD: lifting the pedal afterwards sends nothing extra", c.Count == 0);

                e.PedalDown(0x7F); e.PedalUp(0x7F); c = settle();
                check("Typing: top pedal -> Enter  [" + string.Join(", ", c) + "]", c.SequenceEqual(new[] { "down Return", "up Return" }));
                e.PedalDown(0x80); e.PedalUp(0x80); c = settle();
                check("Typing: Infinity left -> Backspace", c.SequenceEqual(new[] { "down Back", "up Back" }));
                e.PedalDown(0x81); e.PedalUp(0x81); c = settle();
                check("Typing: Infinity middle -> Ctrl+Z", c.SequenceEqual(new[] { "down ControlKey+Z", "up ControlKey+Z" }));
            }
            check("arrow keys are sent as extended keys", KeyNames.Extended.Contains(KeyNames.ParseKey("Up")));

            // ---- pedal menu routing
            cfg = Config.Load(configPath);
            cfg.RepeatDelayMs = 100; cfg.RepeatRateMs = 25; cfg.MenuHoldMs = 200;
            rec = new RecordingOutput();
            using (var e = new Engine(cfg, rec))
            {
                int opened = 0; var menuKeys = new ConcurrentQueue<int>();
                e.OpenMenuRequested += () => opened++;
                e.MenuPedal += vk => menuKeys.Enqueue(vk);
                e.PedalDown(0x7C); Thread.Sleep(320);
                check("holding left 1 s opens the menu (no layer change)", opened == 1 && e.MenuOpen && e.LayerIndex == 0);
                e.PedalUp(0x7C); Thread.Sleep(40);
                check("releasing left after opening the menu does not switch layer", e.LayerIndex == 0);
                e.PedalDown(0x7E); e.PedalUp(0x7E); Thread.Sleep(40);
                int k; menuKeys.TryDequeue(out k);
                check("in the menu, right pedal goes to the menu and sends no shortcut", k == 0x7E && rec.Drain().Count == 0);
                e.PedalDown(0x7D); Thread.Sleep(420); e.PedalUp(0x7D); Thread.Sleep(40);
                int downs = menuKeys.Count(x => x == 0x7D);
                check("in the menu, holding middle scrolls repeatedly  [" + downs + "]", downs >= 2 && rec.Drain().Count == 0);
                e.MenuOpen = false;
                e.PedalDown(0x7D); e.PedalUp(0x7D); Thread.Sleep(60);
                check("after the menu closes, middle pedal sends Ctrl+C again", rec.Drain().SequenceEqual(new[] { "down ControlKey+C", "up ControlKey+C" }));
                e.PedalDown(0x7C); Thread.Sleep(80); e.PedalUp(0x7C); Thread.Sleep(40);
                check("a short tap on left still moves to the next layer", e.LayerIndex == 1);
                e.SetLayer(4);
                check("SetLayer waits and applies", e.LayerIndex == 4);
            }

            // ---- shortcut names from apps and Claude
            check("canonical: 'ctrl + shift + s' -> Ctrl+Shift+S", KeyNames.TryCanonical("ctrl + shift + s") == "Ctrl+Shift+S");
            check("canonical: 'Shift+Ctrl+N' -> Ctrl+Shift+N", KeyNames.TryCanonical("Shift+Ctrl+N") == "Ctrl+Shift+N");
            check("canonical: 'Ctrl++' -> Ctrl+=", KeyNames.TryCanonical("Ctrl++") == "Ctrl+=");
            check("canonical: 'Del' -> Delete, 'Win' -> Win", KeyNames.TryCanonical("Del") == "Delete" && KeyNames.TryCanonical("Win") == "Win");
            check("canonical: rejects chords and junk", KeyNames.TryCanonical("Ctrl+K, Ctrl+C") == null && KeyNames.TryCanonical("Ctrl+Shift") == null
                  && KeyNames.TryCanonical("Ctrl+A+B") == null && KeyNames.TryCanonical("rm -rf") == null);
            var parsed = ShortcutFinder.ParseClaude("{\"result\": \"Here you go: [{\\\"name\\\": \\\"Save\\\", \\\"keys\\\": \\\"Ctrl+S\\\"}, {\\\"name\\\": \\\"Bad\\\", \\\"keys\\\": \\\"Ctrl+K Ctrl+C\\\"}, {\\\"name\\\": \\\"Dup\\\", \\\"keys\\\": \\\"ctrl+s\\\"}]\"}");
            check("Claude answer: keeps valid shortcuts, drops chords and duplicates  [" + string.Join(", ", parsed.Select(f => f.Name + "=" + f.Keys)) + "]",
                  parsed.Count == 1 && parsed[0].Keys == "Ctrl+S" && parsed[0].Source == "Claude");

            // ---- menu edits to the config file (on a temporary copy)
            string tmp = Path.Combine(Path.GetTempPath(), "pedal-selftest-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.Copy(configPath, tmp);
                var doc = new ConfigDoc(tmp);
                doc.SetAction(0, 0x82, ConfigDoc.MakeKeys("Ctrl+S", ConfigDoc.Mode.Once));
                int idx = doc.AddLayer(doc.UniqueLayerName("Notepad"), 0);
                doc.SetAction(idx, 0x7E, ConfigDoc.MakeMouse("hold", "Left"));
                doc.Save();
                var c2 = Config.Load(tmp);
                PedalAction act;
                check("menu edit: new layer inserted after current", c2.Layers.Count == 6 && c2.Layers[1].Name == "Notepad" && idx == 1);
                check("menu edit: Infinity right on Typing = Ctrl+S once",
                      c2.Layers[0].Actions.TryGetValue(0x82, out act) && act.Kind == ActionKind.Tap && !act.Repeat && act.Text == "Ctrl+S");
                check("menu edit: hold-left mouse action saved", c2.Layers[1].Actions.TryGetValue(0x7E, out act) && act.Kind == ActionKind.Hold && act.Button == MouseButton.Left);
                check("menu edit: previous version kept as .bak", File.Exists(tmp + ".bak"));
                check("menu edit: description text", ConfigDoc.Describe(doc.GetAction(0, 0x82)) == "Ctrl+S (once)" && ConfigDoc.Describe(doc.GetAction(1, 0x7D)) == "(empty)");
                doc.DeleteLayer(1); doc.Save();
                check("menu edit: delete layer", Config.Load(tmp).Layers.Count == 5);
                check("menu edit: unique names", doc.UniqueLayerName("Typing") == "Typing 2");
                doc.SetSetting("menuBackground", "library.jpg"); doc.SetSetting("menuBackgroundDim", 0.5); doc.Save();
                var c3 = Config.Load(tmp);
                check("menu background setting saved", c3.MenuBackground == "library.jpg" && Math.Abs(c3.MenuBackgroundDim - 0.5) < 1e-9);
                bool rejected = false;
                try { Config.Parse("{\"menuBackground\": \"..\\\\secret.jpg\", \"layers\": [{\"name\": \"A\", \"pedals\": {}}]}"); } catch (FormatException) { rejected = true; }
                check("menu background must stay inside the backgrounds folder", rejected);
                doc.SetSetting("menuStyle", "blend"); doc.Save();
                check("menu style setting saved", Config.Load(tmp).MenuStyle == "blend" && new Config().MenuStyle == "dark");
                bool badStyle = false;
                try { Config.Parse("{\"menuStyle\": \"neon\", \"layers\": [{\"name\": \"A\", \"pedals\": {}}]}"); } catch (FormatException) { badStyle = true; }
                check("unknown menu style rejected", badStyle);
                check("new shortcuts: Enter, Ctrl+W, Alt+F4, Ctrl+C send once per press",
                      new[] { "Enter", "Ctrl+W", "Alt+F4", "Ctrl+C", "Ctrl+Shift+O" }.All(s => ConfigDoc.DefaultModeFor(s) == ConfigDoc.Mode.Once));
                check("new shortcuts: arrows, Backspace, Ctrl+Left, volume repeat while held",
                      new[] { "Down", "Backspace", "Ctrl+Left", "Shift+Right", "VolumeUp", "PgDn" }.All(s => ConfigDoc.DefaultModeFor(s) == ConfigDoc.Mode.Repeat)
                      && ConfigDoc.DefaultModeFor("Alt+Left") == ConfigDoc.Mode.Once);
                check("risky shortcuts are flagged (Alt+F4, Ctrl+W, Win+L, Shift+Delete) and never repeat",
                      new[] { "Alt+F4", "Ctrl+W", "Ctrl+F4", "Win+L", "Shift+Delete" }.All(s => ConfigDoc.RiskNote(s) != null && ConfigDoc.DefaultModeFor(s) == ConfigDoc.Mode.Once)
                      && ConfigDoc.RiskNote("Ctrl+C") == null && ConfigDoc.RiskNote("Delete") == null);
                // Undo: a snapshot taken before a change puts the file back exactly, deleted layer included.
                string beforeUndo = doc.Snapshot();
                int layersBefore = doc.LayerCount;
                doc.DeleteLayer(0); doc.SetAction(0, 0x7D, "Alt+Tab"); doc.Save();
                doc.Restore(beforeUndo); doc.Save();
                check("undo restores the file exactly (deleted layer comes back)",
                      doc.Snapshot() == beforeUndo && Config.Load(tmp).Layers.Count == layersBefore);
                bool badRestore = false;
                try { doc.Restore("{\"layers\": []}"); } catch (Exception) { badRestore = true; }
                check("undo refuses a broken copy and keeps the current file", badRestore && doc.Snapshot() == beforeUndo);
                doc.SetSetting("webSearch", new Dictionary<string, object> { { "claude.exe", true }, { "notepad.exe", false } }); doc.Save();
                var c4 = Config.Load(tmp);
                bool v1, v2;
                check("web search uses Haiku 5.5 by default", new Config().Claude.Model == "claude-haiku-5-5");
                check("browser tab title: browser name, profile and unread count removed",
                      AppInfo.PageTitleFrom("(3) 2048 - Google Chrome", "Chrome") == "2048"
                      && AppInfo.PageTitleFrom("Snake Game - Play Online - Google Chrome - Work", "Chrome") == "Snake Game - Play Online"
                      && AppInfo.PageTitleFrom("Tetris — Mozilla Firefox", "Firefox") == "Tetris"
                      && AppInfo.PageTitleFrom("Google Chrome", "Chrome") == "" && AppInfo.PageTitleFrom("New Tab - Google Chrome", "Chrome") == "");
                check("browser tab short name: first part of the title",
                      AppInfo.ShortTitle("2048 • Play the Free Online Game") == "2048" && AppInfo.ShortTitle("Snake") == "Snake"
                      && AppInfo.ShortTitle("Dinosaur Game — Chrome Dino T-Rex Run Online") == "Dinosaur Game"
                      && AppInfo.ShortTitle("Play the Official Tetris Game for Free | Tetris") == "Play the Official Tetris Game for Free");
                check("browser tab site read from the address",
                      AppInfo.SiteFromAddress("https://www.play2048.co/?x=1") == "play2048.co" && AppInfo.SiteFromAddress("tetris.com/play-tetris") == "tetris.com"
                      && AppInfo.SiteFromAddress("chrome://dino/") == "chrome://dino" && AppInfo.SiteFromAddress("search words here") == "");
                check("browser games: arrows and WASD held while pressed, other keys once",
                      ConfigDoc.GameModeFor("Up") == ConfigDoc.Mode.Hold && ConfigDoc.GameModeFor("d") == ConfigDoc.Mode.Hold
                      && ConfigDoc.GameModeFor("Space") == ConfigDoc.Mode.Once && ConfigDoc.GameModeFor("Ctrl+W") == ConfigDoc.Mode.Once);
                check("browser tab search names the page, browser and site, not a program",
                      ShortcutFinder.AboutApp(new AppInfo { IsPage = true, Name = "2048", BrowserName = "Google Chrome", Site = "play2048.co" })
                          == "a browser game or web app open in Google Chrome, at play2048.co");
                check("web search names the app's maker and version, and copes without them",
                      ShortcutFinder.AboutApp(new AppInfo { Exe = "code.exe", Maker = "Microsoft Corporation", Version = "1.144.1" })
                          == "executable code.exe, made by Microsoft Corporation, version 1.144.1"
                      && ShortcutFinder.AboutApp(new AppInfo { Exe = "talon.exe" }) == "executable talon.exe"
                      && ShortcutFinder.AboutApp(new AppInfo { Exe = "x.exe", Maker = "Evil\" Co" }) == "executable x.exe, made by Evil Co");
                // Recommended layer: only in-range list numbers, each once, never a risky shortcut, unknown pedals ignored.
                var recList = new List<FoundShortcut>
                {
                    new FoundShortcut { Name = "Play", Keys = "F9" }, new FoundShortcut { Name = "Record", Keys = "F5" },
                    new FoundShortcut { Name = "Close", Keys = "Alt+F4" }, new FoundShortcut { Name = "Undo", Keys = "Ctrl+Z" },
                };
                string answer = "Sure: {\"pedals\": {\"rs_middle\": 1, \"rs_right\": 2, \"rs_top\": 3, \"inf_left\": 1, \"inf_middle\": 99, " +
                                "\"bogus\": 4, \"inf_right\": \"4\"}, \"reason\": \"Play and record on the main pedals\"}";
                var picks = ShortcutFinder.ParseRecommendation(
                    new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "result", answer } }), recList);
                check("recommended layer keeps only valid, safe picks  [" + picks.Pedals.Count + "]",
                      picks.Pedals.Count == 3 && picks.Pedals[0x7D].Keys == "F9" && picks.Pedals[0x7E].Keys == "F5" && picks.Pedals[0x82].Keys == "Ctrl+Z"
                      && !picks.Pedals.ContainsKey(0x7F) && !picks.Pedals.ContainsKey(0x80) && !picks.Pedals.ContainsKey(0x81)
                      && picks.Reason == "Play and record on the main pedals");
                check("web search answers remembered per app (any letter case)",
                      c4.WebSearch.TryGetValue("Claude.EXE", out v1) && v1 && c4.WebSearch.TryGetValue("notepad.exe", out v2) && !v2
                      && !c4.WebSearch.ContainsKey("excel.exe") && new Config().WebSearch.Count == 0);
                // Blend colours must stay readable on any photo: white, black, blue, gold, and a two-tone image.
                var tones = new[] { Color.White, Color.Black, Color.FromArgb(30, 50, 170), Color.FromArgb(230, 190, 90), Color.FromArgb(120, 200, 120) };
                bool readable = true;
                foreach (var t in tones)
                    using (var bmp = new Bitmap(80, 60))
                    {
                        using (var gfx = Graphics.FromImage(bmp)) { gfx.Clear(t); gfx.FillRectangle(Brushes.DarkBlue, 0, 40, 80, 20); }
                        var p = BlendPalette.From(bmp);
                        readable &= BlendPalette.Contrast(p.Ink, p.Seen) >= 4.5 && BlendPalette.Contrast(p.Dim, p.Seen) >= 4.5
                                 && BlendPalette.Contrast(Color.White, p.Sel) >= 4.5 && BlendPalette.Contrast(p.Accent, p.Seen) >= 4.5;
                    }
                check("blend style colours readable on any photo (contrast 4.5:1)", readable);
            }
            finally { try { File.Delete(tmp); File.Delete(tmp + ".bak"); } catch { } }
            w.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
            return failures == 0 ? 0 : 1;
        }
    }

    // ---------------------------------------------------------------- entry

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string config = Path.Combine(dir, "pedal-shortcuts.json");
            bool acceptInjected = args.Contains("--accept-injected");   // testing only: treat injected F13.. as pedals
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--config") config = Path.GetFullPath(args[i + 1]);

            int pv = Array.IndexOf(args, "--menu-preview");
            if (pv >= 0 && pv + 1 < args.Length)
            {
                SetProcessDPIAware();
                Func<int, string> arg = i => pv + i < args.Length ? args[pv + i] : null;
                MenuPreview.Render(Path.GetFullPath(arg(1)), arg(2) ?? "found", arg(3), arg(4) == "blend",
                                   arg(5) != null ? double.Parse(arg(5), System.Globalization.CultureInfo.InvariantCulture) : 0.6);
                return 0;
            }

            // Diagnostics: PedalShortcuts.exe --search-test "WavePad Sound Editor" wavepad.exe out.txt ["NCH Software" 11.2]
            // (runs one real web search plus a recommended layer; maker and version are optional)
            int st = Array.IndexOf(args, "--search-test");
            if (st >= 0 && st + 3 < args.Length)
            {
                var cfg = File.Exists(config) ? Config.Load(config) : new Config();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string error;
                Func<int, string> opt = i => st + i < args.Length && !args[st + i].StartsWith("--") ? args[st + i] : "";
                // An exe argument of "web:<site>" tests a browser tab, e.g. --search-test "2048" web:play2048.co out.txt
                var testApp = args[st + 2].StartsWith("web:")
                    ? new AppInfo { IsPage = true, Name = AppInfo.ShortTitle(args[st + 1]), PageTitle = args[st + 1], Exe = "web:" + AppInfo.ShortTitle(args[st + 1]).ToLowerInvariant(),
                                    Site = args[st + 2].Substring(4), BrowserName = "Google Chrome" }
                    : new AppInfo { Name = args[st + 1], Exe = args[st + 2], Maker = opt(4), Version = opt(5) };
                var found = ShortcutFinder.FromClaude(testApp, cfg.Claude, CancellationToken.None, out error);
                using (var w = new StreamWriter(Path.GetFullPath(args[st + 3])))
                {
                    w.WriteLine("model " + cfg.Claude.Model + ", " + (int)sw.Elapsed.TotalSeconds + " s, " + (found == null ? "ERROR " + error : found.Count + " shortcuts"));
                    if (found != null) foreach (var f in found) w.WriteLine(f.Keys + "\t" + f.Name);
                    if (found != null && found.Count >= 3)
                    {
                        // Also ask for a recommended layer, compared against the config's first layer.
                        sw.Restart();
                        var doc = new ConfigDoc(config);
                        var rec = ShortcutFinder.Recommend(testApp, found,
                                                           vk => ConfigDoc.Describe(doc.GetAction(0, vk)), cfg.Claude, CancellationToken.None, out error);
                        w.WriteLine();
                        w.WriteLine("recommended layer, " + (int)sw.Elapsed.TotalSeconds + " s: " + (rec == null ? "ERROR " + error : rec.Reason));
                        if (rec != null) foreach (var kv in rec.Pedals) w.WriteLine(KeyNames.PedalName(kv.Key) + " -> " + kv.Value.Name + "  " + kv.Value.Keys);
                    }
                }
                return found == null ? 1 : 0;
            }

            // Diagnostics: PedalShortcuts.exe --tab-test 5 out.txt  (after 5 s, writes what the menu would see for the window in front)
            int tt = Array.IndexOf(args, "--tab-test");
            if (tt >= 0 && tt + 2 < args.Length)
            {
                Thread.Sleep(int.Parse(args[tt + 1]) * 1000);
                var front = AppInfo.Foreground();
                using (var w = new StreamWriter(Path.GetFullPath(args[tt + 2])))
                {
                    if (front == null) { w.WriteLine("no window in front"); return 1; }
                    w.WriteLine("program: " + front.Name + " (" + front.Exe + "), browser: " + front.IsBrowser);
                    w.WriteLine("tab title: " + front.PageTitle);
                    if (front.IsBrowser && front.PageTitle.Length > 0)
                    {
                        var tab = front.ForPage(); tab.ReadSite();
                        w.WriteLine("tab as app: " + tab.Name + "  key " + tab.Exe + "  site " + tab.Site);
                        w.WriteLine("search sends: " + ShortcutFinder.AboutApp(tab));
                    }
                }
                return 0;
            }

            if (args.Contains("--selftest"))
            {
                string outPath = Path.Combine(dir, "selftest.txt");
                using (var w = new StreamWriter(outPath)) { try { return SelfTest.Run(config, w); } catch (Exception ex) { w.WriteLine("CRASH " + ex); return 2; } }
            }

            bool created;
            using (new Mutex(true, "PedalShortcuts.SingleInstance", out created))
            {
                if (!created) { MessageBox.Show("Pedal Shortcuts is already running (see the tray icon).", "Pedal Shortcuts"); return 1; }
                var log = new Logger(Path.Combine(dir, "pedal-shortcuts.log"));
                try
                {
                    SetProcessDPIAware();   // crisp text on scaled displays
                    Application.EnableVisualStyles();
                    Application.Run(new TrayApp(config, acceptInjected, log));
                    return 0;
                }
                catch (Exception ex)
                {
                    log.Write("fatal: " + ex);
                    MessageBox.Show(ex.Message, "Pedal Shortcuts failed to start");
                    return 2;
                }
            }
        }
    }
}
