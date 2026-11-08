// Editable view of pedal-shortcuts.json used by the pedal menu. Edits change the raw JSON tree, then Save() writes it
// (keeping a .bak of the previous version) and the app reloads it through Config.Load, so both stay in sync.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace PedalShortcuts
{
    class ConfigDoc
    {
        public readonly string Path;
        Dictionary<string, object> _root;

        public ConfigDoc(string path) { Path = path; Reload(); }

        public void Reload() { _root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path)); }

        ArrayList LayerList { get { return (ArrayList)_root["layers"]; } }
        Dictionary<string, object> LayerAt(int i) { return (Dictionary<string, object>)LayerList[i]; }

        Dictionary<string, object> PedalsAt(int i)
        {
            var l = LayerAt(i);
            if (!l.ContainsKey("pedals") || !(l["pedals"] is Dictionary<string, object>)) l["pedals"] = new Dictionary<string, object>();
            return (Dictionary<string, object>)l["pedals"];
        }

        // Top-level settings such as "menuBackground". Null removes the setting (the app default applies).
        public object GetSetting(string key) { object v; return _root.TryGetValue(key, out v) ? v : null; }
        public void SetSetting(string key, object value) { if (value == null) _root.Remove(key); else _root[key] = value; }

        public int LayerCount { get { return LayerList.Count; } }
        public string LayerName(int i) { return (string)LayerAt(i)["name"]; }
        public List<string> LayerNames() { return Enumerable.Range(0, LayerCount).Select(LayerName).ToList(); }

        // The config key for a pedal vk ("F14"), matching any spelling already in the file.
        string PedalKey(Dictionary<string, object> pedals, int vk)
        {
            foreach (var k in pedals.Keys) { try { if (KeyNames.ParseKey(k) == vk) return k; } catch { } }
            return KeyNames.VkName(vk);
        }

        public object GetAction(int layer, int vk)
        {
            var p = PedalsAt(layer); object v;
            return p.TryGetValue(PedalKey(p, vk), out v) ? v : null;
        }

        public void SetAction(int layer, int vk, object action)
        {
            var p = PedalsAt(layer);
            string key = PedalKey(p, vk);
            if (action == null) p.Remove(key); else p[key] = action;
        }

        // Human description of an action, e.g. "Ctrl+C", "Ctrl+V (once)", "hold W", "right click", or "(empty)".
        public static string Describe(object action)
        {
            if (action == null) return "(empty)";
            var s = action as string;
            if (s != null) return s.Equals("next-layer", StringComparison.OrdinalIgnoreCase) ? "next layer" : s;
            var d = action as Dictionary<string, object>;
            if (d == null) return "?";
            if (d.ContainsKey("keys")) return d["keys"] + (d.ContainsKey("repeat") && !Convert.ToBoolean(d["repeat"]) ? " (once)" : "");
            if (d.ContainsKey("hold")) return "hold " + d["hold"];
            if (d.ContainsKey("click")) return d["click"].ToString().ToLowerInvariant() + " click";
            return "?";
        }

        public enum Mode { Repeat, Once, Hold, NotKeys }

        public static Mode ModeOf(object action)
        {
            if (action is string) return Mode.Repeat;   // repeatByDefault is true in this setup
            var d = action as Dictionary<string, object>;
            if (d == null) return Mode.NotKeys;
            if (d.ContainsKey("keys")) return d.ContainsKey("repeat") && !Convert.ToBoolean(d["repeat"]) ? Mode.Once : Mode.Repeat;
            if (d.ContainsKey("hold") && KeyNames.ParseMouse((string)d["hold"]) == MouseButton.None) return Mode.Hold;
            return Mode.NotKeys;
        }

        public static string KeysOf(object action)
        {
            if (action is string) return (string)action;
            var d = action as Dictionary<string, object>;
            if (d == null) return null;
            if (d.ContainsKey("keys")) return (string)d["keys"];
            if (d.ContainsKey("hold") && KeyNames.ParseMouse((string)d["hold"]) == MouseButton.None) return (string)d["hold"];
            return null;
        }

        // Safe default when a shortcut is first put on a pedal: only moving and deleting keys repeat while held,
        // so holding a pedal set to Enter, Ctrl+W or Alt+F4 can never send it again and again.
        public static Mode DefaultModeFor(string keys)
        {
            if (string.IsNullOrEmpty(keys) || RiskNote(keys) != null) return Mode.Once;
            var parts = keys.Split('+');
            string key = parts[parts.Length - 1];
            bool onlyCtrlShift = parts.Take(parts.Length - 1).All(m => m == "Ctrl" || m == "Shift");
            var repeating = new HashSet<string> { "Up", "Down", "Left", "Right", "PgUp", "PgDn", "Backspace", "Delete", "VolumeUp", "VolumeDown" };
            return onlyCtrlShift && repeating.Contains(key) ? Mode.Repeat : Mode.Once;
        }

        // In a browser game, movement keys (arrows, WASD) are held down while the pedal is pressed; everything else is sent once.
        public static Mode GameModeFor(string keys)
        {
            if (string.IsNullOrEmpty(keys) || RiskNote(keys) != null) return Mode.Once;
            var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Up", "Down", "Left", "Right", "W", "A", "S", "D" };
            return held.Contains(keys) ? Mode.Hold : Mode.Once;
        }

        public static object MakeKeys(string keys, Mode mode)
        {
            switch (mode)
            {
                case Mode.Once: return new Dictionary<string, object> { { "keys", keys }, { "repeat", false } };
                case Mode.Hold: return new Dictionary<string, object> { { "hold", keys } };
                default: return keys;
            }
        }

        public static object MakeMouse(string kind, string button)
        {
            return new Dictionary<string, object> { { kind, button } };   // kind: "click" or "hold"
        }

        public int AddLayer(string name, int after)
        {
            var layer = new Dictionary<string, object> { { "name", name }, { "pedals", new Dictionary<string, object>() } };
            int index = Math.Min(after + 1, LayerCount);
            LayerList.Insert(index, layer);
            return index;
        }

        public void DeleteLayer(int i) { if (LayerCount > 1) LayerList.RemoveAt(i); }
        public void RenameLayer(int i, string name) { LayerAt(i)["name"] = name; }

        public string UniqueLayerName(string wanted)
        {
            var names = new HashSet<string>(LayerNames(), StringComparer.OrdinalIgnoreCase);
            if (!names.Contains(wanted)) return wanted;
            for (int n = 2; ; n++) if (!names.Contains(wanted + " " + n)) return wanted + " " + n;
        }

        // Undo support: the whole file as text, and putting such a copy back (checked like a normal load).
        public string Snapshot() { return Json.Pretty(_root); }
        public void Restore(string text)
        {
            Config.Parse(text);
            _root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
        }

        // Shortcuts that close, lock or delete things. The menu asks before putting one on a pedal and never repeats it.
        static readonly Dictionary<string, string> Risky = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Alt+F4", "closes the window in front" },
            { "Ctrl+W", "closes the tab or window in front" },
            { "Ctrl+Shift+W", "closes the whole window in many apps" },
            { "Ctrl+F4", "closes the document or tab in front" },
            { "Ctrl+Q", "quits the app in many programs" },
            { "Ctrl+Shift+Q", "quits the app in many programs" },
            { "Win+L", "locks the computer" },
            { "Win+D", "hides every window (shows the desktop)" },
            { "Shift+Delete", "deletes files permanently, skipping the Recycle Bin" },
        };
        public static string RiskNote(string keys) { string n; return keys != null && Risky.TryGetValue(keys, out n) ? n : null; }

        public void Save()
        {
            string text = Json.Pretty(_root);
            Config.Parse(text);   // refuse to write anything the app could not load
            if (File.Exists(Path)) File.Copy(Path, Path + ".bak", true);
            File.WriteAllText(Path, text);
        }
    }

    static class Json
    {
        static readonly JavaScriptSerializer Js = new JavaScriptSerializer();

        public static string Pretty(object value)
        {
            var sb = new StringBuilder();
            Write(sb, value, 0);
            sb.AppendLine();
            return sb.ToString();
        }

        static void Write(StringBuilder sb, object v, int indent)
        {
            string pad = new string(' ', indent * 2), inner = new string(' ', (indent + 1) * 2);
            var dict = v as IDictionary<string, object>;
            var list = v as IEnumerable;
            if (dict != null)
            {
                if (dict.Count == 0) { sb.Append("{}"); return; }
                // Small flat objects (pedal actions) stay on one line for readability.
                if (dict.Values.All(x => !(x is IDictionary<string, object>) && (x is string || !(x is IEnumerable))) && dict.Count <= 3 && indent > 2)
                {
                    sb.Append("{ ").Append(string.Join(", ", dict.Select(kv => Js.Serialize(kv.Key) + ": " + Js.Serialize(kv.Value)))).Append(" }");
                    return;
                }
                sb.Append("{\n");
                int i = 0;
                foreach (var kv in dict)
                {
                    sb.Append(inner).Append(Js.Serialize(kv.Key)).Append(": ");
                    Write(sb, kv.Value, indent + 1);
                    sb.Append(++i < dict.Count ? ",\n" : "\n");
                }
                sb.Append(pad).Append("}");
            }
            else if (list != null && !(v is string))
            {
                var items = list.Cast<object>().ToList();
                if (items.Count == 0) { sb.Append("[]"); return; }
                sb.Append("[\n");
                for (int i = 0; i < items.Count; i++)
                {
                    sb.Append(inner);
                    Write(sb, items[i], indent + 1);
                    sb.Append(i + 1 < items.Count ? ",\n" : "\n");
                }
                sb.Append(pad).Append("]");
            }
            else sb.Append(Js.Serialize(v));
        }
    }
}
