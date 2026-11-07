// The pedal menu: opened by holding the left RS-31N pedal, driven entirely by pedals.
//   RS-31N:   middle = down, top = up, right = select, left = back (back on the first page closes the menu)
//   Infinity: left = up, middle = select, right = down
// The window never takes focus, so the app you were using stays in front (and is the one shortcuts are found for).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace PedalShortcuts
{
    class MenuItem
    {
        public string Text;
        public string Detail;   // right-aligned grey text, e.g. the current shortcut
        public Action OnSelect;
        public bool Enabled = true;
        public MenuItem(string text, Action onSelect) { Text = text; OnSelect = onSelect; }
    }

    class MenuPage
    {
        public Func<string> Title;
        public Func<List<MenuItem>> Build;
        public Action<int> OnPedal;      // set for "press the pedal you want" pages
        public Action OnLeave;           // cleanup when the page is closed
        public string Status;            // optional line under the title (progress, results)
        public string Hint;              // replaces the footer while capturing a pedal
        public List<MenuItem> Items = new List<MenuItem>();
        public int Index, Scroll;

        public void Refresh()
        {
            if (Build == null) return;
            Items = Build();
            if (Index >= Items.Count) Index = Math.Max(0, Items.Count - 1);
        }
    }

    // ------------------------------------------------------------------ window

    class MenuWindow : Form
    {
        public MenuController Controller;
        readonly Font _title = new Font("Segoe UI", 20f, FontStyle.Bold);
        readonly Font _item = new Font("Segoe UI", 18f);
        readonly Font _small = new Font("Segoe UI", 13f);
        static readonly Color Bg = Color.FromArgb(24, 24, 28), Fg = Color.White, Dim = Color.FromArgb(150, 150, 160),
                              Sel = Color.FromArgb(0, 95, 184), Accent = Color.FromArgb(255, 200, 80);

        public MenuWindow()
        {
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
            BackColor = Bg; DoubleBuffered = true;
            var h = Handle;
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; return cp; }
        }

        public void Place()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            Width = Math.Min(area.Width - 40, Math.Max(900, area.Width / 2));
            Height = Math.Min(area.Height - 40, Math.Max(640, area.Height * 3 / 4));
            Left = area.Left + (area.Width - Width) / 2; Top = area.Top + (area.Height - Height) / 2;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var page = Controller == null ? null : Controller.Top;
            if (page == null) return;
            int pad = 28, y = pad, w = ClientSize.Width - pad * 2;
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

            TextRenderer.DrawText(g, Controller.Breadcrumb(), _small, new Rectangle(pad, y, w, 30), Dim, flags);
            y += 30;
            TextRenderer.DrawText(g, page.Title(), _title, new Rectangle(pad, y, w, 46), Fg, flags);
            y += 50;
            if (!string.IsNullOrEmpty(page.Status))
            {
                TextRenderer.DrawText(g, page.Status, _small, new Rectangle(pad, y, w, 56), Accent,
                                      TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                y += 58;
            }
            y += 6;

            string footer = page.Hint ?? "RS-31N:   middle ▼    top ▲    right = select    left = back\nInfinity:   left ▲    middle = select    right ▼";
            int footerH = TextRenderer.MeasureText(footer, _small, new Size(w, 0), TextFormatFlags.WordBreak).Height + 24, rowH = 48;
            int rows = Math.Max(1, (ClientSize.Height - y - footerH - pad) / rowH);
            if (page.Index < page.Scroll) page.Scroll = page.Index;
            if (page.Index >= page.Scroll + rows) page.Scroll = page.Index - rows + 1;

            for (int i = page.Scroll; i < page.Items.Count && i < page.Scroll + rows; i++)
            {
                var it = page.Items[i];
                var r = new Rectangle(pad - 10, y, w + 20, rowH - 4);
                bool selected = i == page.Index && page.OnPedal == null;
                if (selected) using (var b = new SolidBrush(Sel)) g.FillRectangle(b, r);
                var color = !it.Enabled ? Dim : Fg;
                int detailW = string.IsNullOrEmpty(it.Detail) ? 0 : Math.Min(w / 2, TextRenderer.MeasureText(it.Detail, _item).Width + 10);
                TextRenderer.DrawText(g, it.Text, _item, new Rectangle(pad, y + 4, w - detailW - 10, rowH - 8), color, flags);
                if (detailW > 0)
                    TextRenderer.DrawText(g, it.Detail, _item, new Rectangle(pad + w - detailW, y + 4, detailW, rowH - 8),
                                          selected ? Fg : Dim, flags | TextFormatFlags.Right);
                y += rowH;
            }
            if (page.Scroll > 0) TextRenderer.DrawText(g, "▲ more", _small, new Rectangle(pad, y - rows * rowH - 26, w, 24), Dim, flags | TextFormatFlags.Right);
            if (page.Scroll + rows < page.Items.Count) TextRenderer.DrawText(g, "▼ more (" + (page.Items.Count - page.Scroll - rows) + ")", _small, new Rectangle(pad, y, w, 24), Dim, flags | TextFormatFlags.Right);

            using (var p = new Pen(Color.FromArgb(60, 60, 70))) g.DrawLine(p, pad, ClientSize.Height - footerH, pad + w, ClientSize.Height - footerH);
            TextRenderer.DrawText(g, footer, _small, new Rectangle(pad, ClientSize.Height - footerH + 8, w, footerH - 12), page.Hint != null ? Accent : Dim,
                                  TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }

    // ------------------------------------------------------------------ controller

    class MenuController
    {
        const int Back = 0x7C, RsMiddle = 0x7D, RsRight = 0x7E, RsTop = 0x7F, InfLeft = 0x80, InfMiddle = 0x81, InfRight = 0x82;
        static readonly int[] AssignablePedals = { 0x7D, 0x7E, 0x7F, 0x80, 0x81, 0x82 };

        readonly MenuWindow _win = new MenuWindow();
        readonly List<MenuPage> _stack = new List<MenuPage>();
        readonly Engine _engine;
        readonly ConfigDoc _doc;
        readonly ShortcutCache _cache;
        readonly Func<ShortcutFinder.ClaudeSettings> _claude;
        readonly Action<int> _apply;          // save doc, reload config, keep this layer index
        readonly Action<string> _toast, _log;
        readonly System.Windows.Forms.Timer _tick = new System.Windows.Forms.Timer { Interval = 1000 };
        AppInfo _app;
        List<FoundShortcut> _found;           // shortcuts found for _app this session
        CancellationTokenSource _claudeCancel;

        public MenuController(Engine engine, ConfigDoc doc, ShortcutCache cache, Func<ShortcutFinder.ClaudeSettings> claude,
                              Action<int> apply, Action<string> toast, Action<string> log)
        {
            _engine = engine; _doc = doc; _cache = cache; _claude = claude; _apply = apply; _toast = toast; _log = log;
            _win.Controller = this;
            _tick.Tick += delegate { _win.Invalidate(); };
        }

        public MenuPage Top { get { return _stack.Count == 0 ? null : _stack[_stack.Count - 1]; } }
        public bool IsOpen { get { return _win.Visible; } }
        public Control Ui { get { return _win; } }
        int Layer { get { return Math.Min(_engine.LayerIndex, _doc.LayerCount - 1); } }

        public string Breadcrumb()
        {
            string where = "Layer " + (Layer + 1) + ": " + _doc.LayerName(Layer) + (_app != null ? "    ·    App in front: " + _app.Name : "");
            return where;
        }

        // ---------------- open / close / keys

        public void Open()
        {
            _app = AppInfo.Foreground();
            _found = _app == null ? null : _cache.Get(_app.Exe);
            try { _doc.Reload(); } catch (Exception ex) { _toast("Config error: " + ex.Message); }
            _stack.Clear();
            Push(RootPage());
            _win.Place();
            _win.Show();
            _tick.Start();
            _log("menu opened" + (_app != null ? " over " + _app.Exe : ""));
        }

        public void Close()
        {
            while (_stack.Count > 0) Pop();
            _tick.Stop();
            _win.Hide();
            _engine.MenuOpen = false;
            _log("menu closed");
        }

        public void HandlePedal(int vk)
        {
            var page = Top;
            if (page == null) { Close(); return; }
            if (vk == Back) { GoBack(); return; }
            if (page.OnPedal != null) { page.OnPedal(vk); return; }
            if (page.Items.Count == 0) return;
            switch (vk)
            {
                case RsMiddle: case InfRight: page.Index = (page.Index + 1) % page.Items.Count; break;
                case RsTop: case InfLeft: page.Index = (page.Index - 1 + page.Items.Count) % page.Items.Count; break;
                case RsRight: case InfMiddle:
                    var it = page.Items[page.Index];
                    if (it.Enabled && it.OnSelect != null) it.OnSelect();
                    break;
            }
            if (IsOpen) _win.Invalidate();
        }

        void Push(MenuPage p) { p.Refresh(); _stack.Add(p); _win.Invalidate(); }

        void Pop()
        {
            var p = Top; _stack.RemoveAt(_stack.Count - 1);
            if (p.OnLeave != null) p.OnLeave();
        }

        void GoBack()
        {
            Pop();
            if (_stack.Count == 0) { Close(); return; }
            RefreshAll();
        }

        void PopTo(MenuPage target) { while (_stack.Count > 0 && Top != target) Pop(); RefreshAll(); }

        void RefreshAll() { foreach (var p in _stack) p.Refresh(); _win.Invalidate(); }

        // Saves the edited config and reloads it into the engine.
        void Save(int keepLayer, string message)
        {
            try { _apply(keepLayer); _toast(message); _log("menu: " + message); }
            catch (Exception ex) { _toast("Not saved: " + ex.Message); _doc.Reload(); }
            RefreshAll();
        }

        static MenuPage Simple(string title, Func<List<MenuItem>> build) { return new MenuPage { Title = () => title, Build = build }; }

        // ---------------- pages

        MenuPage RootPage()
        {
            return new MenuPage
            {
                Title = () => "Pedal menu",
                Build = () =>
                {
                    var items = new List<MenuItem>();
                    if (_app != null) items.Add(new MenuItem("Find shortcuts for " + _app.Name, () => Push(FindPage())) { Detail = _found != null ? _found.Count + " saved" : "" });
                    items.Add(new MenuItem("Edit this layer", () => Push(LayerPage())) { Detail = _doc.LayerName(Layer) });
                    items.Add(new MenuItem("Add a new layer", () => Push(AddLayerPage())));
                    items.Add(new MenuItem("Go to layer…", () => Push(GoToLayerPage())));
                    items.Add(new MenuItem("Close menu", Close));
                    return items;
                }
            };
        }

        MenuPage GoToLayerPage()
        {
            return Simple("Go to layer", () => Enumerable.Range(0, _doc.LayerCount).Select(i =>
                new MenuItem((i + 1) + ". " + _doc.LayerName(i), () => { _engine.SetLayer(i); Thread.Sleep(30); RefreshAll(); GoBack(); })
                { Detail = i == Layer ? "current" : "" }).ToList());
        }

        MenuPage AddLayerPage()
        {
            return Simple("Add a new layer", () =>
            {
                var items = new List<MenuItem>();
                if (_app != null) items.Add(new MenuItem("Empty layer named \"" + _doc.UniqueLayerName(_app.Name) + "\"", () => CreateLayer(_app.Name)));
                items.Add(new MenuItem("Empty layer named \"" + _doc.UniqueLayerName("Layer " + (_doc.LayerCount + 1)) + "\"", () => CreateLayer("Layer " + (_doc.LayerCount + 1))));
                items.Add(new MenuItem("Copy of this layer (" + _doc.LayerName(Layer) + ")", () => CreateLayer(_doc.LayerName(Layer) + " copy", Layer)));
                return items;
            });
        }

        void CreateLayer(string name, int copyFrom = -1)
        {
            string unique = _doc.UniqueLayerName(name);
            int index = _doc.AddLayer(unique, Layer);
            if (copyFrom >= 0)
                foreach (int vk in AssignablePedals) _doc.SetAction(index, vk, _doc.GetAction(copyFrom >= index ? copyFrom + 1 : copyFrom, vk));
            Save(index, "Added layer " + (index + 1) + ": " + unique);
            Pop();   // leave "Add a new layer"
            Push(LayerPage());
        }

        MenuPage LayerPage()
        {
            return new MenuPage
            {
                Title = () => "Edit layer " + (Layer + 1) + ": " + _doc.LayerName(Layer),
                Build = () =>
                {
                    var items = AssignablePedals.Select(vk =>
                        new MenuItem(KeyNames.PedalName(vk), () => Push(PedalPage(vk))) { Detail = ConfigDoc.Describe(_doc.GetAction(Layer, vk)) }).ToList();
                    if (_app != null && _doc.LayerName(Layer) != _app.Name)
                        items.Add(new MenuItem("Rename this layer to \"" + _app.Name + "\"", () =>
                        { _doc.RenameLayer(Layer, _doc.UniqueLayerName(_app.Name)); Save(Layer, "Renamed layer to " + _doc.LayerName(Layer)); }));
                    items.Add(new MenuItem("Delete this layer", () => Push(ConfirmDeletePage())) { Enabled = _doc.LayerCount > 1 });
                    return items;
                }
            };
        }

        MenuPage ConfirmDeletePage()
        {
            return Simple("Delete layer \"" + _doc.LayerName(Layer) + "\"?", () => new List<MenuItem>
            {
                new MenuItem("No, keep it", GoBack),
                new MenuItem("Yes, delete it", () =>
                {
                    string name = _doc.LayerName(Layer);
                    _doc.DeleteLayer(Layer);
                    Save(Math.Max(0, Layer - 1), "Deleted layer " + name);
                    PopTo(_stack[0]);
                }),
            });
        }

        // What one pedal does on the current layer.
        MenuPage PedalPage(int vk)
        {
            return new MenuPage
            {
                Title = () => KeyNames.PedalName(vk) + ": " + ConfigDoc.Describe(_doc.GetAction(Layer, vk)),
                Build = () =>
                {
                    var current = _doc.GetAction(Layer, vk);
                    var mode = ConfigDoc.ModeOf(current);
                    string keys = ConfigDoc.KeysOf(current);
                    Action<string> bind = k => { Bind(vk, k, mode == ConfigDoc.Mode.NotKeys ? ConfigDoc.Mode.Repeat : mode); };
                    var items = new List<MenuItem>
                    {
                        new MenuItem("Common shortcuts…", () => Push(CatalogPage(bind))),
                        new MenuItem("Build a key combination…", () => Push(ComboPage(bind))),
                        new MenuItem("Mouse buttons…", () => Push(MousePage(vk))),
                    };
                    if (_found != null && _found.Count > 0)
                        items.Insert(0, new MenuItem("Shortcuts found for " + _app.Name + "…", () => Push(FoundListPage(f => { bind(f.Keys); GoBack(); }))) { Detail = _found.Count.ToString() });
                    if (keys != null)
                    {
                        items.Add(new MenuItem((mode == ConfigDoc.Mode.Repeat ? "● " : "○ ") + "Repeat while held", () => Bind(vk, keys, ConfigDoc.Mode.Repeat)));
                        items.Add(new MenuItem((mode == ConfigDoc.Mode.Once ? "● " : "○ ") + "Send once per press", () => Bind(vk, keys, ConfigDoc.Mode.Once)));
                        items.Add(new MenuItem((mode == ConfigDoc.Mode.Hold ? "● " : "○ ") + "Hold down until pedal released", () => Bind(vk, keys, ConfigDoc.Mode.Hold)));
                    }
                    items.Add(new MenuItem("Clear this pedal", () => { _doc.SetAction(Layer, vk, null); Save(Layer, KeyNames.PedalName(vk) + " cleared"); }) { Enabled = current != null });
                    return items;
                }
            };
        }

        void Bind(int vk, string keys, ConfigDoc.Mode mode)
        {
            _doc.SetAction(Layer, vk, ConfigDoc.MakeKeys(keys, mode));
            Save(Layer, keys + " on " + KeyNames.PedalName(vk) + " (" + _doc.LayerName(Layer) + ")");
        }

        MenuPage MousePage(int vk)
        {
            Action<string, string, string> set = (kind, button, label) =>
            {
                _doc.SetAction(Layer, vk, ConfigDoc.MakeMouse(kind, button));
                Save(Layer, label + " on " + KeyNames.PedalName(vk));
                GoBack();
            };
            return Simple("Mouse buttons", () => new List<MenuItem>
            {
                new MenuItem("Left click", () => set("click", "Left", "Left click")),
                new MenuItem("Right click", () => set("click", "Right", "Right click")),
                new MenuItem("Middle click", () => set("click", "Middle", "Middle click")),
                new MenuItem("Hold left button (drag)", () => set("hold", "Left", "Hold left button")),
                new MenuItem("Hold right button", () => set("hold", "Right", "Hold right button")),
            });
        }

        // ---------------- shortcut pickers

        MenuPage CatalogPage(Action<string> pick)
        {
            return Simple("Common shortcuts", () => Catalog.Groups.Select(g =>
                new MenuItem(g.Key, () => Push(Simple(g.Key, () => g.Value.Select(s =>
                    new MenuItem(s.Item1, () => { pick(s.Item2); PopTo(_stack[_stack.Count - 3]); }) { Detail = s.Item2 }).ToList())))
                { Detail = g.Value.Count.ToString() }).ToList());
        }

        MenuPage ComboPage(Action<string> pick)
        {
            var mods = new bool[4];
            string[] modNames = { "Ctrl", "Shift", "Alt", "Win" };
            string key = null;
            Func<string> combo = () => string.Join("+", modNames.Where((m, i) => mods[i]).Concat(key == null ? new string[0] : new[] { key }));
            MenuPage page = null;
            page = new MenuPage
            {
                Title = () => "Build a key combination" + (combo().Length > 0 ? ": " + combo() : ""),
                Build = () =>
                {
                    var items = new List<MenuItem>();
                    for (int i = 0; i < 4; i++)
                    {
                        int m = i;
                        items.Add(new MenuItem((mods[m] ? "☑ " : "☐ ") + modNames[m], () => { mods[m] = !mods[m]; page.Refresh(); }));
                    }
                    items.Add(new MenuItem("Key…", () => Push(Simple("Choose the key", () => Catalog.KeyGroups.Select(g =>
                        new MenuItem(g.Key, () => Push(Simple(g.Key, () => g.Value.Select(k =>
                            new MenuItem(k, () => { key = k; PopTo(page); }) ).ToList())))).ToList()))) { Detail = key ?? "(none)" });
                    items.Add(new MenuItem("Use " + (key == null ? "…" : combo()), () => { pick(combo()); GoBack(); }) { Enabled = key != null });
                    return items;
                }
            };
            return page;
        }

        MenuPage FoundListPage(Action<FoundShortcut> pick)
        {
            return Simple("Shortcuts for " + _app.Name, () => _found.Select(f =>
                new MenuItem(f.Name + (f.Source == "Claude" ? "  ·  web" : ""), () => pick(f)) { Detail = f.Keys }).ToList());
        }

        // ---------------- finding shortcuts for the app in front

        MenuPage FindPage()
        {
            var app = _app;
            MenuPage page = null;
            bool searching = false;
            DateTime started = DateTime.MinValue;
            Action<bool> runClaude = null;

            Func<FoundShortcut, MenuItem> row = f =>
                new MenuItem(f.Name + (f.Source == "Claude" ? "  ·  web" : ""), () => Push(AssignPage(f))) { Detail = f.Keys };

            page = new MenuPage
            {
                Title = () => "Shortcuts for " + app.Name,
                Build = () =>
                {
                    var items = new List<MenuItem>();
                    if (!searching) items.Add(new MenuItem(_found != null && _found.Any(f => f.Source == "Claude") ? "Search again with Claude" : "Search the web with Claude", () => runClaude(true)));
                    if (_found != null) items.AddRange(_found.Select(row));
                    return items;
                },
                OnLeave = () => { if (_claudeCancel != null) _claudeCancel.Cancel(); },
            };

            runClaude = force =>
            {
                searching = true; started = DateTime.Now;
                _claudeCancel = new CancellationTokenSource();
                var token = _claudeCancel.Token;
                var settings = _claude();
                page.Status = "Asking Claude to search the web for " + app.Name + " shortcuts… (usually 20–60 s, left pedal cancels)";
                page.Refresh();
                var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                timer.Tick += delegate
                {
                    if (!searching) { timer.Dispose(); return; }
                    page.Status = "Asking Claude to search the web for " + app.Name + " shortcuts… " + (int)(DateTime.Now - started).TotalSeconds + " s (left pedal cancels)";
                };
                timer.Start();
                new Thread(() =>
                {
                    string error;
                    var result = ShortcutFinder.FromClaude(app, settings, token, out error);
                    _win.BeginInvoke(new Action(() =>
                    {
                        searching = false;
                        if (token.IsCancellationRequested) return;
                        if (result == null) { page.Status = error; _log("claude lookup failed: " + error); }
                        else
                        {
                            var fromApp = (_found ?? new List<FoundShortcut>()).Where(f => f.Source == "app");
                            _found = ShortcutFinder.Dedupe(fromApp.Concat(result));
                            _cache.Put(app, _found);
                            page.Status = "Found " + result.Count + " shortcuts on the web via Claude (marked \"web\": suggestions, check they work in your version). Total " + _found.Count + ".";
                            _log("claude found " + result.Count + " for " + app.Exe);
                        }
                        page.Refresh(); _win.Invalidate();
                    }));
                }) { IsBackground = true }.Start();
            };

            if (_found == null)
            {
                page.Status = "Reading " + app.Name + "'s own menus…";
                searching = true;
                new Thread(() =>
                {
                    var fromApp = ShortcutFinder.FromApp(app);
                    _win.BeginInvoke(new Action(() =>
                    {
                        searching = false;
                        _found = fromApp;
                        if (fromApp.Count > 0) _cache.Put(app, fromApp);
                        page.Status = "Found " + fromApp.Count + " shortcuts in " + app.Name + "'s own menus.";
                        page.Refresh(); _win.Invalidate();
                        if (fromApp.Count < 15 && Top == page) runClaude(false);   // app lists few: ask Claude automatically
                    }));
                }) { IsBackground = true }.Start();
            }
            else page.Status = _found.Count + " shortcuts saved from an earlier search. Pick one to put it on a pedal.";
            return page;
        }

        // "Press the pedal you want" after choosing a found shortcut.
        MenuPage AssignPage(FoundShortcut f)
        {
            MenuPage page = null;
            page = new MenuPage
            {
                Title = () => f.Name + "  (" + f.Keys + ")",
                Status = "Press the pedal you want this on, for layer " + (Layer + 1) + ": " + _doc.LayerName(Layer) + ".",
                Hint = "Press any pedal except the left one to put the shortcut there.   Left = cancel.",
                Build = () => AssignablePedals.Select(vk => new MenuItem(KeyNames.PedalName(vk), null) { Detail = ConfigDoc.Describe(_doc.GetAction(Layer, vk)) }).ToList(),
                OnPedal = vk =>
                {
                    if (!AssignablePedals.Contains(vk)) return;
                    Bind(vk, f.Keys, ConfigDoc.Mode.Repeat);
                    GoBack();
                },
            };
            return page;
        }
    }

    // ------------------------------------------------------------------ catalogs

    static class Catalog
    {
        static Tuple<string, string> S(string name, string keys) { return Tuple.Create(name, keys); }

        public static readonly List<KeyValuePair<string, List<Tuple<string, string>>>> Groups = new List<KeyValuePair<string, List<Tuple<string, string>>>>
        {
            G("Editing", S("Copy","Ctrl+C"), S("Paste","Ctrl+V"), S("Cut","Ctrl+X"), S("Undo","Ctrl+Z"), S("Redo","Ctrl+Y"),
                S("Select all","Ctrl+A"), S("Save","Ctrl+S"), S("Find","Ctrl+F"), S("Print","Ctrl+P"), S("Bold","Ctrl+B"),
                S("Italic","Ctrl+I"), S("Underline","Ctrl+U"), S("Delete word left","Ctrl+Backspace"), S("Delete word right","Ctrl+Delete"),
                S("Paste as plain text","Ctrl+Shift+V")),
            G("Typing", S("Enter","Enter"), S("New line without sending","Shift+Enter"), S("Backspace","Backspace"), S("Delete","Delete"),
                S("Tab","Tab"), S("Back one field","Shift+Tab"), S("Space","Space"), S("Escape","Esc"),
                S("Voice typing","Win+H"), S("Clipboard history","Win+V"), S("Emoji panel","Win+.")),
            G("Moving the cursor", S("Up","Up"), S("Down","Down"), S("Left","Left"), S("Right","Right"), S("Word left","Ctrl+Left"),
                S("Word right","Ctrl+Right"), S("Start of line","Home"), S("End of line","End"), S("Page up","PgUp"), S("Page down","PgDn"),
                S("Top of document","Ctrl+Home"), S("End of document","Ctrl+End"), S("Select left","Shift+Left"), S("Select right","Shift+Right"),
                S("Select word left","Ctrl+Shift+Left"), S("Select word right","Ctrl+Shift+Right"), S("Select to line start","Shift+Home"), S("Select to line end","Shift+End")),
            G("Windows and tabs", S("Switch to last window","Alt+Tab"), S("Task view","Win+Tab"), S("Show desktop","Win+D"),
                S("Next tab","Ctrl+Tab"), S("Previous tab","Ctrl+Shift+Tab"), S("New tab","Ctrl+T"), S("Close tab","Ctrl+W"),
                S("Reopen closed tab","Ctrl+Shift+T"), S("Back","Alt+Left"), S("Forward","Alt+Right"), S("Refresh","F5"),
                S("Zoom in","Ctrl+="), S("Zoom out","Ctrl+-"), S("Reset zoom","Ctrl+0"), S("Screenshot (snip)","Win+Shift+S"),
                S("Start menu","Win"), S("Close window","Alt+F4")),
            G("Media and volume", S("Play / pause","MediaPlayPause"), S("Next track","MediaNextTrack"), S("Previous track","MediaPreviousTrack"),
                S("Volume up","VolumeUp"), S("Volume down","VolumeDown"), S("Mute","VolumeMute")),
        };

        public static readonly List<KeyValuePair<string, List<string>>> KeyGroups = new List<KeyValuePair<string, List<string>>>
        {
            K("Letters A–Z", Enumerable.Range('A', 26).Select(c => ((char)c).ToString())),
            K("Numbers 0–9", Enumerable.Range('0', 10).Select(c => ((char)c).ToString())),
            K("Function keys F1–F12", Enumerable.Range(1, 12).Select(n => "F" + n)),
            K("Function keys F13–F24", Enumerable.Range(13, 12).Select(n => "F" + n)),
            K("Arrows and navigation", new[] { "Up", "Down", "Left", "Right", "Home", "End", "PgUp", "PgDn" }),
            K("Typing keys", new[] { "Enter", "Backspace", "Delete", "Insert", "Tab", "Space", "Esc" }),
            K("Symbols", new[] { "-", "=", "[", "]", ";", "'", ",", ".", "/", "\\", "`" }),
        };

        static KeyValuePair<string, List<Tuple<string, string>>> G(string name, params Tuple<string, string>[] items)
        { return new KeyValuePair<string, List<Tuple<string, string>>>(name, items.ToList()); }

        static KeyValuePair<string, List<string>> K(string name, IEnumerable<string> keys)
        { return new KeyValuePair<string, List<string>>(name, keys.ToList()); }
    }
}
