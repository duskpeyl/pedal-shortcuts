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
        public Action OnLeave;           // cleanup when the page is closed
        public string Status;            // optional line under the title (progress, results)
        public bool IsRoot;              // first page: the left pedal closes the menu instead of going back
        public bool NoBackRow;           // pages that already end in their own "No" / "Cancel" row
        public Action BackRow;           // set by the controller: adds a "Back" row at the end (a way out for 3-pedal users)
        public List<MenuItem> Items = new List<MenuItem>();
        public int Index, Scroll;

        public void Refresh()
        {
            if (Build == null) return;
            Items = Build();
            if (BackRow != null) Items.Add(new MenuItem("Back", BackRow));
            if (Index >= Items.Count) Index = Math.Max(0, Items.Count - 1);
        }
    }

    // ------------------------------------------------------------------ "blend" style colours
    // Colours picked from the background photo, so the menu card looks like part of the picture.
    // Every pair the menu draws is pushed until it reaches at least 4.5:1 contrast (the WCAG reading level).

    class BlendPalette
    {
        public Color Panel, Ink, Dim, Sel, Accent;

        public static BlendPalette From(Bitmap bmp)
        {
            // Colours are chosen by how much of the photo they cover: rich mid-tones are grouped into 30° hue bands,
            // the band with the most weight becomes the highlight (e.g. a blue carpet), golds/oranges become the accent.
            double r = 0, g = 0, b = 0; int n = 0;
            var band = new double[12, 4];   // weight, r, g, b per hue band
            for (int sx = 0; sx < 40; sx++)
                for (int sy = 0; sy < 30; sy++)
                {
                    var c = bmp.GetPixel(sx * (bmp.Width - 1) / 39, sy * (bmp.Height - 1) / 29);
                    r += c.R; g += c.G; b += c.B; n++;
                    double wgt = c.GetSaturation() * Math.Max(0, 1 - Math.Abs(c.GetBrightness() - 0.42) * 1.6);   // pale sky and near-black count little
                    int k = (int)(c.GetHue() / 30) % 12;
                    band[k, 0] += wgt; band[k, 1] += c.R * wgt; band[k, 2] += c.G * wgt; band[k, 3] += c.B * wgt;
                }
            var avg = Color.FromArgb((int)(r / n), (int)(g / n), (int)(b / n));
            Func<int, Color> bandColor = k => band[k, 0] <= 0 ? Color.Empty
                : Color.FromArgb((int)(band[k, 1] / band[k, 0]), (int)(band[k, 2] / band[k, 0]), (int)(band[k, 3] / band[k, 0]));
            int bestV = -1, bestW = -1;
            for (int k = 0; k < 12; k++)
            {
                bool isWarm = k == 1 || k == 2;   // 30°–90°: golds and oranges
                if (isWarm) { if (bestW < 0 || band[k, 0] > band[bestW, 0]) bestW = k; }
                else if (bestV < 0 || band[k, 0] > band[bestV, 0]) bestV = k;
            }
            Color vivid = band[bestV, 0] > 0.5 ? bandColor(bestV) : Color.FromArgb(40, 60, 140);
            Color warm = band[bestW, 0] > 0.5 ? bandColor(bestW) : Color.FromArgb(150, 105, 20);
            var p = new BlendPalette();
            p.Panel = Mix(Mix(avg, warm, 0.5), Color.White, 0.84);          // cream, tinted by the photo
            var seen = Mix(p.Panel, avg, 1 - PanelAlpha / 255.0);            // what the card looks like with the photo showing through
            p.Ink = Readable(Mix(vivid, Color.Black, 0.55), seen);          // deep version of the photo's main colour
            p.Dim = Readable(Mix(p.Ink, p.Panel, 0.35), seen);
            p.Sel = Readable(vivid, Color.White);
            p.Accent = Readable(warm, seen);
            p.Seen = seen;
            return p;
        }

        public const int PanelAlpha = 218;
        public Color Seen;

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // Darkens c until it reads on the given (light) background.
        static Color Readable(Color c, Color on)
        {
            for (int i = 0; i < 40 && Contrast(c, on) < 4.5; i++) c = Mix(c, Color.Black, 0.12);
            return c;
        }

        public static double Contrast(Color a, Color b)
        {
            double la = Lum(a), lb = Lum(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        static double Lum(Color c)
        {
            Func<int, double> ch = v => { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); };
            return 0.2126 * ch(c.R) + 0.7152 * ch(c.G) + 0.0722 * ch(c.B);
        }
    }

    // ------------------------------------------------------------------ preview (for promo images and checks)
    //   PedalShortcuts.exe --menu-preview out.png [found|assign] [photo.jpg] [dark|blend] [dim]

    static class MenuPreview
    {
        public static void Render(string outPng, string page, string photo, bool blend, double dim)
        {
            using (var win = new MenuWindow())
            {
                win.ClientSize = new Size(960, 765);
                win.PreviewCrumb = "Layer 1: Typing    ·    App in front: Claude";
                Func<string, string, MenuItem> S = (t, k) => new MenuItem(t, null) { Detail = k };
                Func<int, string, MenuItem> P = (vk, k) => new MenuItem(KeyNames.PedalName(vk), null) { Detail = "now: " + k };
                Func<int, string, MenuItem> R = (vk, k) => new MenuItem(KeyNames.PedalName(vk), null) { Detail = k };
                if (page == "assign")
                    win.PreviewPage = new MenuPage
                    {
                        Title = () => "Open settings  (Ctrl+,)", Status = "Which pedal should do this? Move to it and select. Layer 1: Typing.",
                        Items = new List<MenuItem> { P(0x7D, "Ctrl+C"), P(0x7E, "Ctrl+V"), P(0x7F, "Enter"), P(0x80, "Backspace"),
                                                     P(0x81, "Ctrl+Z"), P(0x82, "(empty)"), new MenuItem("Cancel (change nothing)", null) }
                    };
                else if (page == "recommend" && (win.PreviewCrumb = "Layer 1: Typing    ·    App in front: WavePad Sound Editor") != null)
                    win.PreviewPage = new MenuPage
                    {
                        Title = () => "Recommended layer for WavePad",
                        Status = "Playback and recording are used most, so they go on the main pedals.  Select a pedal to change it. Nothing is saved until you create the layer.",
                        Items = new List<MenuItem> { S("Create layer \"WavePad\" with these", null),
                                                     R(0x7D, "Play / stop  F9"), R(0x7E, "Record  F5"), R(0x7F, "Save file  Ctrl+S"),
                                                     R(0x80, "Rewind  F7"), R(0x81, "Undo  Ctrl+Z"), R(0x82, "Fast forward  F8"),
                                                     S("Cancel (create nothing)", null) }
                    };
                else if (page == "ask" && (win.PreviewCrumb = "Layer 1: Typing    ·    App in front: Notepad") != null)
                    win.PreviewPage = new MenuPage
                    {
                        Title = () => "Shortcuts for Notepad",
                        Status = "Only 6 found in Notepad's own menus. Ask Claude to search the web for more? (30–90 s. Your answer is remembered for Notepad.)",
                        Items = new List<MenuItem> { S("Yes, search now (and always for Notepad)", null), S("No, not for Notepad", null),
                                                     S("New tab", "Ctrl+N"), S("Open…", "Ctrl+O"), S("Save", "Ctrl+S"), S("Find", "Ctrl+F"),
                                                     S("Back", null) }
                    };
                else if (page == "root" && (win.PreviewCrumb = "Layer 1: Typing    ·    App in front: Google Chrome") != null)
                    win.PreviewPage = new MenuPage
                    {
                        Title = () => "Pedal menu", IsRoot = true,
                        Status = "A layer is one set of pedal jobs. Tap the RS-31N left pedal to switch to the next layer.",
                        Items = new List<MenuItem> { S("Undo: 4-pedal middle (RS-31N) now does Ctrl+Z  (layer: Typing)", null),
                                                     S("Find shortcuts for Google Chrome", ""), S("Find shortcuts for this tab: 2048", "13 found earlier"),
                                                     S("Change what the pedals do", "layer: Typing"),
                                                     S("Add a new layer", null), S("Switch to another layer…", null), S("Menu background…", "none"),
                                                     S("Recent changes…", "1 to undo"), S("Release stuck keys", "if Ctrl or Shift seems held"),
                                                     S("Close menu", null) },
                        Index = 2
                    };
                else
                    win.PreviewPage = new MenuPage
                    {
                        Title = () => "Shortcuts for Claude", Status = "Found 7 on the web (marked \"web\": check they work in your version). Pick one to put it on a pedal.",
                        Items = new List<MenuItem> { new MenuItem("Search again with Claude", null), S("Open settings  ·  web", "Ctrl+,"),
                                                     S("New chat  ·  web", "Ctrl+Shift+O"), S("Send message  ·  web", "Enter"),
                                                     S("New line in message  ·  web", "Shift+Enter"), S("Minimize window  ·  web", "Ctrl+M"),
                                                     S("Close window  ·  web", "Ctrl+W"), S("Quit app  ·  web", "Alt+F4") }
                    };
                win.SetBackground(photo, dim, blend);
                using (var bmp = new Bitmap(win.ClientSize.Width, win.ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(win.BackColor);
                        win.PaintInto(g);
                    }
                    bmp.Save(outPng, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }
    }

    // ------------------------------------------------------------------ window

    class MenuWindow : Form
    {
        public MenuController Controller;
        public MenuPage PreviewPage; public string PreviewCrumb;   // --menu-preview draws these instead of the live menu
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

        string _bgPath; double _bgDim; bool _bgBlend; Bitmap _bgCache;
        BlendPalette _pal;   // set when the "blend" style is on and a photo is showing

        // Photo behind the menu, darkened so the text stays readable. Pre-rendered at window size so painting stays fast.
        // blend = draw the menu on a light card coloured from the photo, instead of white text on a darkened photo.
        public void SetBackground(string path, double dim, bool blend)
        {
            if (path == _bgPath && Math.Abs(dim - _bgDim) < 0.001 && blend == _bgBlend && _bgCache != null && _bgCache.Size == ClientSize) return;
            _bgPath = path; _bgDim = dim; _bgBlend = blend; _pal = null;
            if (_bgCache != null) { _bgCache.Dispose(); _bgCache = null; }
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path) || ClientSize.Width <= 0) { Invalidate(); return; }
            try
            {
                using (var src = Image.FromFile(path))
                {
                    var bmp = new Bitmap(ClientSize.Width, ClientSize.Height);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        double scale = Math.Max((double)bmp.Width / src.Width, (double)bmp.Height / src.Height);   // cover
                        int w = (int)Math.Ceiling(src.Width * scale), h = (int)Math.Ceiling(src.Height * scale);
                        g.DrawImage(src, (bmp.Width - w) / 2, (bmp.Height - h) / 2, w, h);
                        if (blend)
                        {
                            // Keep the photo vivid; "darker" only adds a light veil. The card itself carries the text.
                            _pal = BlendPalette.From(bmp);
                            using (var veil = new SolidBrush(Color.FromArgb((int)(255 * 0.35 * dim), Bg))) g.FillRectangle(veil, 0, 0, bmp.Width, bmp.Height);
                            _bgCache = bmp;
                            Invalidate();
                            return;
                        }
                        // Bright photos get extra darkening so white and grey text stay readable.
                        double lum = 0; int n = 0;
                        for (int sx = 0; sx < 40; sx++)
                            for (int sy = 0; sy < 30; sy++)
                            {
                                var c = bmp.GetPixel(sx * (bmp.Width - 1) / 39, sy * (bmp.Height - 1) / 29);
                                lum += (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255; n++;
                            }
                        lum /= n;
                        double alpha = Math.Max(0.3, Math.Min(0.95, dim + 0.4 * (lum - 0.45)));
                        using (var shade = new SolidBrush(Color.FromArgb((int)(255 * alpha), Bg))) g.FillRectangle(shade, 0, 0, bmp.Width, bmp.Height);
                    }
                    _bgCache = bmp;
                }
            }
            catch { _bgCache = null; }
            Invalidate();
        }

        public void Place()
        {
            var area = Screen.PrimaryScreen.WorkingArea;
            Width = Math.Min(area.Width - 40, Math.Max(900, area.Width / 2));
            Height = Math.Min(area.Height - 40, Math.Max(640, area.Height * 3 / 4));
            Left = area.Left + (area.Width - Width) / 2; Top = area.Top + (area.Height - Height) / 2;
            if (_bgPath != null) { var p = _bgPath; _bgPath = null; SetBackground(p, _bgDim, _bgBlend); }
        }

        // Colours for the current style: dark (default), dark over a photo, or blended from the photo.
        Color FgC { get { return _pal != null ? _pal.Ink : Fg; } }
        Color DimC { get { return _pal != null ? _pal.Dim : _bgCache != null ? Color.FromArgb(214, 214, 222) : Dim; } }
        Color AccentC { get { return _pal != null ? _pal.Accent : Accent; } }
        Font TitleFont { get { return _pal != null ? _serifTitle : _title; } }
        readonly Font _serifTitle = new Font("Palatino Linotype", 22f, FontStyle.Bold);

        static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath(); int d = radius * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }

        // On a dark-style photo, text gets a soft dark shadow so it stays readable over light areas.
        void DrawLabel(Graphics g, string text, Font font, Rectangle r, Color color, TextFormatFlags flags)
        {
            if (_bgCache != null && _pal == null)
            {
                var r2 = r; r2.Offset(2, 2);
                TextRenderer.DrawText(g, text, font, r2, Color.FromArgb(10, 10, 14), flags);
            }
            TextRenderer.DrawText(g, text, font, r, color, flags);
        }

        protected override void OnPaint(PaintEventArgs e) { PaintInto(e.Graphics); }

        public void PaintInto(Graphics g)
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var page = PreviewPage ?? (Controller == null ? null : Controller.Top);
            if (page == null) return;
            if (_bgCache != null) g.DrawImageUnscaled(_bgCache, 0, 0);
            // Blend style: a frosted card in the photo's own colours, inset so the photo frames it.
            int inset = _pal != null ? 22 : 0;
            if (_pal != null)
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var card = new Rectangle(inset, inset, ClientSize.Width - inset * 2 - 1, ClientSize.Height - inset * 2 - 1);
                using (var path = Rounded(card, 20))
                {
                    using (var b = new SolidBrush(Color.FromArgb(BlendPalette.PanelAlpha, _pal.Panel))) g.FillPath(b, path);
                    using (var pen = new Pen(Color.FromArgb(170, _pal.Accent), 2f)) g.DrawPath(pen, path);
                }
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            }
            int pad = 28 + inset, y = pad, w = ClientSize.Width - pad * 2, bottom = ClientSize.Height - inset;
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

            DrawLabel(g, PreviewCrumb ?? Controller.Breadcrumb(), _small, new Rectangle(pad, y, w, 30), DimC, flags);
            y += 30;
            DrawLabel(g, page.Title(), TitleFont, new Rectangle(pad, y, w, 46), FgC, flags);
            y += 50;
            if (!string.IsNullOrEmpty(page.Status))
            {
                // Height from the text itself (at most 3 lines), so a second line is never cut off.
                int statusH = Math.Min(TextRenderer.MeasureText(g, page.Status, _small, new Size(w, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height,
                                       _small.Height * 3 + 6);
                DrawLabel(g, page.Status, _small, new Rectangle(pad, y, w, statusH), AccentC,
                                      TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                y += statusH + 4;
            }
            y += 6;

            string footer = (page.IsRoot
                ? "4-pedal (RS-31N):   middle = down    top = up    right = select    left = close menu\n3-pedal (Infinity):   left = up    middle = select    right = down"
                : "4-pedal (RS-31N):   middle = down    top = up    right = select    left = back\n3-pedal (Infinity):   left = up    middle = select    right = down    (back: RS-31N left)");
            int footerH = TextRenderer.MeasureText(footer, _small, new Size(w, 0), TextFormatFlags.WordBreak).Height + 24, rowH = 48;
            int rows = Math.Max(1, (bottom - y - footerH - 28) / rowH);
            if (page.Index < page.Scroll) page.Scroll = page.Index;
            if (page.Index >= page.Scroll + rows) page.Scroll = page.Index - rows + 1;

            for (int i = page.Scroll; i < page.Items.Count && i < page.Scroll + rows; i++)
            {
                var it = page.Items[i];
                var r = new Rectangle(pad - 10, y, w + 20, rowH - 4);
                bool selected = i == page.Index;
                if (selected && _pal != null)
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var path = Rounded(r, 10)) using (var b = new SolidBrush(_pal.Sel)) g.FillPath(b, path);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
                }
                else if (selected) using (var b = new SolidBrush(_bgCache != null ? Color.FromArgb(215, Sel) : Sel)) g.FillRectangle(b, r);
                Color rowFg = selected && _pal != null ? Color.White : FgC;
                var color = !it.Enabled ? DimC : rowFg;
                int detailW = string.IsNullOrEmpty(it.Detail) ? 0 : Math.Min(w / 2, TextRenderer.MeasureText(it.Detail, _item).Width + 10);
                DrawLabel(g, it.Text, _item, new Rectangle(pad, y + 4, w - detailW - 10, rowH - 8), color, flags);
                if (detailW > 0)
                    DrawLabel(g, it.Detail, _item, new Rectangle(pad + w - detailW, y + 4, detailW, rowH - 8),
                                          selected ? rowFg : DimC, flags | TextFormatFlags.Right);
                y += rowH;
            }
            if (page.Scroll > 0) DrawLabel(g, "▲ more", _small, new Rectangle(pad, y - rows * rowH - 26, w, 24), DimC, flags | TextFormatFlags.Right);
            if (page.Scroll + rows < page.Items.Count) DrawLabel(g, "▼ more (" + (page.Items.Count - page.Scroll - rows) + ")", _small, new Rectangle(pad, y, w, 24), DimC, flags | TextFormatFlags.Right);

            using (var p = new Pen(_pal != null ? Color.FromArgb(110, _pal.Accent) : Color.FromArgb(60, 60, 70))) g.DrawLine(p, pad, bottom - footerH, pad + w, bottom - footerH);
            DrawLabel(g, footer, _small, new Rectangle(pad, bottom - footerH + 8, w, footerH - 12), DimC,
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
        AppInfo _window;                      // the program in front when the menu opened
        AppInfo _app;                         // what "Find shortcuts" is about: _window, or the browser tab in it
        List<FoundShortcut> _found;           // shortcuts found for _app

        void Target(AppInfo a) { _app = a; _found = a == null ? null : _cache.Get(a.Exe); }

        string FoundEarlier(AppInfo a) { var f = _cache.Get(a.Exe); return f != null ? f.Count + " found earlier" : ""; }

        ConfigDoc.Mode ModeFor(AppInfo a, string keys) { return a != null && a.IsPage ? ConfigDoc.GameModeFor(keys) : ConfigDoc.DefaultModeFor(keys); }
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
            _window = AppInfo.Foreground();
            Target(_window);
            try { _doc.Reload(); } catch (Exception ex) { _toast("Config error: " + ex.Message); }
            string now = null;
            try { now = _doc.Snapshot(); } catch { }
            if (now != _lastSaved) _history.Clear();   // the file was changed outside the menu: old undo steps no longer fit
            _lastSaved = now;
            _stack.Clear();
            Push(RootPage());
            if (_history.Count > 0) Top.Index = 1;     // start on the first real item, so a quick select never undoes by accident
            _win.Place();
            ApplyBackground();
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

        void Push(MenuPage p)
        {
            if (!p.IsRoot && !p.NoBackRow) p.BackRow = GoBack;
            p.Refresh(); _stack.Add(p); _win.Invalidate();
        }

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

        // Saves the edited config and reloads it into the engine. The version before the change is kept for undo.
        void Save(int keepLayer, string message)
        {
            try
            {
                string before = _lastSaved;
                _apply(keepLayer); ApplyBackground();
                if (before != null)
                {
                    _history.Add(Tuple.Create(message, before));
                    if (_history.Count > MaxUndo) _history.RemoveAt(0);
                }
                _lastSaved = _doc.Snapshot();
                _toast(message + "   (undo: first page)"); _log("menu: " + message);
            }
            catch (Exception ex) { _toast("Not saved: " + ex.Message); _doc.Reload(); }
            RefreshAll();
        }

        // ---------------- undo

        const int MaxUndo = 10;
        readonly List<Tuple<string, string>> _history = new List<Tuple<string, string>>();   // (what changed, file before it)
        string _lastSaved;

        // Puts the file back to how it was before change i, which also undoes every later change.
        void UndoTo(int i)
        {
            var entry = _history[i];
            try
            {
                _doc.Restore(entry.Item2);
                _apply(Math.Min(_engine.LayerIndex, _doc.LayerCount - 1)); ApplyBackground();
                _lastSaved = _doc.Snapshot();
                int undone = _history.Count - i;
                _history.RemoveRange(i, undone);
                string msg = undone == 1 ? "Undone: " + entry.Item1 : "Undid " + undone + " changes";
                _toast(msg); _log("menu: " + msg);
            }
            catch (Exception ex) { _toast("Could not undo: " + ex.Message); _doc.Reload(); }
            PopTo(_stack[0]);
            Top.Index = 0;
        }

        MenuPage RecentChangesPage()
        {
            var page = Simple("Recent changes", () => Enumerable.Range(0, _history.Count).Reverse().Select(i =>
                new MenuItem(_history[i].Item1, () => UndoTo(i)) { Detail = i == _history.Count - 1 ? "latest" : "" }).ToList());
            page.Status = "Newest first. Selecting a change undoes it and every change above it.";
            return page;
        }

        // ---------------- putting keys on a pedal (with a check for shortcuts that close, lock or delete)

        void Assign(int vk, string keys, MenuPage returnTo)
        {
            string risk = ConfigDoc.RiskNote(keys);
            if (risk == null) { Bind(vk, keys, ModeFor(_app, keys)); PopTo(returnTo); return; }
            var page = Simple("Put " + keys + " on a pedal?", () => new List<MenuItem>
            {
                new MenuItem("No, don't", GoBack),
                new MenuItem("Yes, put it on " + KeyNames.PedalName(vk), () => { Bind(vk, keys, ConfigDoc.Mode.Once); PopTo(returnTo); }),
            });
            page.Status = keys + " " + risk + ". It will be sent once per press, never repeated.";
            page.NoBackRow = true;
            Push(page);
        }

        static MenuPage Simple(string title, Func<List<MenuItem>> build) { return new MenuPage { Title = () => title, Build = build }; }

        // ---------------- pages

        MenuPage RootPage()
        {
            return new MenuPage
            {
                Title = () => "Pedal menu",
                IsRoot = true,
                Status = "A layer is one set of pedal jobs. Tap the RS-31N left pedal to switch to the next layer.",
                Build = () =>
                {
                    var items = new List<MenuItem>();
                    if (_history.Count > 0) items.Add(new MenuItem("Undo: " + _history[_history.Count - 1].Item1, () => UndoTo(_history.Count - 1)));
                    if (_window != null) items.Add(new MenuItem("Find shortcuts for " + _window.Name, () => { Target(_window); Push(FindPage()); }) { Detail = FoundEarlier(_window) });
                    if (_window != null && _window.IsBrowser && _window.PageTitle.Length > 0)
                    {
                        var tab = _window.ForPage();   // a browser game or web app, kept apart from the browser itself
                        items.Add(new MenuItem("Find shortcuts for this tab: " + tab.Name, () => { Target(tab); Push(FindPage()); }) { Detail = FoundEarlier(tab) });
                    }
                    items.Add(new MenuItem("Change what the pedals do", () => Push(LayerPage())) { Detail = "layer: " + _doc.LayerName(Layer) });
                    items.Add(new MenuItem("Add a new layer", () => Push(AddLayerPage())));
                    items.Add(new MenuItem("Switch to another layer…", () => Push(GoToLayerPage())));
                    items.Add(new MenuItem("Menu background…", () => Push(BackgroundPage())) { Detail = BackgroundName() });
                    if (_history.Count > 0) items.Add(new MenuItem("Recent changes…", () => Push(RecentChangesPage())) { Detail = _history.Count + " to undo" });
                    items.Add(new MenuItem("Release stuck keys", () => { _engine.ReleaseStuckKeys(); _toast("Released Ctrl, Shift, Alt and Win"); })
                              { Detail = "if Ctrl or Shift seems held" });
                    items.Add(new MenuItem("Close menu", Close));
                    return items;
                }
            };
        }

        MenuPage GoToLayerPage()
        {
            return Simple("Switch to another layer", () => Enumerable.Range(0, _doc.LayerCount).Select(i =>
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
            var page = Simple("Delete layer \"" + _doc.LayerName(Layer) + "\"?", () => new List<MenuItem>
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
            page.Status = "You can undo this afterwards from the first page.";
            page.NoBackRow = true;
            return page;
        }

        // What one pedal does on the current layer.
        MenuPage PedalPage(int vk)
        {
            MenuPage self = null;
            return self = new MenuPage
            {
                Title = () => KeyNames.PedalName(vk) + ": " + ConfigDoc.Describe(_doc.GetAction(Layer, vk)),
                Build = () =>
                {
                    var current = _doc.GetAction(Layer, vk);
                    var mode = ConfigDoc.ModeOf(current);
                    string keys = ConfigDoc.KeysOf(current);
                    // A newly picked shortcut gets the safe default for its keys (repeat only for moving/deleting);
                    // the repeat choices below can change it afterwards.
                    Action<string> bind = k => Assign(vk, k, self);   // saves (or asks first) and comes back here
                    var items = new List<MenuItem>
                    {
                        new MenuItem("Common shortcuts…", () => Push(CatalogPage(bind))),
                        new MenuItem("Make my own key combination…", () => Push(ComboPage(bind))),
                        new MenuItem("Mouse buttons…", () => Push(MousePage(vk))),
                    };
                    if (_found != null && _found.Count > 0)
                        items.Insert(0, new MenuItem("Shortcuts found for " + _app.Name + "…", () => Push(FoundListPage(f => bind(f.Keys)))) { Detail = _found.Count.ToString() });
                    if (keys != null)
                    {
                        bool risky = ConfigDoc.RiskNote(keys) != null;
                        items.Add(new MenuItem((mode == ConfigDoc.Mode.Repeat ? "● " : "○ ") + "Repeat while held", () => Bind(vk, keys, ConfigDoc.Mode.Repeat))
                                  { Enabled = !risky, Detail = risky ? "not for " + keys : null });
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
            Save(Layer, KeyNames.PedalName(vk) + " now does " + keys
                        + (mode == ConfigDoc.Mode.Repeat ? ", repeating while held" : mode == ConfigDoc.Mode.Hold ? ", held down while pressed" : "")
                        + "  (layer: " + _doc.LayerName(Layer) + ")");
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

        // ---------------- menu background (photos in the "backgrounds" folder next to the config)

        string BackgroundsDir { get { return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_doc.Path), "backgrounds"); } }

        string BackgroundName()
        {
            string f = _engine.Config.MenuBackground;
            return string.IsNullOrEmpty(f) ? "none" : System.IO.Path.GetFileNameWithoutExtension(f);
        }

        void ApplyBackground()
        {
            var cfg = _engine.Config;
            string path = string.IsNullOrEmpty(cfg.MenuBackground) ? null : System.IO.Path.Combine(BackgroundsDir, cfg.MenuBackground);
            _win.SetBackground(path, cfg.MenuBackgroundDim, cfg.MenuStyle == "blend");
        }

        MenuPage BackgroundPage()
        {
            return new MenuPage
            {
                Title = () => "Menu background",
                Status = "Photos come from the \"backgrounds\" folder next to the app.",
                Build = () =>
                {
                    string current = _engine.Config.MenuBackground ?? "";
                    var items = new List<MenuItem>
                    {
                        new MenuItem((current == "" ? "● " : "○ ") + "None (plain dark)", () => SetBackgroundSetting("menuBackground", "", "Menu background off")),
                    };
                    var files = System.IO.Directory.Exists(BackgroundsDir)
                        ? System.IO.Directory.GetFiles(BackgroundsDir).Where(f => new[] { ".jpg", ".jpeg", ".png", ".bmp" }.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f).ToList()
                        : new List<string>();
                    foreach (var f in files)
                    {
                        string name = System.IO.Path.GetFileName(f);
                        items.Add(new MenuItem((string.Equals(name, current, StringComparison.OrdinalIgnoreCase) ? "● " : "○ ") + System.IO.Path.GetFileNameWithoutExtension(f),
                                               () => SetBackgroundSetting("menuBackground", name, "Menu background: " + System.IO.Path.GetFileNameWithoutExtension(name))));
                    }
                    double dim = _engine.Config.MenuBackgroundDim;
                    items.Add(new MenuItem("Photo brighter", () => SetBackgroundSetting("menuBackgroundDim", Math.Round(Math.Max(0.3, dim - 0.1), 2), "Photo brighter")) { Detail = "darkness " + (int)Math.Round(dim * 100) + "%", Enabled = current != "" });
                    items.Add(new MenuItem("Photo darker", () => SetBackgroundSetting("menuBackgroundDim", Math.Round(Math.Min(0.9, dim + 0.1), 2), "Photo darker")) { Enabled = current != "" });
                    bool blend = _engine.Config.MenuStyle == "blend";
                    items.Add(new MenuItem("Menu style", () => SetBackgroundSetting("menuStyle", blend ? "dark" : "blend",
                                                                                   blend ? "Menu style: dark" : "Menu style: blend with photo"))
                              { Detail = blend ? "blend with photo" : "dark", Enabled = current != "" });
                    return items;
                }
            };
        }

        void SetBackgroundSetting(string key, object value, string message)
        {
            _doc.SetSetting(key, value);
            Save(Layer, message);
        }

        // ---------------- shortcut pickers

        MenuPage CatalogPage(Action<string> pick)
        {
            return Simple("Common shortcuts", () => Catalog.Groups.Select(g =>
                new MenuItem(g.Key, () => Push(Simple(g.Key, () => g.Value.Select(s =>
                    new MenuItem(s.Item1, () => pick(s.Item2)) { Detail = s.Item2 }).ToList())))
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
                Title = () => "Make my own key combination" + (combo().Length > 0 ? ": " + combo() : ""),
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
                    items.Add(new MenuItem("Use " + (key == null ? "…" : combo()), () => pick(combo())) { Enabled = key != null });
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

        // Remembered "search the web for this app?" answers, kept in the config as "webSearch": { "app.exe": true }.
        bool? WebSearchAnswer(AppInfo app)
        {
            bool v; return _engine.Config.WebSearch.TryGetValue(app.Exe, out v) ? v : (bool?)null;
        }

        void RememberWebSearch(AppInfo app, bool yes)
        {
            var old = _doc.GetSetting("webSearch") as Dictionary<string, object>;
            var map = new Dictionary<string, object>();
            if (old != null) foreach (var kv in old) if (!string.Equals(kv.Key, app.Exe, StringComparison.OrdinalIgnoreCase)) map[kv.Key] = kv.Value;
            map[app.Exe.ToLowerInvariant()] = yes;
            _doc.SetSetting("webSearch", map);
            Save(Layer, "Automatic web search for " + app.Name + ": " + (yes ? "on" : "off"));
        }

        MenuPage FindPage()
        {
            var app = _app;
            MenuPage page = null;
            bool searching = false, asking = false;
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
                    if (asking)
                    {
                        items.Add(new MenuItem("Yes, search now (and always for " + app.Name + ")", () => { asking = false; RememberWebSearch(app, true); runClaude(false); }));
                        items.Add(new MenuItem("No, not for " + app.Name, () =>
                        {
                            asking = false; RememberWebSearch(app, false);
                            page.Status = "Web search is off for " + app.Name + ". You can still search from this page any time.";
                            page.Refresh(); _win.Invalidate();
                        }));
                    }
                    else if (!searching) items.Add(new MenuItem(_found != null && _found.Any(f => f.Source == "Claude") ? "Search again with Claude" : "Search the web with Claude", () => runClaude(true)));
                    if (!searching && !asking && _found != null && _found.Count >= 3)
                        items.Add(new MenuItem("Make a recommended layer for " + app.Name + "…", () => Push(RecommendPage(app))));
                    if (_found != null) items.AddRange(_found.Select(row));
                    var answer = WebSearchAnswer(app);
                    if (!asking && answer != null)
                        items.Add(new MenuItem("Automatic web search for " + app.Name, () => RememberWebSearch(app, answer != true)) { Detail = answer == true ? "on" : "off" });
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
                page.Status = (force ? "" : "Only " + (_found == null ? 0 : _found.Count) + " found in " + app.Name + "'s own menus, so ")
                            + "Asking Claude to search the web for " + app.Name + " shortcuts… (usually 30–90 s, RS-31N left cancels)";
                page.Refresh();
                var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                timer.Tick += delegate
                {
                    if (!searching) { timer.Dispose(); return; }
                    page.Status = "Asking Claude to search the web for " + app.Name + " shortcuts… " + (int)(DateTime.Now - started).TotalSeconds + " s (RS-31N left cancels)";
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
                        if (result == null) { page.Status = "Web search failed: " + error; _log("claude lookup failed: " + error); }
                        else
                        {
                            var fromApp = (_found ?? new List<FoundShortcut>()).Where(f => f.Source == "app");
                            _found = ShortcutFinder.Dedupe(fromApp.Concat(result));
                            _cache.Put(app, _found);
                            page.Status = "Found " + result.Count + " on the web (marked \"web\": check they work in your version). Pick one to put it on a pedal.";
                            _log("claude found " + result.Count + " for " + app.Exe);
                        }
                        page.Refresh(); _win.Invalidate();
                    }));
                }) { IsBackground = true }.Start();
            };

            if (_found == null)
            {
                page.Status = app.IsPage ? "Reading the tab's address…" : "Reading " + app.Name + "'s own menus…";
                searching = true;
                new Thread(() =>
                {
                    var fromApp = ShortcutFinder.FromApp(app);
                    _win.BeginInvoke(new Action(() =>
                    {
                        searching = false;
                        _found = fromApp;
                        if (fromApp.Count > 0) _cache.Put(app, fromApp);
                        page.Status = app.IsPage
                            ? "Browser tab" + (app.Site.Length > 0 ? " at " + app.Site : "") + ". A tab's keyboard controls can only be found on the web."
                            : "Found " + fromApp.Count + " shortcuts in " + app.Name + "'s own menus.";
                        page.Refresh(); _win.Invalidate();
                        if (fromApp.Count < 15 && Top == page)   // the app lists few: the web may know more
                        {
                            var answer = WebSearchAnswer(app);
                            if (answer == true) runClaude(false);
                            else if (answer == null)
                            {
                                asking = true;
                                page.Status = app.IsPage
                                    ? "Ask Claude to search the web for the keyboard controls of \"" + app.Name + "\"? It sends this tab's title"
                                      + (app.Site.Length > 0 ? " and site" : "") + ". (30–90 s. Your answer is remembered for this tab.)"
                                    : "Only " + fromApp.Count + " found in " + app.Name + "'s own menus. Ask Claude to search the web for more? "
                                      + "(30–90 s. Your answer is remembered for " + app.Name + ".)";
                                page.Index = 0; page.Refresh(); _win.Invalidate();
                            }
                            else page.Status += " Web search is off for " + app.Name + ".";
                        }
                    }));
                }) { IsBackground = true }.Start();
            }
            else page.Status = _found.Count + " shortcuts found earlier. Pick one to put it on a pedal.";
            return page;
        }

        // ---------------- recommended layer: Claude picks one found shortcut per pedal; the user reviews before anything is saved

        MenuPage RecommendPage(AppInfo app)
        {
            MenuPage page = null;
            ShortcutFinder.Recommendation rec = null;
            bool thinking = true;
            var cts = new CancellationTokenSource();
            var list = _found.ToList();
            var current = AssignablePedals.ToDictionary(vk => vk, vk => ConfigDoc.Describe(_doc.GetAction(Layer, vk)));   // read on the UI thread
            page = new MenuPage
            {
                Title = () => "Recommended layer for " + app.Name,
                Status = "Asking Claude to pick the best of the " + list.Count + " shortcuts for your pedals… (usually under 20 s, RS-31N left cancels)",
                NoBackRow = true,
                Build = () =>
                {
                    var items = new List<MenuItem>();
                    if (thinking || rec == null) { items.Add(new MenuItem("Cancel", GoBack)); return items; }
                    items.Add(new MenuItem("Create layer \"" + _doc.UniqueLayerName(app.Name) + "\" with these", () => CreateRecommendedLayer(app, rec))
                              { Enabled = rec.Pedals.Count > 0 });
                    foreach (int vk in AssignablePedals)
                    {
                        int v = vk;
                        FoundShortcut f;
                        rec.Pedals.TryGetValue(v, out f);
                        items.Add(new MenuItem(KeyNames.PedalName(v), () => Push(ChangeRecommendedPage(rec, v, list)))
                                  { Detail = f == null ? "(empty)" : f.Name + "  " + f.Keys });
                    }
                    items.Add(new MenuItem("Cancel (create nothing)", GoBack));
                    return items;
                },
                OnLeave = () => cts.Cancel(),
            };
            var settings = _claude();
            new Thread(() =>
            {
                string error;
                var r = ShortcutFinder.Recommend(app, list, vk => current[vk], settings, cts.Token, out error);
                _win.BeginInvoke(new Action(() =>
                {
                    thinking = false;
                    if (cts.IsCancellationRequested) return;
                    if (r == null) { page.Status = "Could not get a recommendation: " + error; _log("recommend failed: " + error); }
                    else
                    {
                        rec = r;
                        page.Status = (r.Reason.Length > 0 ? r.Reason + "  " : "") + "Select a pedal to change it. Nothing is saved until you create the layer.";
                        _log("recommended " + r.Pedals.Count + " pedals for " + app.Exe);
                    }
                    page.Index = 0; page.Refresh(); _win.Invalidate();
                }));
            }) { IsBackground = true }.Start();
            return page;
        }

        MenuPage ChangeRecommendedPage(ShortcutFinder.Recommendation rec, int vk, List<FoundShortcut> list)
        {
            var page = Simple(KeyNames.PedalName(vk) + " in the new layer", () =>
            {
                var items = new List<MenuItem> { new MenuItem("Leave this pedal empty", () => { rec.Pedals.Remove(vk); GoBack(); }) };
                items.AddRange(list.Where(f => ConfigDoc.RiskNote(f.Keys) == null)
                                   .Select(f => new MenuItem(f.Name, () => { rec.Pedals[vk] = f; GoBack(); }) { Detail = f.Keys }));
                return items;
            });
            page.Status = "Pick what this pedal should do. Shortcuts that close, quit, lock or delete aren't offered here.";
            return page;
        }

        void CreateRecommendedLayer(AppInfo app, ShortcutFinder.Recommendation rec)
        {
            string unique = _doc.UniqueLayerName(app.Name);
            int index = _doc.AddLayer(unique, Layer);
            foreach (var kv in rec.Pedals)
                _doc.SetAction(index, kv.Key, ConfigDoc.MakeKeys(kv.Value.Keys, ModeFor(app, kv.Value.Keys)));
            Save(index, "Added layer " + (index + 1) + ": " + unique + " (recommended)");
            PopTo(_stack[0]);
            Push(LayerPage());
        }

        // Choose which pedal gets a found shortcut. A normal list (move, then select), so pressing a pedal
        // to look around never overwrites anything.
        MenuPage AssignPage(FoundShortcut f)
        {
            return new MenuPage
            {
                Title = () => f.Name + "  (" + f.Keys + ")",
                Status = "Which pedal should do this? Move to it and select. Layer " + (Layer + 1) + ": " + _doc.LayerName(Layer) + ".",
                Build = () =>
                {
                    var items = AssignablePedals.Select(vk => new MenuItem(KeyNames.PedalName(vk), () =>
                    {
                        Assign(vk, f.Keys, _stack[_stack.Count - 2]);   // back to the shortcut list afterwards
                    }) { Detail = "now: " + ConfigDoc.Describe(_doc.GetAction(Layer, vk)) }).ToList();
                    items.Add(new MenuItem("Cancel (change nothing)", GoBack));
                    return items;
                },
                NoBackRow = true,
            };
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
