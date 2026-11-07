// Finds keyboard shortcuts for the app in front:
//  1. from the app itself (classic Win32 menus and UI Automation "accelerator key" properties) - exact, offline;
//  2. from Claude (Claude Code CLI in WSL, web search only) - suggestions, used when the app lists few.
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
            string name = null;
            try
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                name = !string.IsNullOrWhiteSpace(v.FileDescription) ? v.FileDescription : v.ProductName;
            }
            catch { }
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(path);
            return new AppInfo { Hwnd = hwnd, Pid = pid, Exe = Path.GetFileName(path).ToLowerInvariant(), Name = name.Trim() };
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

        // Runs the Claude Code CLI in WSL with only the WebSearch tool. Sends the app's friendly name and .exe name
        // (never the window title, which can contain document or email names). Returns null and sets error on failure.
        public static List<FoundShortcut> FromClaude(AppInfo app, ClaudeSettings s, CancellationToken cancel, out string error)
        {
            error = null;
            string prompt =
                "Search the web for the keyboard shortcuts of the Windows application \"" + Clean(app.Name) + "\" (executable " + Clean(app.Exe) + "). " +
                "Reply with ONLY a JSON array (no prose, no code fence) of at most 60 objects like {\"name\": \"Save file\", \"keys\": \"Ctrl+S\"}. " +
                "Pick the most useful shortcuts for everyday use. Use only single key combinations (no sequences like Ctrl+K Ctrl+C). " +
                "Key names: Ctrl, Shift, Alt, Win, A-Z, 0-9, F1-F24, Enter, Backspace, Tab, Space, Esc, Up, Down, Left, Right, Home, End, " +
                "PgUp, PgDn, Delete, Insert, and the symbols - = [ ] ; ' , . / \\ `. Keep each name under 40 characters.";
            var psi = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "-d " + s.Distro + " -u " + s.User + " --cd ~ -- " + s.Command +
                            " -p --output-format json --model " + s.Model +
                            " --tools WebSearch --allowedTools WebSearch --strict-mcp-config --no-session-persistence --setting-sources user",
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
                if (!p.WaitForExit(150000)) { try { p.Kill(); } catch { } error = "Claude took too long (over 2.5 minutes)."; return null; }
                if (cancel.IsCancellationRequested) { error = "Cancelled."; return null; }
                if (p.ExitCode != 0) { error = "Claude failed (exit " + p.ExitCode + "): " + First(stderr.Result + stdout.Result, 200); return null; }
                try { return ParseClaude(stdout.Result); }
                catch (Exception ex) { error = "Could not read Claude's answer: " + ex.Message; return null; }
            }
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

        // ---------------- helpers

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
