// Claude Usage Island - a tiny always-on-top overlay showing your Claude usage limits.
// Reads the Claude Code login from ~/.claude/.credentials.json (read-only) and polls
// https://api.anthropic.com/api/oauth/usage. Compiles with the csc.exe that ships with Windows (.NET 4.x, C# 5).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClaudeUsageIsland
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool created;
            Mutex mutex = new Mutex(true, "ClaudeUsageIsland_SingleInstance", out created);
            if (!created) return;
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new IslandForm());
            GC.KeepAlive(mutex);
        }
    }

    // ------------------------------------------------------------------ settings
    class Settings
    {
        // Anchor point of the collapsed pill: its left/center/right edge (by screen third) and top/bottom edge (by half).
        public bool HasPosition = false;
        public int PosX = 0, PosY = 0;
        public bool Locked = false;
        public string Style = "Island";        // Island | Number
        public string Size = "Medium";         // Small | Medium | Large
        public bool ShowSession = true, ShowWeekly = true, ShowModels = true;
        public int Opacity = 95;
        public int RefreshSeconds = 300;
        public bool ClickThrough = false;
        public bool ExpandOnHover = true;
        public bool CountdownLabels = false;
        public bool AutostartConfigured = false;

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeUsageIsland"); }
        }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                    int n; bool b;
                    switch (k)
                    {
                        case "PosX": if (int.TryParse(v, out n)) { s.PosX = n; s.HasPosition = true; } break;
                        case "PosY": if (int.TryParse(v, out n)) s.PosY = n; break;
                        case "Locked": if (bool.TryParse(v, out b)) s.Locked = b; break;
                        case "Style": s.Style = v; break;
                        case "Size": s.Size = v; break;
                        case "ShowSession": if (bool.TryParse(v, out b)) s.ShowSession = b; break;
                        case "ShowWeekly": if (bool.TryParse(v, out b)) s.ShowWeekly = b; break;
                        case "ShowModels": if (bool.TryParse(v, out b)) s.ShowModels = b; break;
                        case "Opacity": if (int.TryParse(v, out n)) s.Opacity = Math.Max(20, Math.Min(100, n)); break;
                        case "RefreshSeconds": if (int.TryParse(v, out n)) s.RefreshSeconds = Math.Max(120, n); break;
                        case "ClickThrough": if (bool.TryParse(v, out b)) s.ClickThrough = b; break;
                        case "ExpandOnHover": if (bool.TryParse(v, out b)) s.ExpandOnHover = b; break;
                        case "CountdownLabels": if (bool.TryParse(v, out b)) s.CountdownLabels = b; break;
                        case "AutostartConfigured": if (bool.TryParse(v, out b)) s.AutostartConfigured = b; break;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                StringBuilder sb = new StringBuilder();
                if (HasPosition)
                {
                    sb.AppendLine("PosX=" + PosX);
                    sb.AppendLine("PosY=" + PosY);
                }
                sb.AppendLine("Locked=" + Locked);
                sb.AppendLine("Style=" + Style);
                sb.AppendLine("Size=" + Size);
                sb.AppendLine("ShowSession=" + ShowSession);
                sb.AppendLine("ShowWeekly=" + ShowWeekly);
                sb.AppendLine("ShowModels=" + ShowModels);
                sb.AppendLine("Opacity=" + Opacity);
                sb.AppendLine("RefreshSeconds=" + RefreshSeconds);
                sb.AppendLine("ClickThrough=" + ClickThrough);
                sb.AppendLine("ExpandOnHover=" + ExpandOnHover);
                sb.AppendLine("CountdownLabels=" + CountdownLabels);
                sb.AppendLine("AutostartConfigured=" + AutostartConfigured);
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ usage API
    class UsageWindow
    {
        public string Key, Short, Long;
        public double Percent;
        public DateTime? ResetsUtc;
    }

    class UsageSnapshot
    {
        public List<UsageWindow> Windows = new List<UsageWindow>();
        public DateTime FetchedUtc;
    }

    static class UsageClient
    {
        static string ConfigDir()
        {
            string env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }

        // retryAfterSeconds: -1 unless the server rate-limited us (then the Retry-After value, or 0 if it sent none).
        public static UsageSnapshot Fetch(out string error, out int retryAfterSeconds)
        {
            error = null;
            retryAfterSeconds = -1;
            string path = Path.Combine(ConfigDir(), ".credentials.json");
            if (!File.Exists(path)) { error = "Sign in to Claude Code first"; return null; }

            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            string token = null;
            try
            {
                Dictionary<string, object> root = ser.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
                Dictionary<string, object> oauth = (root != null && root.ContainsKey("claudeAiOauth")) ? root["claudeAiOauth"] as Dictionary<string, object> : null;
                if (oauth != null && oauth.ContainsKey("accessToken")) token = oauth["accessToken"] as string;
            }
            catch { }
            if (string.IsNullOrEmpty(token)) { error = "No Claude login found"; return null; }

            string body;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(ApiUrl());
                req.Method = "GET";
                req.Timeout = 15000;
                req.Accept = "application/json";
                req.UserAgent = "claude-usage-island/1.0";
                req.Headers["Authorization"] = "Bearer " + token;
                req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                    body = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                HttpWebResponse r = ex.Response as HttpWebResponse;
                if (r != null)
                {
                    int code = (int)r.StatusCode;
                    if (code == 401 || code == 403) error = "Login expired - open Claude Code";
                    else if (code == 429)
                    {
                        error = "Rate limited";
                        retryAfterSeconds = ParseRetryAfter(r.Headers["Retry-After"]);
                    }
                    else error = "Usage API error " + code;
                }
                else error = "Offline";
                return null;
            }

            UsageSnapshot snap = new UsageSnapshot();
            snap.FetchedUtc = DateTime.UtcNow;
            try
            {
                Dictionary<string, object> root = ser.DeserializeObject(body) as Dictionary<string, object>;
                Add(snap, root, "five_hour", "5h", "Session (5h)");
                Add(snap, root, "seven_day", "7d", "Weekly");
                Add(snap, root, "seven_day_opus", "Opus", "Weekly Opus");
                Add(snap, root, "seven_day_sonnet", "Sonnet", "Weekly Sonnet");
            }
            catch { error = "Unexpected response"; return null; }
            if (snap.Windows.Count == 0) { error = "No limits reported"; return null; }
            return snap;
        }

        // For testing against a local mock server; only localhost URLs are accepted so the token can't be sent elsewhere.
        static string ApiUrl()
        {
            string o = Environment.GetEnvironmentVariable("CLAUDE_USAGE_ISLAND_API_URL");
            if (!string.IsNullOrEmpty(o) && (o.StartsWith("http://127.0.0.1:") || o.StartsWith("http://localhost:"))) return o;
            return "https://api.anthropic.com/api/oauth/usage";
        }

        static int ParseRetryAfter(string v)
        {
            if (string.IsNullOrEmpty(v)) return 0;
            int secs;
            if (int.TryParse(v.Trim(), out secs)) return Math.Max(0, secs);
            DateTime when;
            if (DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out when))
                return Math.Max(0, (int)(when - DateTime.UtcNow).TotalSeconds);
            return 0;
        }

        static void Add(UsageSnapshot snap, Dictionary<string, object> root, string key, string shortName, string longName)
        {
            if (root == null || !root.ContainsKey(key)) return;
            Dictionary<string, object> w = root[key] as Dictionary<string, object>;
            if (w == null || !w.ContainsKey("utilization") || w["utilization"] == null) return;
            UsageWindow u = new UsageWindow();
            u.Key = key; u.Short = shortName; u.Long = longName;
            u.Percent = Convert.ToDouble(w["utilization"], CultureInfo.InvariantCulture);
            object ra;
            if (w.TryGetValue("resets_at", out ra) && ra is string)
            {
                DateTimeOffset dto;
                if (DateTimeOffset.TryParse((string)ra, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                    u.ResetsUtc = dto.UtcDateTime;
            }
            snap.Windows.Add(u);
        }
    }

    // ------------------------------------------------------------------ overlay
    class IslandForm : Form
    {
        #region native
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; public POINT(int x, int y) { this.x = x; this.y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_NOACTIVATE = 0x08000000;
        const int GWL_EXSTYLE = -20;
        #endregion

        static readonly Color BgColor = Color.FromArgb(236, 18, 18, 20);
        static readonly Color BorderColor = Color.FromArgb(46, 255, 255, 255);
        static readonly Color TextColor = Color.FromArgb(244, 244, 245);
        static readonly Color DimColor = Color.FromArgb(161, 161, 170);
        static readonly Color TrackColor = Color.FromArgb(60, 60, 66);
        static readonly Color Accent = Color.FromArgb(217, 119, 87);
        static readonly Color Green = Color.FromArgb(74, 222, 128);
        static readonly Color Amber = Color.FromArgb(251, 191, 36);
        static readonly Color Red = Color.FromArgb(248, 113, 113);

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string AppName = "ClaudeUsageIsland";

        Settings settings = Settings.Load();
        UsageSnapshot snapshot;
        string lastError;
        bool fetching, hovered, dragging;
        int hoverTicks;
        DateTime blockedUntilUtc = DateTime.MinValue, lastRequestUtc = DateTime.MinValue;
        int rateLimitStreak;
        float dpi = 1f;

        System.Windows.Forms.Timer refreshTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer retryTimer = new System.Windows.Forms.Timer();
        NotifyIcon tray = new NotifyIcon();
        ContextMenuStrip menu = new ContextMenuStrip();
        IntPtr trayIconHandle = IntPtr.Zero;

        public IslandForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            Text = "Claude Usage Island";
            Size = new Size(10, 10);
            Location = new Point(-2000, -2000);

            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;

            menu.Items.Add("Loading...");
            menu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) { BuildMenu(); e.Cancel = false; };

            tray.ContextMenuStrip = menu;
            tray.Text = "Claude usage";
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) RefreshNow(true); };
            UpdateTray();

            refreshTimer.Interval = settings.RefreshSeconds * 1000;
            refreshTimer.Tick += delegate { RefreshNow(false); };
            retryTimer.Tick += delegate { retryTimer.Stop(); RefreshNow(false); };
            uiTimer.Interval = 30000;
            uiTimer.Tick += delegate { Render(); KeepOnTop(); };
            hoverTimer.Interval = 120;
            hoverTimer.Tick += delegate { CheckHover(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                if (settings != null && settings.ClickThrough) cp.ExStyle |= WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // Start with Windows is on by default; after the first run, respect whatever the user chose.
            if (!settings.AutostartConfigured)
            {
                SetAutostart(true);
                settings.AutostartConfigured = true;
                settings.Save();
            }
            else if (IsAutostart()) SetAutostart(true); // keeps the registered path current if the exe was moved
            Render();
            RefreshNow(false);
            refreshTimer.Start();
            uiTimer.Start();
            hoverTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            tray.Visible = false;
            tray.Dispose();
            if (trayIconHandle != IntPtr.Zero) DestroyIcon(trayIconHandle);
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------ data
        // The usage endpoint is rate-limited per Claude login (shared with Claude Code and other tools), and retrying
        // while limited keeps it limited. So after a 429 we send nothing until the wait is over, not even on a click.
        bool RateLimited { get { return DateTime.UtcNow < blockedUntilUtc; } }

        void RefreshNow(bool manual)
        {
            if (fetching || RateLimited) return;
            if (manual && (DateTime.UtcNow - lastRequestUtc).TotalSeconds < 30) return;
            fetching = true;
            lastRequestUtc = DateTime.UtcNow;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                int retryAfter = -1;
                UsageSnapshot snap = null;
                try { snap = UsageClient.Fetch(out err, out retryAfter); }
                catch (Exception ex) { err = ex.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        fetching = false;
                        if (snap != null) { snapshot = snap; lastError = null; rateLimitStreak = 0; }
                        else if (retryAfter >= 0) OnRateLimited(retryAfter);
                        else lastError = err;
                        Render();
                        UpdateTray();
                    });
                }
                catch { }
            });
        }

        void OnRateLimited(int retryAfterSeconds)
        {
            rateLimitStreak++;
            // Without a usable Retry-After, back off 5, 10, 20, 40 min, then hourly.
            int wait = retryAfterSeconds > 0 ? retryAfterSeconds : 300 << Math.Min(rateLimitStreak - 1, 4);
            wait = Math.Max(60, Math.Min(3600, wait));
            blockedUntilUtc = DateTime.UtcNow.AddSeconds(wait);
            lastError = "Rate limited, retrying at " + blockedUntilUtc.ToLocalTime().ToString("h:mm tt", CultureInfo.CurrentCulture);
            retryTimer.Stop();
            retryTimer.Interval = wait * 1000 + 1000;
            retryTimer.Start();
        }

        List<UsageWindow> VisibleWindows()
        {
            List<UsageWindow> list = new List<UsageWindow>();
            if (snapshot == null) return list;
            foreach (UsageWindow w in snapshot.Windows)
            {
                if (w.Key == "five_hour" && settings.ShowSession) list.Add(w);
                else if (w.Key == "seven_day" && settings.ShowWeekly) list.Add(w);
                else if ((w.Key == "seven_day_opus" || w.Key == "seven_day_sonnet") && settings.ShowModels) list.Add(w);
            }
            return list;
        }

        static Color ColorFor(double pct)
        {
            if (pct >= 80) return Red;
            if (pct >= 50) return Amber;
            return Green;
        }

        static string Until(DateTime? utc)
        {
            if (!utc.HasValue) return "";
            TimeSpan d = utc.Value - DateTime.UtcNow;
            if (d.TotalSeconds <= 0) return "now";
            if (d.TotalHours < 1) return Math.Max(1, (int)d.TotalMinutes) + "m";
            if (d.TotalHours < 24) return (int)d.TotalHours + "h " + d.Minutes + "m";
            return (int)d.TotalDays + "d " + d.Hours + "h";
        }

        static string Countdown(DateTime resetsUtc)
        {
            TimeSpan d = resetsUtc - DateTime.UtcNow;
            if (d.TotalDays >= 1) return (int)d.TotalDays + "d";
            if (d.TotalHours >= 1) return (int)d.TotalHours + "h";
            return Math.Max(0, (int)Math.Ceiling(d.TotalMinutes)) + "m";
        }

        static string Pct(double p) { return Math.Round(p).ToString(CultureInfo.InvariantCulture) + "%"; }

        // ------------------------------------------------------------ drawing
        float UiScale
        {
            get
            {
                float s = settings.Size == "Small" ? 0.85f : settings.Size == "Large" ? 1.3f : 1f;
                return s * dpi;
            }
        }

        static int R(float f) { return (int)Math.Ceiling(f); }

        static GraphicsPath Rounded(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Lays out (and optionally draws) the island. Returns its size.
        Size PaintIsland(Graphics g, bool expanded, bool draw)
        {
            float s = UiScale;
            List<UsageWindow> wins = VisibleWindows();
            bool island = expanded || settings.Style == "Island";
            bool stale = snapshot != null && lastError != null;

            using (Font fLabel = new Font("Segoe UI", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fPct = new Font("Segoe UI Semibold", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fBig = new Font("Segoe UI Semibold", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fSmall = new Font("Segoe UI", 10f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

                float padX = (island ? 12f : 10f) * s;
                float h = island ? (expanded ? 44f : 30f) * s : 26f * s;
                float x = padX;
                float cy1 = expanded ? 16f * s : h / 2f;
                float cy2 = 31f * s;

                List<Action<Graphics>> ops = new List<Action<Graphics>>();

                if (wins.Count == 0)
                {
                    string msg = lastError ?? (snapshot == null ? "Claude usage..." : "Nothing selected");
                    Color mc = lastError != null ? Amber : TextColor;
                    float tw = g.MeasureString(msg, fLabel, PointF.Empty, sf).Width;
                    float tx = x;
                    ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(mc)) gg.DrawString(msg, fLabel, b, new RectangleF(tx, 0, tw + 4, h), sf); });
                    x += tw;
                    h = island ? 30f * s : 26f * s;
                }
                else
                {
                    float gap = island ? 14f * s : 12f * s;
                    for (int i = 0; i < wins.Count; i++)
                    {
                        UsageWindow w = wins[i];
                        Color c = ColorFor(w.Percent);
                        string pct = Pct(w.Percent);
                        float startX = x;
                        string countdown = (w.Key == "five_hour" || w.Key == "seven_day") && settings.CountdownLabels && w.ResetsUtc.HasValue ? Countdown(w.ResetsUtc.Value) : null;
                        if (island)
                        {
                            string label = countdown ?? w.Short;
                            float lw = g.MeasureString(label, fLabel, PointF.Empty, sf).Width;
                            float bw = 34f * s, bh = 5f * s;
                            float pw = g.MeasureString(pct, fPct, PointF.Empty, sf).Width;
                            float lx = x, bx = x + lw + 6f * s, px = bx + bw + 6f * s;
                            float rowW = px + pw - x;
                            double frac = Math.Max(0, Math.Min(1, w.Percent / 100.0));
                            ops.Add(delegate(Graphics gg)
                            {
                                using (SolidBrush b = new SolidBrush(DimColor)) gg.DrawString(label, fLabel, b, new RectangleF(lx, cy1 - 10f * s, lw + 4, 20f * s), sf);
                                using (GraphicsPath tp = Rounded(new RectangleF(bx, cy1 - bh / 2, bw, bh), bh / 2))
                                using (SolidBrush tb = new SolidBrush(TrackColor)) gg.FillPath(tb, tp);
                                if (frac > 0)
                                {
                                    float fw = Math.Max(bh, (float)(bw * frac));
                                    using (GraphicsPath fp = Rounded(new RectangleF(bx, cy1 - bh / 2, fw, bh), bh / 2))
                                    using (SolidBrush fb = new SolidBrush(c)) gg.FillPath(fb, fp);
                                }
                                using (SolidBrush b = new SolidBrush(c)) gg.DrawString(pct, fPct, b, new RectangleF(px, cy1 - 10f * s, pw + 4, 20f * s), sf);
                            });
                            float itemW = rowW;
                            if (expanded)
                            {
                                string sub = w.ResetsUtc.HasValue ? "resets in " + Until(w.ResetsUtc) : w.Long;
                                if (w.Key != "five_hour" && w.Key != "seven_day") sub = w.Long.Replace("Weekly ", "") + " - " + sub;
                                float sw = g.MeasureString(sub, fSmall, PointF.Empty, sf).Width;
                                float sx = x;
                                ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(DimColor)) gg.DrawString(sub, fSmall, b, new RectangleF(sx, cy2 - 8f * s, sw + 4, 16f * s), sf); });
                                itemW = Math.Max(itemW, sw);
                            }
                            x = startX + itemW;
                        }
                        else
                        {
                            float hh = h;
                            if (countdown != null)
                            {
                                float cw = g.MeasureString(countdown, fLabel, PointF.Empty, sf).Width;
                                float cx = x;
                                ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(DimColor)) gg.DrawString(countdown, fLabel, b, new RectangleF(cx, 0, cw + 4, hh), sf); });
                                x += cw + 5f * s;
                            }
                            float pw = g.MeasureString(pct, fBig, PointF.Empty, sf).Width;
                            float px = x;
                            ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(c)) gg.DrawString(pct, fBig, b, new RectangleF(px, 0, pw + 4, hh), sf); });
                            x += pw;
                        }
                        if (i < wins.Count - 1) x += gap;
                    }
                    if (stale)
                    {
                        string note = lastError.Split(new[] { " - ", "," }, StringSplitOptions.None)[0];
                        float nw = g.MeasureString(note, fLabel, PointF.Empty, sf).Width;
                        float nx = x + gap;
                        float yy = island ? cy1 : h / 2f;
                        ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(Amber)) gg.DrawString(note, fLabel, b, new RectangleF(nx, yy - 10f * s, nw + 4, 20f * s), sf); });
                        x = nx + nw;
                    }
                }

                x += padX;
                int W = Math.Max(R(x), R(h));
                int H = R(h);
                if (draw)
                {
                    g.Clear(Color.Transparent);
                    RectangleF rr = new RectangleF(0.5f, 0.5f, W - 1f, H - 1f);
                    float radius = Math.Min(H / 2f, 15f * s);
                    using (GraphicsPath p = Rounded(rr, radius))
                    {
                        using (SolidBrush b = new SolidBrush(BgColor)) g.FillPath(b, p);
                        using (Pen pen = new Pen(BorderColor, 1f)) g.DrawPath(pen, p);
                    }
                    foreach (Action<Graphics> op in ops) op(g);
                }
                return new Size(W, H);
            }
        }

        void Render()
        {
            if (IsDisposed || !IsHandleCreated) return;
            bool expanded = hovered && settings.ExpandOnHover && VisibleWindows().Count > 0;
            Size collapsed, actual;
            using (Bitmap mb = new Bitmap(1, 1))
            using (Graphics mg = Graphics.FromImage(mb))
            {
                mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                collapsed = PaintIsland(mg, false, false);
                actual = expanded ? PaintIsland(mg, true, false) : collapsed;
            }
            using (Bitmap bmp = new Bitmap(actual.Width, actual.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    PaintIsland(g, expanded, true);
                }
                Point pos = dragging ? WindowRect().Location : Placement(actual);
                Push(bmp, pos);
            }
        }

        void Push(Bitmap bmp, Point pos)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = SelectObject(memDc, hBmp);
            try
            {
                SIZE size = new SIZE(bmp.Width, bmp.Height);
                POINT src = new POINT(0, 0);
                POINT top = new POINT(pos.X, pos.Y);
                BLENDFUNCTION blend = new BLENDFUNCTION();
                blend.BlendOp = 0;
                blend.SourceConstantAlpha = (byte)(255 * Math.Max(20, Math.Min(100, settings.Opacity)) / 100);
                blend.AlphaFormat = 1; // AC_SRC_ALPHA
                UpdateLayeredWindow(Handle, screenDc, ref top, ref size, memDc, ref src, 0, ref blend, 2);
            }
            finally
            {
                SelectObject(memDc, old);
                DeleteObject(hBmp);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        // ------------------------------------------------------------ placement
        // The saved point is the pill's nearest horizontal edge (left/center/right third of the screen)
        // and vertical edge (top/bottom half), so width changes and hover expansion grow away from that edge.
        Point AnchorPoint()
        {
            if (settings.HasPosition) return new Point(settings.PosX, settings.PosY);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int m = (int)(12 * dpi);
            return new Point(wa.Right - m, wa.Bottom - m);
        }

        static Point AnchorOf(Rectangle r, Rectangle wa)
        {
            int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            int x;
            if (cx < wa.Left + wa.Width / 3) x = r.Left;
            else if (cx > wa.Left + wa.Width * 2 / 3) x = r.Right;
            else x = cx;
            int y = cy < wa.Top + wa.Height / 2 ? r.Top : r.Bottom;
            return new Point(x, y);
        }

        static Rectangle RectAt(Point a, Size sz, Rectangle wa)
        {
            int x;
            if (a.X < wa.Left + wa.Width / 3) x = a.X;
            else if (a.X > wa.Left + wa.Width * 2 / 3) x = a.X - sz.Width;
            else x = a.X - sz.Width / 2;
            int y = a.Y < wa.Top + wa.Height / 2 ? a.Y : a.Y - sz.Height;
            x = Math.Max(wa.Left, Math.Min(x, wa.Right - sz.Width));
            y = Math.Max(wa.Top, Math.Min(y, wa.Bottom - sz.Height));
            return new Rectangle(x, y, sz.Width, sz.Height);
        }

        Point Placement(Size actual)
        {
            Point a = AnchorPoint();
            return RectAt(a, actual, Screen.FromPoint(a).WorkingArea).Location;
        }

        // Form.Bounds isn't updated when UpdateLayeredWindow moves or resizes the window, so ask Windows.
        Rectangle WindowRect()
        {
            RECT r;
            if (!IsHandleCreated || !GetWindowRect(Handle, out r)) return Rectangle.Empty;
            return Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom);
        }

        void OnDragEnd()
        {
            Rectangle r = WindowRect();
            Point a = AnchorOf(r, Screen.FromRectangle(r).WorkingArea);
            settings.HasPosition = true;
            settings.PosX = a.X;
            settings.PosY = a.Y;
            settings.Save();
            Render();
        }

        // ------------------------------------------------------------ input
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (settings.Locked) { RefreshNow(true); return; }
            Point before = WindowRect().Location;
            dragging = true;
            ReleaseCapture();
            SendMessage(Handle, 0xA1 /*WM_NCLBUTTONDOWN*/, (IntPtr)2 /*HTCAPTION*/, IntPtr.Zero);
            dragging = false;
            Point after = WindowRect().Location;
            if (Math.Abs(after.X - before.X) + Math.Abs(after.Y - before.Y) > 2) OnDragEnd();
            else RefreshNow(true);
        }

        protected override void WndProc(ref Message m)
        {
            // Caption right-click (from the drag trick) -> our menu instead of the system menu.
            // The menu only closes on an outside click if our app is in the foreground, and WS_EX_NOACTIVATE prevents that.
            if (m.Msg == 0x7B /*WM_CONTEXTMENU*/) { SetForegroundWindow(Handle); menu.Show(Cursor.Position); return; }
            if (m.Msg == 0xA3 /*WM_NCLBUTTONDBLCLK*/) return;
            base.WndProc(ref m);
        }

        void CheckHover()
        {
            bool over = WindowRect().Contains(Cursor.Position);
            if (over) hoverTicks++; else hoverTicks = 0;
            bool want = hoverTicks >= 2;
            if (want != hovered) { hovered = want; Render(); }
        }

        void KeepOnTop()
        {
            if (IsHandleCreated) SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }

        void ApplyClickThrough()
        {
            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            ex = settings.ClickThrough ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
            SetWindowLong(Handle, GWL_EXSTYLE, ex);
        }

        // ------------------------------------------------------------ tray
        void UpdateTray()
        {
            UsageWindow session = null;
            StringBuilder tip = new StringBuilder();
            if (snapshot != null)
            {
                foreach (UsageWindow w in snapshot.Windows)
                {
                    if (w.Key == "five_hour") session = w;
                    if (w.Key == "five_hour" || w.Key == "seven_day")
                    {
                        if (tip.Length > 0) tip.Append("\n");
                        tip.Append(w.Long + ": " + Pct(w.Percent));
                        if (w.ResetsUtc.HasValue) tip.Append(" (" + Until(w.ResetsUtc) + ")");
                    }
                }
            }
            if (lastError != null) { if (tip.Length > 0) tip.Append("\n"); tip.Append(lastError); }
            string t = tip.Length == 0 ? "Claude usage" : tip.ToString();
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;

            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 24, 24, 27))) g.FillEllipse(bg, 1, 1, 30, 30);
                    using (Pen track = new Pen(TrackColor, 5f)) g.DrawEllipse(track, 5, 5, 22, 22);
                    if (session != null)
                    {
                        float sweep = (float)(Math.Max(0, Math.Min(100, session.Percent)) * 3.6);
                        if (sweep > 0)
                            using (Pen arc = new Pen(ColorFor(session.Percent), 5f)) g.DrawArc(arc, 5, 5, 22, 22, -90, Math.Max(sweep, 8));
                    }
                    else using (SolidBrush b = new SolidBrush(lastError != null ? Amber : Accent)) g.FillEllipse(b, 12, 12, 8, 8);
                }
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (trayIconHandle != IntPtr.Zero) DestroyIcon(trayIconHandle);
                trayIconHandle = h;
            }
        }

        // ------------------------------------------------------------ menu
        ToolStripMenuItem Item(string text, bool check, EventHandler click)
        {
            ToolStripMenuItem it = new ToolStripMenuItem(text);
            it.Checked = check;
            if (click != null) it.Click += click;
            return it;
        }

        void Changed() { settings.Save(); Render(); UpdateTray(); }

        void BuildMenu()
        {
            menu.Items.Clear();

            if (snapshot != null)
            {
                int ago = (int)(DateTime.UtcNow - snapshot.FetchedUtc).TotalMinutes;
                ToolStripMenuItem upd = new ToolStripMenuItem("Updated " + (ago < 1 ? "just now" : ago + " min ago") + (lastError != null ? "  -  " + lastError : ""));
                upd.Enabled = false;
                menu.Items.Add(upd);
            }
            else
            {
                ToolStripMenuItem info = new ToolStripMenuItem(lastError ?? "Loading usage...");
                info.Enabled = false;
                menu.Items.Add(info);
            }
            ToolStripMenuItem refresh = Item("Refresh now", false, delegate { RefreshNow(true); });
            refresh.Enabled = !RateLimited;
            menu.Items.Add(refresh);
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add(Item("Lock position", settings.Locked, delegate { settings.Locked = !settings.Locked; Changed(); }));

            ToolStripMenuItem style = new ToolStripMenuItem("Style");
            style.DropDownItems.Add(Item("Island (labels + bars)", settings.Style == "Island", delegate { settings.Style = "Island"; Changed(); }));
            style.DropDownItems.Add(Item("Number only", settings.Style == "Number", delegate { settings.Style = "Number"; Changed(); }));
            style.DropDownItems.Add(new ToolStripSeparator());
            style.DropDownItems.Add(Item("Expand on hover (reset times)", settings.ExpandOnHover, delegate { settings.ExpandOnHover = !settings.ExpandOnHover; Changed(); }));
            menu.Items.Add(style);

            ToolStripMenuItem show = new ToolStripMenuItem("Show");
            show.DropDownItems.Add(Item("Session limit (5h)", settings.ShowSession, delegate { settings.ShowSession = !settings.ShowSession; Changed(); }));
            show.DropDownItems.Add(Item("Weekly limit (7d)", settings.ShowWeekly, delegate { settings.ShowWeekly = !settings.ShowWeekly; Changed(); }));
            show.DropDownItems.Add(Item("Model-specific weekly limits (when reported)", settings.ShowModels, delegate { settings.ShowModels = !settings.ShowModels; Changed(); }));
            show.DropDownItems.Add(new ToolStripSeparator());
            show.DropDownItems.Add(Item("Countdown labels (time until reset)", settings.CountdownLabels, delegate { settings.CountdownLabels = !settings.CountdownLabels; Changed(); }));
            menu.Items.Add(show);

            ToolStripMenuItem size = new ToolStripMenuItem("Size");
            foreach (string sz in new[] { "Small", "Medium", "Large" })
            {
                string v = sz;
                size.DropDownItems.Add(Item(sz, settings.Size == sz, delegate { settings.Size = v; Changed(); }));
            }
            menu.Items.Add(size);

            ToolStripMenuItem op = new ToolStripMenuItem("Opacity");
            foreach (int o in new[] { 100, 90, 75, 60, 40 })
            {
                int v = o;
                op.DropDownItems.Add(Item(o + "%", settings.Opacity == o, delegate { settings.Opacity = v; Changed(); }));
            }
            menu.Items.Add(op);

            ToolStripMenuItem every = new ToolStripMenuItem("Refresh every");
            foreach (int sec in new[] { 120, 300, 600, 900 })
            {
                int v = sec;
                every.DropDownItems.Add(Item((sec / 60) + " min", settings.RefreshSeconds == sec, delegate
                {
                    settings.RefreshSeconds = v;
                    refreshTimer.Interval = v * 1000;
                    Changed();
                }));
            }
            menu.Items.Add(every);

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Item("Click-through (use tray icon for menu)", settings.ClickThrough, delegate
            {
                settings.ClickThrough = !settings.ClickThrough;
                ApplyClickThrough();
                Changed();
            }));
            menu.Items.Add(Item("Start with Windows", IsAutostart(), delegate { SetAutostart(!IsAutostart()); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Item("Exit", false, delegate { Close(); }));
        }

        static bool IsAutostart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(AppName) != null;
            }
            catch { return false; }
        }

        static void SetAutostart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(AppName, false);
                }
            }
            catch { }
        }
    }
}
