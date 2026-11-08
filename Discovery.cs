// Finds keyboard shortcuts for the app in front:
//  1. from the app itself (classic Win32 menus and UI Automation "accelerator key" properties) - exact, offline;
//  2. from Claude (Claude Code CLI in WSL, web search and page reading only) - suggestions, used when the app lists few.
// Results are cached per .exe in shortcuts-cache.json so repeat lookups cost nothing.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace PedalShortcuts
{
    class AppInfo
    {
        public IntPtr Hwnd;
        public int Pid;
        public string Exe;    // e.g. "notepad++.exe" (cache key)
        public string Name;   // friendly name from the file's version info, e.g. "Notepad++"
        public string Maker = "", Version = "";   // company and product version from the same version info (may be empty)

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        // The window in front right now, or null if it is this program or cannot be identified.
        public static AppInfo Foreground()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            int pid; GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0 || pid == Process.GetCurrentProcess().Id) return null;
            string path = null;
            IntPtr h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
            if (h != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024); int size = sb.Capacity;
                if (QueryFullProcessImageNameW(h, 0, sb, ref size)) path = sb.ToString();
                CloseHandle(h);
            }
            if (path == null) return null;
            string name = null, maker = "", version = "";
            try
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                name = !string.IsNullOrWhiteSpace(v.FileDescription) ? v.FileDescription : v.ProductName;
                maker = (v.CompanyName ?? "").Trim();
                version = (v.ProductVersion ?? "").Trim();
            }
            catch { }
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(path);
            return new AppInfo { Hwnd = hwnd, Pid = pid, Exe = Path.GetFileName(path).ToLowerInvariant(), Name = name.Trim(), Maker = maker, Version = version };
        }
    }

    class FoundShortcut
    {
        public string Name;     // what it does
        public string Keys;     // canonical, e.g. "Ctrl+Shift+S"
        public string Source;   // "app" or "Claude"
    }

    static class ShortcutFinder
    {
        // ---------------- from the app itself

        [DllImport("user32.dll")] static extern IntPtr GetMenu(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr m);
        [DllImport("user32.dll")] static extern IntPtr GetSubMenu(IntPtr m, int pos);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuStringW(IntPtr m, uint pos, StringBuilder sb, int max, uint flags);

        public static List<FoundShortcut> FromApp(AppInfo app)
        {
            var found = new List<FoundShortcut>();
            try { WalkMenu(GetMenu(app.Hwnd), "", 0, found); } catch { }
            try { WalkAutomation(app.Hwnd, found); } catch { }
            return Dedupe(found);
        }

        static void WalkMenu(IntPtr menu, string prefix, int depth, List<FoundShortcut> found)
        {
            if (menu == IntPtr.Zero || depth > 4) return;
            int count = GetMenuItemCount(menu);
            for (int i = 0; i < count && i < 200; i++)
            {
                var sb = new StringBuilder(256);
                GetMenuStringW(menu, (uint)i, sb, sb.Capacity, 0x400 /* MF_BYPOSITION */);
                string text = sb.ToString();
                string label = text.Split('\t')[0].Replace("&", "").Trim();
                IntPtr sub = GetSubMenu(menu, i);
                if (sub != IntPtr.Zero) { WalkMenu(sub, prefix + label + " > ", depth + 1, found); continue; }
                int tab = text.IndexOf('\t');
                if (tab >= 0) Add(found, prefix + label, text.Substring(tab + 1), "app");
            }
        }

        // Reads AcceleratorKey from the app's UI tree without clicking or opening anything. Bounded in time and size.
        static void WalkAutomation(IntPtr hwnd, List<FoundShortcut> found)
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            var cr = new CacheRequest();
            cr.Add(AutomationElement.NameProperty);
            cr.Add(AutomationElement.AcceleratorKeyProperty);
            cr.TreeScope = TreeScope.Element;
            var walker = TreeWalker.ControlViewWalker;
            AutomationElement root;
            using (cr.Activate()) root = AutomationElement.FromHandle(hwnd);
            var queue = new Queue<AutomationElement>();
            queue.Enqueue(root);
            int visited = 0;
            while (queue.Count > 0 && visited < 3000 && DateTime.UtcNow < deadline)
            {
                var el = queue.Dequeue(); visited++;
                try
                {
                    string acc = el.Cached.AcceleratorKey;
                    if (!string.IsNullOrWhiteSpace(acc)) Add(found, el.Cached.Name, acc, "app");
                    for (var c = walker.GetFirstChild(el, cr); c != null; c = walker.GetNextSibling(c, cr)) queue.Enqueue(c);
                }
                catch { }   // elements can vanish while walking
            }
        }

        // ---------------- from Claude

        public class ClaudeSettings { public string Distro, User, Command, Model; }

        // Runs the Claude Code CLI in WSL with only the WebSearch and WebFetch tools. Page reading lets it copy the list from
        // the official help page; search snippets alone gave niche apps only a handful of shortcuts (tested 2026-11-08:
        // WavePad 3-8 -> 87, Express Dictate 0-9 -> 21, about 15-35 s slower). Sends the app's friendly name, .exe name,
        // maker and version (never the window title, which can contain document or email names). Returns null and sets error on failure.
        public static List<FoundShortcut> FromClaude(AppInfo app, ClaudeSettings s, CancellationToken cancel, out string error)
        {
            error = null;
            string prompt =
                "Search the web for the keyboard shortcuts of the Windows application \"" + Clean(app.Name) + "\" (" + AboutApp(app) + "). " +
                (app.Version.Length > 0 ? "Where shortcuts changed between versions, give the ones for this version. " : "") +
                "Reply with ONLY a JSON array (no prose, no code fence) of at most 60 objects like {\"name\": \"Save file\", \"keys\": \"Ctrl+S\"}. " +
                "Pick the most useful shortcuts for everyday use. Use only single key combinations (no sequences like Ctrl+K Ctrl+C). " +
                "Key names: Ctrl, Shift, Alt, Win, A-Z, 0-9, F1-F24, Enter, Backspace, Tab, Space, Esc, Up, Down, Left, Right, Home, End, " +
                "PgUp, PgDn, Delete, Insert, and the symbols - = [ ] ; ' , . / \\ `. Keep each name under 40 characters. " +
                "Prefer the official help page or manual for the current version: search, then open (WebFetch) the best page " +
                "and copy shortcuts from it. Do not guess shortcuts you did not see on a page.";
            string raw = RunClaude(prompt, "WebSearch,WebFetch", s, cancel, 150000, out error);
            if (raw == null) return null;
            try { return ParseClaude(raw); }
            catch (Exception ex) { error = "Could not read Claude's answer: " + ex.Message; return null; }
        }

        // Claude's text is treated purely as data: only name/keys pairs that parse as real key combinations are kept.
        public static List<FoundShortcut> ParseClaude(string cliJson)
        {
            var js = new JavaScriptSerializer();
            var envelope = js.Deserialize<Dictionary<string, object>>(cliJson);
            string text = envelope.ContainsKey("result") ? envelope["result"] as string : null;
            if (text == null) throw new FormatException("no result");
            int a = text.IndexOf('['), b = text.LastIndexOf(']');
            if (a < 0 || b <= a) throw new FormatException("no list in answer");
            var list = js.Deserialize<ArrayList>(text.Substring(a, b - a + 1));
            var found = new List<FoundShortcut>();
            foreach (var o in list)
            {
                var d = o as Dictionary<string, object>;
                if (d == null || !d.ContainsKey("name") || !d.ContainsKey("keys")) continue;
                Add(found, Convert.ToString(d["name"]), Convert.ToString(d["keys"]), "Claude");
            }
            return Dedupe(found);
        }

        // Runs the Claude Code CLI in WSL with exactly the given built-in tools ("" = no tools at all). Returns the CLI's
        // JSON output, or null with error set.
        static string RunClaude(string prompt, string tools, ClaudeSettings s, CancellationToken cancel, int timeoutMs, out string error)
        {
            error = null;
            var psi = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "-d " + s.Distro + " -u " + s.User + " --cd ~ -- " + s.Command +
                            " -p --output-format json --model " + s.Model +
                            " --tools \"" + tools + "\"" + (tools.Length > 0 ? " --allowedTools " + tools : "") +
                            " --strict-mcp-config --no-session-persistence --setting-sources user",
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception ex) { error = "Could not start WSL: " + ex.Message; return null; }
            using (p)
            using (cancel.Register(() => { try { p.Kill(); } catch { } }))
            {
                p.StandardInput.Write(prompt);
                p.StandardInput.Close();
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } error = "Claude took too long (over " + timeoutMs / 1000 + " s)."; return null; }
                if (cancel.IsCancellationRequested) { error = "Cancelled."; return null; }
                if (p.ExitCode != 0) { error = "Claude failed (exit " + p.ExitCode + "): " + First(stderr.Result + stdout.Result, 200); return null; }
                return stdout.Result;
            }
        }

        // ---------------- recommended layer: Claude picks pedal jobs from the shortcuts already found

        // Pedal names used in the prompt and answer, in the same order as their virtual keys.
        public static readonly string[] PedalSlots = { "rs_middle", "rs_right", "rs_top", "inf_left", "inf_middle", "inf_right" };
        public static readonly int[] SlotVk = { 0x7D, 0x7E, 0x7F, 0x80, 0x81, 0x82 };

        public class Recommendation
        {
            public Dictionary<int, FoundShortcut> Pedals = new Dictionary<int, FoundShortcut>();   // pedal vk -> chosen shortcut
            public string Reason = "";
        }

        // No tools (no web): Claude only chooses numbers from the list it is given, so it cannot invent shortcuts.
        // currentJob(vk) describes what that pedal does on the user's current layer, for consistency.
        public static Recommendation Recommend(AppInfo app, List<FoundShortcut> found, Func<int, string> currentJob, ClaudeSettings s,
                                               CancellationToken cancel, out string error)
        {
            var list = found.Take(150).ToList();
            var sb = new StringBuilder();
            sb.Append("Choose foot-pedal shortcuts for the Windows app \"" + Clean(app.Name) + "\". The user has tendonitis and controls the PC with foot pedals only. ");
            sb.Append("Pick at most one shortcut for each pedal below, using ONLY numbers from the numbered list. Leave a pedal out if nothing fits. ");
            sb.Append("Pedals: rs_middle and rs_right (main pedals of a 4-pedal footswitch), rs_top (its small top pedal), ");
            sb.Append("inf_left, inf_middle and inf_right (a 3-pedal footswitch). ");
            sb.Append("First decide what this app is mainly used for, then give its own core actions the main pedals: the things done many ");
            sb.Append("times per session in this kind of app (in an audio editor play/pause and record, in a browser back and next tab, ");
            sb.Append("in a reader next/previous page). Use the remaining pedals for frequent general actions such as undo and save. ");
            sb.Append("Avoid one-off actions (options, print, open, about, help). ");
            sb.Append("Never choose shortcuts that close windows or tabs, quit, lock the computer or delete files. ");
            sb.Append("For reference, the user's general typing layer is: " + string.Join(", ", SlotVk.Select((vk, i) => PedalSlots[i] + " = " + Clean(currentJob(vk)))) + ". ");
            sb.Append("This new layer is only used inside this app, so do not copy that layer; only when you pick the same action anyway ");
            sb.Append("(for example undo), keep it on the same pedal. ");
            sb.Append("Reply with ONLY JSON, no prose, no code fence: {\"pedals\": {\"rs_middle\": 3, \"rs_right\": 7}, \"reason\": \"one sentence under 140 characters\"}.\n\nList:\n");
            for (int i = 0; i < list.Count; i++) sb.Append((i + 1) + ". " + Clean(list[i].Name) + " = " + list[i].Keys + "\n");
            string raw = RunClaude(sb.ToString(), "", s, cancel, 90000, out error);
            if (raw == null) return null;
            try { return ParseRecommendation(raw, list); }
            catch (Exception ex) { error = "Could not read Claude's answer: " + ex.Message; return null; }
        }

        // Claude's answer is data: only in-range list numbers are used, each at most once, never a risky shortcut.
        public static Recommendation ParseRecommendation(string cliJson, List<FoundShortcut> list)
        {
            var js = new JavaScriptSerializer();
            var envelope = js.Deserialize<Dictionary<string, object>>(cliJson);
            string text = envelope.ContainsKey("result") ? envelope["result"] as string : null;
            if (text == null) throw new FormatException("no result");
            int a = text.IndexOf('{'), b = text.LastIndexOf('}');
            if (a < 0 || b <= a) throw new FormatException("no answer in reply");
            var obj = js.Deserialize<Dictionary<string, object>>(text.Substring(a, b - a + 1));
            var rec = new Recommendation();
            var pedals = obj.ContainsKey("pedals") ? obj["pedals"] as Dictionary<string, object> : null;
            var used = new HashSet<int>();
            if (pedals != null)
                for (int i = 0; i < PedalSlots.Length; i++)
                {
                    object v;
                    if (!pedals.TryGetValue(PedalSlots[i], out v) || v == null) continue;
                    int n;
                    if (!int.TryParse(Convert.ToString(v), out n) || n < 1 || n > list.Count || !used.Add(n)) continue;
                    var f = list[n - 1];
                    if (ConfigDoc.RiskNote(f.Keys) != null) continue;
                    rec.Pedals[SlotVk[i]] = f;
                }
            if (obj.ContainsKey("reason"))
                rec.Reason = First(new string(Convert.ToString(obj["reason"]).Where(c => !char.IsControl(c)).ToArray()), 160);
            return rec;
        }

        // ---------------- helpers

        // "executable code.exe, made by Microsoft Corporation, version 1.144.1": helps find the right manual for the right version.
        public static string AboutApp(AppInfo app)
        {
            string about = "executable " + Clean(app.Exe);
            if (!string.IsNullOrWhiteSpace(app.Maker)) about += ", made by " + Clean(First(app.Maker, 60));
            if (!string.IsNullOrWhiteSpace(app.Version)) about += ", version " + Clean(First(app.Version, 40));
            return about;
        }

        static void Add(List<FoundShortcut> found, string name, string keys, string source)
        {
            string canonical = KeyNames.TryCanonical(keys);
            if (canonical == null || string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (name.Length > 60) name = name.Substring(0, 57) + "...";
            found.Add(new FoundShortcut { Name = name, Keys = canonical, Source = source });
        }

        public static List<FoundShortcut> Dedupe(IEnumerable<FoundShortcut> items)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<FoundShortcut>();
            foreach (var f in items.OrderBy(f => f.Source == "app" ? 0 : 1))
                if (seen.Add(f.Keys)) result.Add(f);
            return result;
        }

        static string Clean(string s) { return new string(s.Where(c => !char.IsControl(c) && c != '"' && c != '\\').ToArray()); }
        static string First(string s, int n) { s = (s ?? "").Trim(); return s.Length <= n ? s : s.Substring(0, n) + "..."; }
    }

    // shortcuts-cache.json: { "notepad++.exe": { "name": "Notepad++", "updated": "...", "items": [ {name, keys, source} ] } }
    class ShortcutCache
    {
        readonly string _path;
        readonly object _lock = new object();
        public ShortcutCache(string path) { _path = path; }

        Dictionary<string, object> Read()
        {
            try { if (File.Exists(_path)) return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(_path)); }
            catch { }
            return new Dictionary<string, object>();
        }

        public List<FoundShortcut> Get(string exe)
        {
            lock (_lock)
            {
                var all = Read();
                object entry;
                if (!all.TryGetValue(exe, out entry)) return null;
                var items = ((Dictionary<string, object>)entry)["items"] as ArrayList;
                if (items == null) return null;
                return items.Cast<Dictionary<string, object>>()
                    .Select(d => new FoundShortcut { Name = (string)d["name"], Keys = (string)d["keys"], Source = (string)d["source"] }).ToList();
            }
        }

        public void Put(AppInfo app, List<FoundShortcut> items)
        {
            lock (_lock)
            {
                var all = Read();
                all[app.Exe] = new Dictionary<string, object>
                {
                    {"name", app.Name}, {"updated", DateTime.Now.ToString("yyyy-MM-dd HH:mm")},
                    {"items", items.Select(f => new Dictionary<string, object> { {"name", f.Name}, {"keys", f.Keys}, {"source", f.Source} }).ToList()},
                };
                File.WriteAllText(_path, Json.Pretty(all));
            }
        }
    }
}
