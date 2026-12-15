// Claude Usage Island - a tiny always-on-top overlay showing your Claude usage limits.
// Reads the Claude Code login from ~/.claude/.credentials.json (read-only) and polls
// https://api.anthropic.com/api/oauth/usage. Compiles with the csc.exe that ships with Windows (.NET 4.x, C# 5).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClaudeUsageIsland
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern IntPtr GetThreadDesktop(uint dwThreadId);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
        static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, uint nLength, out uint lpnLengthNeeded);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessage(string lpString);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        public static readonly uint WakeMessage = RegisterWindowMessage("ClaudeUsageIsland_Wake");

        static string SingleInstanceMutexName()
        {
            string desk = "Default";
            try
            {
                IntPtr hDesk = GetThreadDesktop(GetCurrentThreadId());
                if (hDesk != IntPtr.Zero)
                {
                    byte[] buf = new byte[256];
                    uint needed;
                    if (GetUserObjectInformationW(hDesk, 2 /*UOI_NAME*/, buf, (uint)buf.Length, out needed) && needed >= 2)
                    {
                        string raw = Encoding.Unicode.GetString(buf, 0, (int)Math.Min((uint)buf.Length, needed)).TrimEnd('\0');
                        if (!string.IsNullOrEmpty(raw))
                        {
                            StringBuilder sb = new StringBuilder(raw.Length);
                            for (int i = 0; i < raw.Length; i++)
                            {
                                char ch = raw[i];
                                bool ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-';
                                sb.Append(ok ? ch : '_');
                            }
                            if (sb.Length > 0) desk = sb.ToString();
                        }
                    }
                }
            }
            catch { }
            return "ClaudeUsageIsland_SingleInstance_" + desk;
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args != null && args.Length >= 2 && args[0] == "--smoke-test")
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
                return RunSmokeTest(args[1]);
            }
            if (args != null && args.Length >= 2 && args[0] == "--unit-test")
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
                return RunUnitTests(args[1]);
            }

            bool created;
            Mutex mutex = new Mutex(true, SingleInstanceMutexName(), out created);
            if (!created)
            {
                if (WakeMessage != 0)
                    PostMessage((IntPtr)0xFFFF /*HWND_BROADCAST*/, WakeMessage, IntPtr.Zero, IntPtr.Zero);
                return 0;
            }
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            ServicePointManager.DefaultConnectionLimit = 8;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new IslandForm());
            GC.KeepAlive(mutex);
            return 0;
        }

        static int RunSmokeTest(string outPath)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                string ua = UsageClient.ResolveUserAgent();
                sb.AppendLine("UserAgent=" + ua);
                FetchOutcome outcome = UsageClient.Fetch(1, null, false, delegate { return false; }, delegate { });
                sb.AppendLine("Success=" + outcome.Success);
                sb.AppendLine("StatusCode=" + outcome.StatusCode);
                sb.AppendLine("ErrorKind=" + outcome.ErrorKind);
                sb.AppendLine("TokenRefreshed=" + outcome.TokenRefreshed);
                if (outcome.Snapshot != null)
                {
                    sb.AppendLine("FetchedUtc=" + outcome.Snapshot.FetchedUtc.ToString("o", CultureInfo.InvariantCulture));
                    foreach (UsageWindow w in outcome.Snapshot.Windows)
                    {
                        string reset = w.ResetsUtc.HasValue ? w.ResetsUtc.Value.ToString("o", CultureInfo.InvariantCulture) : "none";
                        sb.AppendLine("Window:" + w.Key + "=" + w.Percent.ToString("0.##", CultureInfo.InvariantCulture) + "% resets=" + reset);
                    }
                }
                Settings.AtomicWriteText(outPath, sb.ToString());
                return outcome.Success ? 0 : 1;
            }
            catch (Exception ex)
            {
                sb.AppendLine("Exception=" + ex.GetType().Name + ": " + ex.Message);
                try { Settings.AtomicWriteText(outPath, sb.ToString()); } catch { }
                return 1;
            }
        }

        static int RunUnitTests(string outPath)
        {
            List<string> results = new List<string>();
            int failed = 0;
            Action<string, bool, string> assert = delegate(string name, bool cond, string detail)
            {
                if (cond) results.Add("PASS: " + name);
                else { failed++; results.Add("FAIL: " + name + " (" + detail + ")"); }
            };

            try
            {
                DateTime now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

                // 1. 429 backoff progression: 5m -> 10m -> 15m (capped at 15m, never 15s)
                UsageState s1 = new UsageState(ProviderProfile.Claude);
                s1.InFlightGeneration = 1;
                FetchOutcome o429 = new FetchOutcome { Generation = 1, ErrorKind = UsageErrorKind.RateLimited };
                UsageStateMachine.OnFetchCompleted(s1, now, 300, o429);
                double w1 = (s1.RetryAfterUtc.Value - now).TotalSeconds;
                assert("429_backoff_1_5m", Math.Abs(w1 - 300.0) < 1.0, "got=" + w1);

                s1.InFlightGeneration = 2;
                o429.Generation = 2;
                UsageStateMachine.OnFetchCompleted(s1, now, 300, o429);
                double w2 = (s1.RetryAfterUtc.Value - now).TotalSeconds;
                assert("429_backoff_2_10m", Math.Abs(w2 - 600.0) < 1.0, "got=" + w2);

                s1.InFlightGeneration = 3;
                o429.Generation = 3;
                UsageStateMachine.OnFetchCompleted(s1, now, 300, o429);
                double w3 = (s1.RetryAfterUtc.Value - now).TotalSeconds;
                assert("429_backoff_3_15m", Math.Abs(w3 - 900.0) < 1.0, "got=" + w3);

                s1.InFlightGeneration = 4;
                o429.Generation = 4;
                UsageStateMachine.OnFetchCompleted(s1, now, 300, o429);
                double w4 = (s1.RetryAfterUtc.Value - now).TotalSeconds;
                assert("429_backoff_4_cap_15m", Math.Abs(w4 - 900.0) < 1.0, "got=" + w4);

                // 2. Honest "Rate limited" badge logic
                assert("429_no_snapshot_not_rate_limited_badge", s1.ErrorBadge != "Rate limited", "badge=" + s1.ErrorBadge);

                UsageState s2 = new UsageState(ProviderProfile.Claude);
                s2.Snapshot = new UsageSnapshot { FetchedUtc = now.AddMinutes(-2) };
                s2.Snapshot.Windows.Add(new UsageWindow { Key = "five_hour", Short = "5h", Long = "Session (5h)", Percent = 42.0, ResetsUtc = now.AddHours(3) });
                s2.Snapshot.Windows.Add(new UsageWindow { Key = "seven_day", Short = "7d", Long = "Weekly", Percent = 18.0, ResetsUtc = now.AddDays(4) });
                s2.InFlightGeneration = 1;
                UsageStateMachine.OnFetchCompleted(s2, now, 300, new FetchOutcome { Generation = 1, ErrorKind = UsageErrorKind.RateLimited });
                assert("429_cached_under_100_no_badge", s2.ErrorBadge == null, "badge=" + s2.ErrorBadge);
                assert("429_cached_under_100_tooltip", s2.ErrorMessage != null && s2.ErrorMessage.IndexOf("Cached usage", StringComparison.OrdinalIgnoreCase) >= 0, "msg=" + s2.ErrorMessage);
                assert("429_cached_under_100_keeps_snapshot", s2.Snapshot != null && s2.Snapshot.Windows.Count == 2, "snap lost");

                UsageState s3 = new UsageState(ProviderProfile.Claude);
                s3.Snapshot = new UsageSnapshot { FetchedUtc = now.AddMinutes(-2) };
                s3.Snapshot.Windows.Add(new UsageWindow { Key = "five_hour", Short = "5h", Long = "Session (5h)", Percent = 100.0, ResetsUtc = now.AddHours(2) });
                s3.InFlightGeneration = 1;
                UsageStateMachine.OnFetchCompleted(s3, now, 300, new FetchOutcome { Generation = 1, ErrorKind = UsageErrorKind.RateLimited });
                assert("429_exhausted_shows_rate_limited_badge", s3.ErrorBadge == "Rate limited", "badge=" + s3.ErrorBadge);

                // 3. Idle 12m poll + activity-aware 120s debounce
                UsageState s4 = new UsageState(ProviderProfile.Claude);
                s4.InFlightGeneration = 1;
                s4.LastRequestUtc = now;
                UsageSnapshot okSnap = new UsageSnapshot { FetchedUtc = now };
                okSnap.Windows.Add(new UsageWindow { Key = "five_hour", Short = "5h", Long = "Session (5h)", Percent = 10.0, ResetsUtc = now.AddHours(4) });
                StateEffects fxOk = UsageStateMachine.OnFetchCompleted(s4, now, 60, new FetchOutcome { Generation = 1, Success = true, Snapshot = okSnap });
                double idleSec = (fxOk.SchedulePollAtUtc.Value - now).TotalSeconds;
                assert("claude_idle_poll_at_least_12m", idleSec >= 720.0, "got=" + idleSec);

                StateEffects fxActEarly = UsageStateMachine.OnClaudeActivity(s4, now.AddSeconds(30));
                assert("activity_early_no_immediate_fetch", !fxActEarly.StartFetch, "started too early");
                assert("activity_early_schedules_at_120s", fxActEarly.SchedulePollAtUtc.HasValue && Math.Abs((fxActEarly.SchedulePollAtUtc.Value - now.AddSeconds(120)).TotalSeconds) < 1.0, "sched=" + fxActEarly.SchedulePollAtUtc);

                StateEffects fxActReady = UsageStateMachine.OnClaudeActivity(s4, now.AddSeconds(125));
                assert("activity_after_120s_fetches", fxActReady.StartFetch, "did not start fetch");

                // 4. Manual refresh works during cooldown
                StateEffects fxMan = UsageStateMachine.OnManualRefresh(s2, now.AddSeconds(30));
                assert("manual_refresh_allowed_in_cooldown", fxMan.StartFetch, "manual refresh blocked");

                // 5. User-Agent format
                string ua = UsageClient.ResolveUserAgent();
                assert("user_agent_claude_code", ua != null && ua.StartsWith("claude-code/", StringComparison.Ordinal), "ua=" + ua);

                // 6. Single-flight #54443 adoption guard (temp dir, zero real credentials touched)
                string tmpDir = Path.Combine(Path.GetTempPath(), "cui_test_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmpDir);
                string prevCfg = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                try
                {
                    Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", tmpDir);
                    string credPath = Path.Combine(tmpDir, ".credentials.json");
                    string sampleJson = "{\"otherRoot\":123,\"claudeAiOauth\":{\"accessToken\":\"tok_new_from_other_proc\",\"refreshToken\":\"rt_keep_me\",\"expiresAt\":4102444800000,\"scopes\":[\"user:profile\"],\"subscriptionType\":\"team\",\"rateLimitTier\":\"tier4\"}}";
                    Settings.AtomicWriteText(credPath, sampleJson);

                    string nt, nfp;
                    DateTime? nexp, nmtime;
                    bool rotatedByRemote;
                    bool adopted = UsageClient.TrySingleFlightRefresh("tok_old_failed", delegate { return false; }, delegate { }, out nt, out nexp, out nfp, out nmtime, out rotatedByRemote);
                    assert("single_flight_adopts_on_disk_token", adopted && nt == "tok_new_from_other_proc" && !rotatedByRemote, "adopted=" + adopted + " remote=" + rotatedByRemote);

                    // Verify credentials JSON preservation helper (missing refresh_token in response keeps existing refreshToken)
                    Dictionary<string, object> respNoRt = new Dictionary<string, object>();
                    respNoRt["access_token"] = "tok_fresh_2";
                    respNoRt["expires_in"] = 7200;
                    bool merged = UsageClient.ApplyTokenResponseToDisk(credPath, respNoRt, out nt, out nexp, out nfp, out nmtime);
                    string afterText = File.ReadAllText(credPath, Encoding.UTF8);
                    assert("atomic_merge_preserves_refresh_token", merged && afterText.Contains("rt_keep_me") && afterText.Contains("tok_fresh_2"), "merge failed");
                    assert("atomic_merge_preserves_sibling_keys", afterText.Contains("otherRoot") && afterText.Contains("subscriptionType") && afterText.Contains("rateLimitTier"), "keys lost");
                }
                finally
                {
                    Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", prevCfg);
                    try { Directory.Delete(tmpDir, true); } catch { }
                }
            }
            catch (Exception ex)
            {
                failed++;
                results.Add("EXCEPTION: " + ex.GetType().Name + ": " + ex.Message);
            }

            results.Add("SUMMARY: failed=" + failed);
            Settings.AtomicWriteText(outPath, string.Join(Environment.NewLine, results.ToArray()));
            return failed == 0 ? 0 : 1;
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
        public int SizePercent = 100;          // 50..200 (%)
        public bool ShowSession = true, ShowWeekly = true, ShowModels = true, ShowAgyModels = false;
        public bool ShowClaude = true;
        public bool? ShowAntigravity = null;
        public bool ShowSystem = true;
        public bool ShowCpu = true, ShowRam = true, ShowSystemGraphs = true;
        public string TopProvider = "Claude";  // Claude | Antigravity | System
        public const int MinRefreshSeconds = 15;
        public int Opacity = 95;
        public int RefreshSeconds = 720;
        public bool ClickThrough = false;
        public bool ExpandOnHover = false;
        public bool CountdownLabels = false;
        public bool HideWhenLimitReached = false;
        public bool StartWithWindows = true;
        public bool HasStartWithWindows = false;
        public bool AutostartConfigured = false;

        public bool EffectiveShowAntigravity()
        {
            return ShowAntigravity.HasValue ? ShowAntigravity.Value : AgyClient.ResolveBinary() != null;
        }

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
                        case "Size":
                            if (int.TryParse(v, out n)) s.SizePercent = Math.Max(50, Math.Min(200, n));
                            else if (v == "Small") s.SizePercent = 85;
                            else if (v == "Large") s.SizePercent = 130;
                            else s.SizePercent = 100;
                            break;
                        case "ShowSession": if (bool.TryParse(v, out b)) s.ShowSession = b; break;
                        case "ShowWeekly": if (bool.TryParse(v, out b)) s.ShowWeekly = b; break;
                        case "ShowModels": if (bool.TryParse(v, out b)) s.ShowModels = b; break;
                        case "ShowAgyModels": if (bool.TryParse(v, out b)) s.ShowAgyModels = b; break;
                        case "ShowClaude": if (bool.TryParse(v, out b)) s.ShowClaude = b; break;
                        case "ShowAntigravity": if (bool.TryParse(v, out b)) s.ShowAntigravity = b; break;
                        case "ShowSystem": if (bool.TryParse(v, out b)) s.ShowSystem = b; break;
                        case "ShowCpu": if (bool.TryParse(v, out b)) s.ShowCpu = b; break;
                        case "ShowRam": if (bool.TryParse(v, out b)) s.ShowRam = b; break;
                        case "ShowSystemGraphs": if (bool.TryParse(v, out b)) s.ShowSystemGraphs = b; break;
                        case "TopProvider": s.TopProvider = (v == "Antigravity" || v == "System") ? v : "Claude"; break;
                        case "Opacity": if (int.TryParse(v, out n)) s.Opacity = Math.Max(20, Math.Min(100, n)); break;
                        case "RefreshSeconds": if (int.TryParse(v, out n)) s.RefreshSeconds = Math.Max(MinRefreshSeconds, n); break;
                        case "ClickThrough": if (bool.TryParse(v, out b)) s.ClickThrough = b; break;
                        case "ExpandOnHover": if (bool.TryParse(v, out b)) s.ExpandOnHover = b; break;
                        case "CountdownLabels": if (bool.TryParse(v, out b)) s.CountdownLabels = b; break;
                        case "HideWhenLimitReached": if (bool.TryParse(v, out b)) s.HideWhenLimitReached = b; break;
                        case "StartWithWindows": if (bool.TryParse(v, out b)) { s.StartWithWindows = b; s.HasStartWithWindows = true; } break;
                        case "AutostartConfigured": if (bool.TryParse(v, out b)) s.AutostartConfigured = b; break;
                    }
                }
            }
            catch { }
            return s;
        }

        internal static void AtomicWriteText(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tmp, path, null, true);
                    return;
                }
                catch { }
            }
            try
            {
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch
            {
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch { }
            }
        }

        public void Save()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                if (HasPosition)
                {
                    sb.AppendLine("PosX=" + PosX);
                    sb.AppendLine("PosY=" + PosY);
                }
                sb.AppendLine("Locked=" + Locked);
                sb.AppendLine("Style=" + Style);
                sb.AppendLine("Size=" + SizePercent);
                sb.AppendLine("ShowSession=" + ShowSession);
                sb.AppendLine("ShowWeekly=" + ShowWeekly);
                sb.AppendLine("ShowModels=" + ShowModels);
                sb.AppendLine("ShowAgyModels=" + ShowAgyModels);
                sb.AppendLine("ShowClaude=" + ShowClaude);
                if (ShowAntigravity.HasValue) sb.AppendLine("ShowAntigravity=" + ShowAntigravity.Value);
                sb.AppendLine("ShowSystem=" + ShowSystem);
                sb.AppendLine("ShowCpu=" + ShowCpu);
                sb.AppendLine("ShowRam=" + ShowRam);
                sb.AppendLine("ShowSystemGraphs=" + ShowSystemGraphs);
                sb.AppendLine("TopProvider=" + TopProvider);
                sb.AppendLine("Opacity=" + Opacity);
                sb.AppendLine("RefreshSeconds=" + RefreshSeconds);
                sb.AppendLine("ClickThrough=" + ClickThrough);
                sb.AppendLine("ExpandOnHover=" + ExpandOnHover);
                sb.AppendLine("CountdownLabels=" + CountdownLabels);
                sb.AppendLine("HideWhenLimitReached=" + HideWhenLimitReached);
                sb.AppendLine("StartWithWindows=" + StartWithWindows);
                sb.AppendLine("AutostartConfigured=" + AutostartConfigured);
                AtomicWriteText(FilePath, sb.ToString());
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ usage API
    enum ProviderId { Claude, Antigravity, System }

    class ProviderProfile
    {
        public readonly ProviderId Id;
        public readonly string Name;
        public readonly bool UsesCredWatcher;
        public readonly string LoadingMessage;
        public readonly string MissingAuthMessage;
        public readonly string ExpiredAuthMessage;
        public readonly string MissingBinaryMessage;
        public readonly string MissingBinaryBadge;

        public ProviderProfile(ProviderId id, string name, bool usesCredWatcher,
            string loadingMsg, string missingAuthMsg, string expiredAuthMsg,
            string missingBinMsg, string missingBinBadge)
        {
            Id = id;
            Name = name;
            UsesCredWatcher = usesCredWatcher;
            LoadingMessage = loadingMsg;
            MissingAuthMessage = missingAuthMsg;
            ExpiredAuthMessage = expiredAuthMsg;
            MissingBinaryMessage = missingBinMsg;
            MissingBinaryBadge = missingBinBadge;
        }

        public static readonly ProviderProfile Claude = new ProviderProfile(
            ProviderId.Claude, "Claude", true,
            "Claude usage...", "Sign in to Claude Code first", "Login expired - open Claude Code",
            null, null);

        public static readonly ProviderProfile Antigravity = new ProviderProfile(
            ProviderId.Antigravity, "Antigravity", false,
            "Antigravity usage...", "Sign in to Antigravity (agy)", "agy login expired",
            "agy CLI not found", "No agy");

        public static readonly ProviderProfile System = new ProviderProfile(
            ProviderId.System, "System", false,
            "System metrics...", "", "",
            null, null);
    }

    class UsageWindow
    {
        public string Key, Short, Long, Detail;
        public double Percent;
        public DateTime? ResetsUtc;
        public double[] History;
    }

    class UsageSnapshot
    {
        public List<UsageWindow> Windows = new List<UsageWindow>();
        public DateTime FetchedUtc;
    }

    // Last good numbers, so the pill has something to show after a reboot while the login is still expired.
    // Holds only percentages and reset times, never the token.
    static class SnapshotCache
    {
        static string FilePathFor(ProviderId provider)
        {
            string name = provider == ProviderId.Antigravity ? "last-usage-agy.txt" : "last-usage.txt";
            return Path.Combine(Settings.Dir, name);
        }

        static string SanitizeField(string s)
        {
            return (s ?? "").Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
        }

        public static void Save(ProviderId provider, UsageSnapshot snap)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Fetched=" + snap.FetchedUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                foreach (UsageWindow w in snap.Windows)
                {
                    sb.AppendLine(string.Join("|", new string[] {
                        SanitizeField(w.Key), SanitizeField(w.Short), SanitizeField(w.Long),
                        w.Percent.ToString("R", CultureInfo.InvariantCulture),
                        w.ResetsUtc.HasValue ? w.ResetsUtc.Value.Ticks.ToString(CultureInfo.InvariantCulture) : "" }));
                }
                Settings.AtomicWriteText(FilePathFor(provider), sb.ToString());
            }
            catch { }
        }

        public static UsageSnapshot Load(ProviderId provider)
        {
            try
            {
                string path = FilePathFor(provider);
                if (!File.Exists(path)) return null;
                UsageSnapshot snap = new UsageSnapshot();
                long ticks;
                foreach (string line in File.ReadAllLines(path))
                {
                    if (line.StartsWith("Fetched="))
                    {
                        if (long.TryParse(line.Substring(8), NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                            snap.FetchedUtc = new DateTime(ticks, DateTimeKind.Utc);
                        continue;
                    }
                    string[] p = line.Split('|');
                    if (p.Length != 5) continue;
                    UsageWindow w = new UsageWindow();
                    w.Key = p[0]; w.Short = p[1]; w.Long = p[2];
                    if (provider == ProviderId.Antigravity && w.Key != null && w.Key.StartsWith("agy_model_", StringComparison.Ordinal))
                    {
                        // Legacy cache from before extra Antigravity groups stacked downward.
                        if (w.Key.EndsWith("-5h", StringComparison.OrdinalIgnoreCase) || (w.Short != null && w.Short.EndsWith(" 5h", StringComparison.OrdinalIgnoreCase)))
                        {
                            w.Key = "agy_extra_1:five_hour"; w.Short = "5h"; w.Long = "Session (5h)";
                        }
                        else if (w.Key.EndsWith("-weekly", StringComparison.OrdinalIgnoreCase) || (w.Short != null && w.Short.EndsWith(" 7d", StringComparison.OrdinalIgnoreCase)))
                        {
                            w.Key = "agy_extra_1:seven_day"; w.Short = "7d"; w.Long = "Weekly";
                        }
                        else
                        {
                            w.Key = "agy_extra_1:other_" + w.Key.Substring("agy_model_".Length);
                        }
                    }
                    if (!double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out w.Percent)) continue;
                    if (long.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                        w.ResetsUtc = new DateTime(ticks, DateTimeKind.Utc);
                    snap.Windows.Add(w);
                }
                return snap.Windows.Count > 0 && snap.FetchedUtc != DateTime.MinValue ? snap : null;
            }
            catch { return null; }
        }
    }

    // ------------------------------------------------------------------ state machine
    enum UsagePhase
    {
        Loading,
        Healthy,
        StaleBackoff,
        RateLimited,
        AuthExpired,
        Unauthenticated
    }

    enum UsageErrorKind
    {
        None,
        MissingCredentials,
        CredentialBusy,
        KeychainLocked,
        AuthExpired,
        RateLimited,
        ServerError,
        Offline,
        ParseError,
        EmptyWindows,
        BinaryNotFound,
        TimedOut,
        CliError
    }

    class FetchOutcome
    {
        public long Generation;
        public bool Cancelled;
        public bool Success;
        public UsageSnapshot Snapshot;
        public UsageErrorKind ErrorKind;
        public int StatusCode;
        public string ErrorDetail;
        public DateTime? RetryAfterUtc;
        public string CredFingerprint;
        public DateTime? CredMtimeUtc;
        public bool TokenRefreshed;
    }

    class UsageState
    {
        public readonly ProviderProfile Profile;
        public UsagePhase Phase = UsagePhase.Loading;
        public UsageSnapshot Snapshot;
        public UsageErrorKind ErrorKind = UsageErrorKind.None;
        public string ErrorMessage;
        public string ErrorBadge;
        public int ConsecutiveFailures;
        public int RateLimitStreak;
        public long NextGeneration;
        public long InFlightGeneration;
        public DateTime? NextFetchUtc;
        public DateTime? RetryAfterUtc;
        public DateTime? LastRequestUtc;
        public DateTime? LastSuccessUtc;
        public string LastCredFingerprint;
        public DateTime? LastCredMtimeUtc;
        public bool ShuttingDown;

        public UsageState(ProviderProfile profile)
        {
            Profile = profile;
        }

        public bool IsFetching { get { return InFlightGeneration != 0; } }

        public bool IsRateLimited(DateTime nowUtc)
        {
            return Phase == UsagePhase.RateLimited && RetryAfterUtc.HasValue && nowUtc < RetryAfterUtc.Value;
        }
    }

    class StateEffects
    {
        public bool CancelInFlight;
        public long CancelGeneration;
        public bool StartFetch;
        public long FetchGeneration;
        public string LocalOnlyFingerprint;
        public bool SkipExpiryCheck;
        public bool StopPollTimer;
        public DateTime? SchedulePollAtUtc;
        public bool StartCredWatch;
        public bool StopAllTimers;
        public bool StopCredWatch;
        public bool RenderUi;
        public bool KeepOnTop;
    }

    static class UsageStateMachine
    {
        const int AuthSafetyPollSeconds = 300;
        const int ManualDebounceSeconds = 10;
        public const int ClaudeIdlePollSeconds = 720;
        public const int ClaudeActivityMinGapSeconds = 120;
        static readonly Random Rng = new Random();

        static int EffectivePollSeconds(UsageState s, int refreshSeconds)
        {
            if (s != null && s.Profile.Id == ProviderId.Claude)
                return Math.Max(ClaudeIdlePollSeconds, refreshSeconds);
            return Math.Max(Settings.MinRefreshSeconds, refreshSeconds);
        }

        public static bool IsQuotaExhausted(UsageSnapshot snap, DateTime nowUtc)
        {
            if (snap == null || snap.Windows == null) return false;
            for (int i = 0; i < snap.Windows.Count; i++)
            {
                UsageWindow w = snap.Windows[i];
                if (w == null) continue;
                if (w.ResetsUtc.HasValue && w.ResetsUtc.Value <= nowUtc) continue;
                bool isPrimary = w.Key == "five_hour" || w.Key == "seven_day"
                    || (w.Key != null && (w.Key.EndsWith(":five_hour", StringComparison.Ordinal) || w.Key.EndsWith(":seven_day", StringComparison.Ordinal)));
                if (isPrimary && w.Percent >= 100.0) return true;
            }
            return false;
        }

        static void BeginFetch(UsageState s, StateEffects fx, DateTime nowUtc, string localOnlyFp, bool skipExpiryCheck, bool countAsRequest)
        {
            if (s.InFlightGeneration != 0)
            {
                fx.CancelInFlight = true;
                fx.CancelGeneration = s.InFlightGeneration;
            }
            s.NextGeneration++;
            s.InFlightGeneration = s.NextGeneration;
            s.NextFetchUtc = null;
            if (countAsRequest) s.LastRequestUtc = nowUtc;
            fx.StopPollTimer = true;
            fx.StartFetch = true;
            fx.FetchGeneration = s.InFlightGeneration;
            fx.LocalOnlyFingerprint = localOnlyFp;
            fx.SkipExpiryCheck = skipExpiryCheck;
        }

        static double NextTransientBackoffSeconds(int failures, int refreshSeconds)
        {
            int shift = Math.Min(Math.Max(0, failures - 1), 4);
            double baseSec = Math.Min(Math.Max(refreshSeconds, 30) * (double)(1 << shift), 1800.0);
            double jitter = 0.85 + Rng.NextDouble() * 0.30;
            return Math.Max(30.0, baseSec * jitter);
        }

        static double NextRateLimitWaitSeconds(int failures, DateTime? retryAfterUtc, DateTime nowUtc, out DateTime floorUtc)
        {
            double baseWait;
            if (retryAfterUtc.HasValue)
            {
                double raw = (retryAfterUtc.Value - nowUtc).TotalSeconds;
                if (raw > 0) baseWait = Math.Max(60.0, Math.Min(3600.0, raw));
                else baseWait = Math.Min(900.0, 300.0 * Math.Max(1, failures));
            }
            else
            {
                baseWait = Math.Min(900.0, 300.0 * Math.Max(1, failures));
            }
            floorUtc = nowUtc.AddSeconds(baseWait);
            double jitter = 1.0 + Rng.NextDouble() * 4.0;
            return baseWait + jitter;
        }

        public static string FormatRetryAt(DateTime utc)
        {
            return utc.ToLocalTime().ToString("h:mm tt", CultureInfo.CurrentCulture);
        }

        public static StateEffects OnAppLaunched(UsageState s, DateTime nowUtc)
        {
            StateEffects fx = new StateEffects();
            s.ShuttingDown = false;
            if (s.Profile.UsesCredWatcher) fx.StartCredWatch = true;
            if (s.IsRateLimited(nowUtc))
            {
                fx.SchedulePollAtUtc = s.NextFetchUtc ?? s.RetryAfterUtc.Value;
                fx.RenderUi = true;
                return fx;
            }
            s.Phase = UsagePhase.Loading;
            BeginFetch(s, fx, nowUtc, null, false, true);
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnProviderDisabled(UsageState s)
        {
            StateEffects fx = new StateEffects();
            if (s.InFlightGeneration != 0)
            {
                fx.CancelInFlight = true;
                fx.CancelGeneration = s.InFlightGeneration;
                s.InFlightGeneration = 0;
            }
            s.NextFetchUtc = null;
            fx.StopPollTimer = true;
            if (s.Profile.UsesCredWatcher) fx.StopCredWatch = true;
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnPollTimerFired(UsageState s, DateTime nowUtc)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown || s.IsFetching) return fx;
            if (s.IsRateLimited(nowUtc))
            {
                fx.SchedulePollAtUtc = s.NextFetchUtc ?? s.RetryAfterUtc.Value;
                return fx;
            }
            bool authPaused = s.Phase == UsagePhase.AuthExpired || s.Phase == UsagePhase.Unauthenticated;
            string localOnlyFp = (authPaused && s.Profile.UsesCredWatcher) ? s.LastCredFingerprint : null;
            if (authPaused && s.Profile.UsesCredWatcher) fx.StartCredWatch = true;
            BeginFetch(s, fx, nowUtc, localOnlyFp, false, !authPaused);
            if (!authPaused) fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnManualRefresh(UsageState s, DateTime nowUtc)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown) return fx;
            if (s.LastRequestUtc.HasValue && (nowUtc - s.LastRequestUtc.Value).TotalSeconds < ManualDebounceSeconds) return fx;
            if (s.Snapshot == null)
            {
                s.Phase = UsagePhase.Loading;
                s.ErrorKind = UsageErrorKind.None;
                s.ErrorMessage = null;
                s.ErrorBadge = null;
            }
            BeginFetch(s, fx, nowUtc, null, true, true);
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnClaudeActivity(UsageState s, DateTime nowUtc)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown || s.IsFetching || s.IsRateLimited(nowUtc)) return fx;
            if (s.Phase == UsagePhase.AuthExpired || s.Phase == UsagePhase.Unauthenticated) return fx;
            if (s.LastRequestUtc.HasValue)
            {
                double elapsed = (nowUtc - s.LastRequestUtc.Value).TotalSeconds;
                if (elapsed < ClaudeActivityMinGapSeconds)
                {
                    DateTime earliest = s.LastRequestUtc.Value.AddSeconds(ClaudeActivityMinGapSeconds);
                    if (!s.NextFetchUtc.HasValue || earliest < s.NextFetchUtc.Value)
                    {
                        s.NextFetchUtc = earliest;
                        fx.SchedulePollAtUtc = earliest;
                    }
                    return fx;
                }
            }
            BeginFetch(s, fx, nowUtc, null, false, true);
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnRefreshIntervalChanged(UsageState s, DateTime nowUtc, int newRefreshSeconds)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown) return fx;
            int sec = EffectivePollSeconds(s, newRefreshSeconds);
            if (s.Phase == UsagePhase.Healthy && !s.IsFetching)
            {
                DateTime anchor = s.LastSuccessUtc.HasValue ? s.LastSuccessUtc.Value : nowUtc;
                DateTime target = anchor.AddSeconds(sec);
                if (target <= nowUtc)
                {
                    BeginFetch(s, fx, nowUtc, null, false, true);
                }
                else
                {
                    s.NextFetchUtc = target;
                    fx.SchedulePollAtUtc = target;
                }
            }
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnSystemWake(UsageState s, DateTime nowUtc, int refreshSeconds)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown) return fx;
            if (s.IsRateLimited(nowUtc))
            {
                fx.SchedulePollAtUtc = s.NextFetchUtc ?? s.RetryAfterUtc.Value;
                fx.RenderUi = true;
                return fx;
            }
            if (s.Phase == UsagePhase.AuthExpired || s.Phase == UsagePhase.Unauthenticated)
            {
                if (s.Profile.UsesCredWatcher) fx.StartCredWatch = true;
                BeginFetch(s, fx, nowUtc, null, false, false);
                fx.RenderUi = true;
                return fx;
            }
            if (s.IsFetching)
            {
                BeginFetch(s, fx, nowUtc, null, false, true);
                fx.RenderUi = true;
                return fx;
            }
            int sec = EffectivePollSeconds(s, refreshSeconds);
            if (!s.LastSuccessUtc.HasValue || (nowUtc - s.LastSuccessUtc.Value).TotalSeconds >= sec)
            {
                BeginFetch(s, fx, nowUtc, null, false, true);
            }
            else
            {
                DateTime target = s.LastSuccessUtc.Value.AddSeconds(sec);
                s.NextFetchUtc = target;
                fx.SchedulePollAtUtc = target;
            }
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnCredentialsChanged(UsageState s, DateTime nowUtc)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown || s.IsRateLimited(nowUtc)) return fx;
            if (s.Snapshot == null)
            {
                s.Phase = UsagePhase.Loading;
                s.ErrorKind = UsageErrorKind.None;
                s.ErrorMessage = null;
                s.ErrorBadge = null;
            }
            s.ConsecutiveFailures = 0;
            s.RetryAfterUtc = null;
            BeginFetch(s, fx, nowUtc, null, false, true);
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnFetchCompleted(UsageState s, DateTime nowUtc, int refreshSeconds, FetchOutcome outcome)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown || outcome == null || outcome.Generation != s.InFlightGeneration) return fx;
            s.InFlightGeneration = 0;

            if (outcome.Cancelled)
            {
                fx.RenderUi = true;
                return fx;
            }

            if (outcome.Success && outcome.Snapshot != null)
            {
                s.Phase = UsagePhase.Healthy;
                s.Snapshot = outcome.Snapshot;
                s.ErrorKind = UsageErrorKind.None;
                s.ErrorMessage = null;
                s.ErrorBadge = null;
                s.ConsecutiveFailures = 0;
                s.RateLimitStreak = 0;
                s.RetryAfterUtc = null;
                s.LastSuccessUtc = nowUtc;
                s.LastCredFingerprint = outcome.CredFingerprint;
                s.LastCredMtimeUtc = outcome.CredMtimeUtc;
                DateTime next = nowUtc.AddSeconds(EffectivePollSeconds(s, refreshSeconds));
                s.NextFetchUtc = next;
                fx.SchedulePollAtUtc = next;
                fx.RenderUi = true;
                return fx;
            }

            if (outcome.ErrorKind == UsageErrorKind.MissingCredentials)
            {
                s.Phase = UsagePhase.Unauthenticated;
                s.Snapshot = null;
                s.ErrorKind = UsageErrorKind.MissingCredentials;
                s.ErrorMessage = s.Profile.MissingAuthMessage;
                s.ErrorBadge = "Sign in";
                s.ConsecutiveFailures = 0;
                s.RateLimitStreak = 0;
                s.RetryAfterUtc = null;
                s.LastCredFingerprint = null;
                s.LastCredMtimeUtc = null;
                DateTime next = nowUtc.AddSeconds(AuthSafetyPollSeconds);
                s.NextFetchUtc = next;
                fx.SchedulePollAtUtc = next;
                fx.RenderUi = true;
                return fx;
            }

            if (outcome.ErrorKind == UsageErrorKind.BinaryNotFound)
            {
                s.Phase = UsagePhase.Unauthenticated;
                s.Snapshot = null;
                s.ErrorKind = UsageErrorKind.BinaryNotFound;
                s.ErrorMessage = s.Profile.MissingBinaryMessage ?? (s.Profile.Name + " not found");
                s.ErrorBadge = s.Profile.MissingBinaryBadge ?? "Missing";
                s.ConsecutiveFailures = 0;
                s.RateLimitStreak = 0;
                s.RetryAfterUtc = null;
                s.LastCredFingerprint = null;
                s.LastCredMtimeUtc = null;
                DateTime next = nowUtc.AddSeconds(AuthSafetyPollSeconds);
                s.NextFetchUtc = next;
                fx.SchedulePollAtUtc = next;
                fx.RenderUi = true;
                return fx;
            }

            if (outcome.ErrorKind == UsageErrorKind.AuthExpired)
            {
                s.Phase = UsagePhase.AuthExpired;
                // Preserve last good snapshot per HANDOFF.md so the pill keeps showing numbers + "Login expired".
                s.ErrorKind = UsageErrorKind.AuthExpired;
                s.ErrorMessage = s.Profile.ExpiredAuthMessage;
                s.ErrorBadge = "Login expired";
                s.ConsecutiveFailures = 0;
                s.RetryAfterUtc = null;
                if (!string.IsNullOrEmpty(outcome.CredFingerprint)) s.LastCredFingerprint = outcome.CredFingerprint;
                if (outcome.CredMtimeUtc.HasValue) s.LastCredMtimeUtc = outcome.CredMtimeUtc;
                DateTime next = nowUtc.AddSeconds(AuthSafetyPollSeconds);
                s.NextFetchUtc = next;
                fx.SchedulePollAtUtc = next;
                fx.RenderUi = true;
                return fx;
            }

            if (outcome.ErrorKind == UsageErrorKind.RateLimited)
            {
                s.Phase = UsagePhase.RateLimited;
                s.RateLimitStreak++;
                s.ErrorKind = UsageErrorKind.RateLimited;
                DateTime floorUtc;
                double waitSec = NextRateLimitWaitSeconds(s.RateLimitStreak, outcome.RetryAfterUtc, nowUtc, out floorUtc);
                DateTime next = nowUtc.AddSeconds(waitSec);
                s.RetryAfterUtc = floorUtc;
                s.NextFetchUtc = next;
                if (IsQuotaExhausted(s.Snapshot, nowUtc))
                {
                    s.ErrorMessage = "Rate limited, retrying at " + FormatRetryAt(next);
                    s.ErrorBadge = "Rate limited";
                }
                else if (s.Snapshot != null)
                {
                    s.ErrorMessage = "Cached usage (stats endpoint cooldown, retrying at " + FormatRetryAt(next) + ")";
                    s.ErrorBadge = null;
                }
                else
                {
                    s.ErrorMessage = "Stats endpoint cooldown, retrying at " + FormatRetryAt(next);
                    s.ErrorBadge = "Cooldown";
                }
                fx.SchedulePollAtUtc = next;
                fx.RenderUi = true;
                return fx;
            }

            s.Phase = UsagePhase.StaleBackoff;
            s.ConsecutiveFailures++;
            s.ErrorKind = outcome.ErrorKind;
            s.RetryAfterUtc = null;
            switch (outcome.ErrorKind)
            {
                case UsageErrorKind.ServerError:
                    s.ErrorMessage = "Usage API error " + outcome.StatusCode;
                    s.ErrorBadge = "API " + outcome.StatusCode;
                    break;
                case UsageErrorKind.ParseError:
                    s.ErrorMessage = "Unexpected response";
                    s.ErrorBadge = "Bad data";
                    break;
                case UsageErrorKind.EmptyWindows:
                    s.ErrorMessage = "No limits reported";
                    s.ErrorBadge = "No limits";
                    break;
                case UsageErrorKind.CredentialBusy:
                    s.ErrorMessage = "Credentials busy, will retry";
                    s.ErrorBadge = "Auth busy";
                    break;
                case UsageErrorKind.KeychainLocked:
                    s.ErrorMessage = "Keychain locked";
                    s.ErrorBadge = "Keychain";
                    break;
                case UsageErrorKind.TimedOut:
                    s.ErrorMessage = s.Profile.Name + " timed out";
                    s.ErrorBadge = "Timeout";
                    break;
                case UsageErrorKind.CliError:
                    s.ErrorMessage = outcome.ErrorDetail ?? (s.Profile.Name + " error " + outcome.StatusCode);
                    s.ErrorBadge = "agy err";
                    break;
                default:
                    s.ErrorMessage = "Offline";
                    s.ErrorBadge = "Offline";
                    break;
            }
            DateTime backoffAt = nowUtc.AddSeconds(NextTransientBackoffSeconds(s.ConsecutiveFailures, refreshSeconds));
            s.NextFetchUtc = backoffAt;
            fx.SchedulePollAtUtc = backoffAt;
            fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnUiClockTick()
        {
            StateEffects fx = new StateEffects();
            fx.RenderUi = true;
            fx.KeepOnTop = true;
            return fx;
        }

        public static StateEffects OnShutdown(UsageState s)
        {
            StateEffects fx = new StateEffects();
            s.ShuttingDown = true;
            if (s.InFlightGeneration != 0)
            {
                fx.CancelInFlight = true;
                fx.CancelGeneration = s.InFlightGeneration;
                s.InFlightGeneration = 0;
            }
            s.NextFetchUtc = null;
            fx.StopAllTimers = true;
            if (s.Profile.UsesCredWatcher) fx.StopCredWatch = true;
            return fx;
        }
    }

    static class UsageClient
    {
        static readonly DateTime EpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const string OAuthClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
        const string FallbackUserAgent = "claude-code/2.1.332";
        const int ProactiveRefreshLeadSeconds = 300;
        const int RateLimitRefreshCooldownMinutes = 15;
        const int LockTimeoutMs = 5000;

        static readonly object uaLock = new object();
        static string cachedUserAgent;

        static readonly object refreshStateLock = new object();
        static DateTime? lastOAuthRefreshUtc;
        static bool lastOAuthRefreshLoaded;
        static DateTime? lastSelfWriteUtc;

        public static string ConfigDir()
        {
            string env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }

        // For testing against a local mock server; only localhost URLs are accepted so the token can't be sent elsewhere.
        static string ApiUrl()
        {
            string o = Environment.GetEnvironmentVariable("CLAUDE_USAGE_ISLAND_API_URL");
            if (!string.IsNullOrEmpty(o) && (o.StartsWith("http://127.0.0.1:") || o.StartsWith("http://localhost:"))) return o;
            return "https://api.anthropic.com/api/oauth/usage";
        }

        static string TokenUrl()
        {
            string o = Environment.GetEnvironmentVariable("CLAUDE_USAGE_ISLAND_TOKEN_URL");
            if (!string.IsNullOrEmpty(o) && (o.StartsWith("http://127.0.0.1:") || o.StartsWith("http://localhost:"))) return o;
            return "https://platform.claude.com/v1/oauth/token";
        }

        public static string ResolveUserAgent()
        {
            lock (uaLock)
            {
                if (!string.IsNullOrEmpty(cachedUserAgent)) return cachedUserAgent;
                string ua = FallbackUserAgent;
                try
                {
                    string claudeExe = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".local", "bin", "claude.exe");
                    if (File.Exists(claudeExe))
                    {
                        ProcessStartInfo psi = new ProcessStartInfo();
                        psi.FileName = claudeExe;
                        psi.Arguments = "--version";
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        psi.RedirectStandardOutput = true;
                        psi.RedirectStandardError = true;
                        using (Process p = Process.Start(psi))
                        {
                            if (p != null)
                            {
                                string output = p.StandardOutput.ReadToEnd();
                                if (!p.WaitForExit(2500))
                                {
                                    try { p.Kill(); } catch { }
                                }
                                if (!string.IsNullOrEmpty(output))
                                {
                                    Match m = Regex.Match(output, @"\b(\d+\.\d+\.\d+)\b");
                                    if (m.Success) ua = "claude-code/" + m.Groups[1].Value;
                                }
                            }
                        }
                    }
                }
                catch { }
                cachedUserAgent = ua;
                return cachedUserAgent;
            }
        }

        static string LastRefreshFilePath()
        {
            return Path.Combine(Settings.Dir, "last-oauth-refresh.txt");
        }

        static DateTime? GetLastOAuthRefreshUtc()
        {
            lock (refreshStateLock)
            {
                if (!lastOAuthRefreshLoaded)
                {
                    lastOAuthRefreshLoaded = true;
                    try
                    {
                        string path = LastRefreshFilePath();
                        if (File.Exists(path))
                        {
                            string s = File.ReadAllText(path, Encoding.UTF8).Trim();
                            long ticks;
                            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks) && ticks > 0)
                                lastOAuthRefreshUtc = new DateTime(ticks, DateTimeKind.Utc);
                        }
                    }
                    catch { }
                }
                return lastOAuthRefreshUtc;
            }
        }

        static void RecordOAuthRefreshUtc(DateTime utc)
        {
            lock (refreshStateLock)
            {
                lastOAuthRefreshLoaded = true;
                lastOAuthRefreshUtc = utc;
                try
                {
                    Settings.AtomicWriteText(LastRefreshFilePath(), utc.Ticks.ToString(CultureInfo.InvariantCulture));
                }
                catch { }
            }
        }

        static bool CanRefreshForRateLimit(DateTime nowUtc)
        {
            DateTime? last = GetLastOAuthRefreshUtc();
            return !last.HasValue || (nowUtc - last.Value).TotalMinutes >= RateLimitRefreshCooldownMinutes;
        }

        public static bool WasRecentSelfWrite(DateTime nowUtc)
        {
            lock (refreshStateLock)
            {
                return lastSelfWriteUtc.HasValue && (nowUtc - lastSelfWriteUtc.Value).TotalSeconds < 4.0;
            }
        }

        static void MarkSelfWrite(DateTime utc)
        {
            lock (refreshStateLock)
            {
                lastSelfWriteUtc = utc;
            }
        }

        static string ComputeFingerprint(string token)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        static DateTime? ParseExpiresAt(Dictionary<string, object> oauth)
        {
            if (oauth == null || !oauth.ContainsKey("expiresAt") || oauth["expiresAt"] == null) return null;
            object raw = oauth["expiresAt"];
            if (raw is bool) return null;
            try
            {
                double ms = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (ms > 1000000000000.0) return EpochUtc.AddMilliseconds(ms);
                if (ms > 1000000000.0) return EpochUtc.AddSeconds(ms);
            }
            catch { }
            return null;
        }

        static bool ReadCredentialFull(
            Func<bool> isCancelled,
            out Dictionary<string, object> rootObj,
            out Dictionary<string, object> oauthObj,
            out string token,
            out string refreshToken,
            out DateTime? expiresUtc,
            out string fingerprint,
            out DateTime? mtimeUtc,
            out UsageErrorKind errKind)
        {
            rootObj = null;
            oauthObj = null;
            token = null;
            refreshToken = null;
            expiresUtc = null;
            fingerprint = null;
            mtimeUtc = null;
            errKind = UsageErrorKind.MissingCredentials;

            string path = Path.Combine(ConfigDir(), ".credentials.json");
            if (!File.Exists(path)) return false;

            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;

            int[] backoffMs = new[] { 50, 100, 200 };
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (isCancelled()) return false;
                try
                {
                    if (!File.Exists(path)) { errKind = UsageErrorKind.MissingCredentials; return false; }
                    mtimeUtc = File.GetLastWriteTimeUtc(path);
                    string text;
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                        text = sr.ReadToEnd();
                    if (string.IsNullOrEmpty(text))
                    {
                        errKind = UsageErrorKind.CredentialBusy;
                    }
                    else
                    {
                        Dictionary<string, object> root = ser.DeserializeObject(text) as Dictionary<string, object>;
                        Dictionary<string, object> oauth = (root != null && root.ContainsKey("claudeAiOauth")) ? root["claudeAiOauth"] as Dictionary<string, object> : null;
                        string tok = (oauth != null && oauth.ContainsKey("accessToken")) ? oauth["accessToken"] as string : null;
                        string rtok = (oauth != null && oauth.ContainsKey("refreshToken")) ? oauth["refreshToken"] as string : null;
                        if (string.IsNullOrEmpty(tok))
                        {
                            errKind = UsageErrorKind.MissingCredentials;
                            return false;
                        }
                        rootObj = root;
                        oauthObj = oauth;
                        token = tok;
                        refreshToken = rtok;
                        expiresUtc = ParseExpiresAt(oauth);
                        fingerprint = ComputeFingerprint(tok);
                        errKind = UsageErrorKind.None;
                        return true;
                    }
                }
                catch (IOException)
                {
                    errKind = UsageErrorKind.CredentialBusy;
                }
                catch
                {
                    errKind = UsageErrorKind.CredentialBusy;
                }
                if (attempt < 2 && !isCancelled()) Thread.Sleep(backoffMs[attempt]);
            }
            return false;
        }

        static bool ReadCredential(Func<bool> isCancelled, out string token, out DateTime? expiresUtc, out string fingerprint, out DateTime? mtimeUtc, out UsageErrorKind errKind)
        {
            Dictionary<string, object> root, oauth;
            string rtok;
            return ReadCredentialFull(isCancelled, out root, out oauth, out token, out rtok, out expiresUtc, out fingerprint, out mtimeUtc, out errKind);
        }

        static FileStream AcquireRefreshLock(string lockPath, Func<bool> isCancelled)
        {
            string dir = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(LockTimeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (isCancelled()) return null;
                try
                {
                    return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(100);
                }
                catch
                {
                    return null;
                }
            }
            return null;
        }

        internal static bool ApplyTokenResponseToDisk(
            string credPath,
            Dictionary<string, object> respObj,
            out string newToken,
            out DateTime? newExpiresUtc,
            out string newFp,
            out DateTime? newMtimeUtc)
        {
            newToken = null;
            newExpiresUtc = null;
            newFp = null;
            newMtimeUtc = null;

            if (respObj == null) return false;
            string accessTok = respObj.ContainsKey("access_token") ? respObj["access_token"] as string : null;
            if (string.IsNullOrEmpty(accessTok)) return false;

            string refreshTok = respObj.ContainsKey("refresh_token") ? respObj["refresh_token"] as string : null;
            double expiresInSec = 28800.0;
            if (respObj.ContainsKey("expires_in") && respObj["expires_in"] != null && !(respObj["expires_in"] is bool))
            {
                try
                {
                    double parsed = Convert.ToDouble(respObj["expires_in"], CultureInfo.InvariantCulture);
                    if (parsed > 0) expiresInSec = parsed;
                }
                catch { }
            }

            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;

            Dictionary<string, object> root = null;
            if (File.Exists(credPath))
            {
                string existing = File.ReadAllText(credPath, Encoding.UTF8);
                if (!string.IsNullOrEmpty(existing))
                    root = ser.DeserializeObject(existing) as Dictionary<string, object>;
            }
            if (root == null) root = new Dictionary<string, object>();

            Dictionary<string, object> oauth = root.ContainsKey("claudeAiOauth") ? root["claudeAiOauth"] as Dictionary<string, object> : null;
            if (oauth == null) oauth = new Dictionary<string, object>();

            DateTime nowUtc = DateTime.UtcNow;
            long nowMs = (long)(nowUtc - EpochUtc).TotalMilliseconds;
            long newExpMs = nowMs + (long)(expiresInSec * 1000.0);

            oauth["accessToken"] = accessTok;
            oauth["expiresAt"] = newExpMs;
            // NEVER overwrite refreshToken with an empty value; preserve existing if omitted or empty.
            if (!string.IsNullOrEmpty(refreshTok))
                oauth["refreshToken"] = refreshTok;

            root["claudeAiOauth"] = oauth;

            string updatedJson = ser.Serialize(root);
            Settings.AtomicWriteText(credPath, updatedJson);
            MarkSelfWrite(DateTime.UtcNow);

            newToken = accessTok;
            newExpiresUtc = EpochUtc.AddMilliseconds(newExpMs);
            newFp = ComputeFingerprint(accessTok);
            try { newMtimeUtc = File.GetLastWriteTimeUtc(credPath); } catch { newMtimeUtc = DateTime.UtcNow; }
            return true;
        }

        internal static bool TrySingleFlightRefresh(
            string failedToken,
            Func<bool> isCancelled,
            Action<HttpWebRequest> registerRequest,
            out string newToken,
            out DateTime? newExpiresUtc,
            out string newFp,
            out DateTime? newMtimeUtc,
            out bool rotatedByRemote)
        {
            newToken = null;
            newExpiresUtc = null;
            newFp = null;
            newMtimeUtc = null;
            rotatedByRemote = false;

            string cfgDir = ConfigDir();
            string credPath = Path.Combine(cfgDir, ".credentials.json");
            string lockPath = Path.Combine(cfgDir, ".credentials.refresh.lock");

            FileStream lockFs = AcquireRefreshLock(lockPath, isCancelled);
            if (lockFs == null) return false;

            try
            {
                if (isCancelled()) return false;

                // Race-free rotation guard (#54443): re-read after acquiring exclusive lock.
                Dictionary<string, object> root, oauth;
                string onDiskToken, onDiskRefresh, onDiskFp;
                DateTime? onDiskExp, onDiskMtime;
                UsageErrorKind readErr;
                if (!ReadCredentialFull(isCancelled, out root, out oauth, out onDiskToken, out onDiskRefresh, out onDiskExp, out onDiskFp, out onDiskMtime, out readErr))
                    return false;

                if (!string.IsNullOrEmpty(onDiskToken) && onDiskToken != failedToken)
                {
                    // Another process already rotated the token; adopt it without calling /v1/oauth/token.
                    newToken = onDiskToken;
                    newExpiresUtc = onDiskExp;
                    newFp = onDiskFp;
                    newMtimeUtc = onDiskMtime;
                    rotatedByRemote = false;
                    return true;
                }

                if (string.IsNullOrEmpty(onDiskRefresh)) return false;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> reqPayload = new Dictionary<string, object>();
                reqPayload["grant_type"] = "refresh_token";
                reqPayload["refresh_token"] = onDiskRefresh;
                reqPayload["client_id"] = OAuthClientId;
                byte[] bodyBytes = Encoding.UTF8.GetBytes(ser.Serialize(reqPayload));

                string respBody = null;
                HttpWebRequest req = null;
                try
                {
                    req = (HttpWebRequest)WebRequest.Create(TokenUrl());
                    req.Method = "POST";
                    req.Timeout = 15000;
                    req.ReadWriteTimeout = 15000;
                    req.ContentType = "application/json";
                    req.Accept = "application/json";
                    req.UserAgent = ResolveUserAgent();
                    req.ContentLength = bodyBytes.Length;
                    registerRequest(req);
                    if (isCancelled()) return false;

                    using (Stream reqStream = req.GetRequestStream())
                        reqStream.Write(bodyBytes, 0, bodyBytes.Length);

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        if ((int)resp.StatusCode != 200) return false;
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                            respBody = sr.ReadToEnd();
                    }
                }
                catch
                {
                    return false;
                }
                finally
                {
                    registerRequest(null);
                }

                if (string.IsNullOrEmpty(respBody) || isCancelled()) return false;

                Dictionary<string, object> respObj = ser.DeserializeObject(respBody) as Dictionary<string, object>;
                if (!ApplyTokenResponseToDisk(credPath, respObj, out newToken, out newExpiresUtc, out newFp, out newMtimeUtc))
                    return false;

                RecordOAuthRefreshUtc(DateTime.UtcNow);
                rotatedByRemote = true;
                return true;
            }
            finally
            {
                try { lockFs.Dispose(); } catch { }
            }
        }

        static DateTime? ParseRetryAfterUtc(string v, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(v)) return null;
            int secs;
            if (int.TryParse(v.Trim(), out secs))
            {
                if (secs <= 0) return null;
                return nowUtc.AddSeconds(secs);
            }
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(v.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
            {
                DateTime utc = dto.UtcDateTime;
                if (utc > nowUtc) return utc;
            }
            return null;
        }

        public static FetchOutcome Fetch(long generation, string localOnlyFp, bool skipExpiryCheck, Func<bool> isCancelled, Action<HttpWebRequest> registerRequest)
        {
            FetchOutcome res = new FetchOutcome();
            res.Generation = generation;

            string token;
            DateTime? expiresUtc;
            string fp;
            DateTime? mtimeUtc;
            UsageErrorKind credErr;
            if (!ReadCredential(isCancelled, out token, out expiresUtc, out fp, out mtimeUtc, out credErr))
            {
                if (isCancelled()) { res.Cancelled = true; return res; }
                res.ErrorKind = credErr;
                res.CredMtimeUtc = mtimeUtc;
                return res;
            }

            res.CredFingerprint = fp;
            res.CredMtimeUtc = mtimeUtc;

            if (localOnlyFp != null && fp == localOnlyFp)
            {
                res.ErrorKind = UsageErrorKind.AuthExpired;
                return res;
            }

            // Proactive single-flight OAuth refresh when within 5 minutes of expiry.
            bool refreshedAlready = false;
            if (!skipExpiryCheck && expiresUtc.HasValue && expiresUtc.Value <= DateTime.UtcNow.AddSeconds(ProactiveRefreshLeadSeconds))
            {
                string nTok, nFp;
                DateTime? nExp, nMtime;
                bool rotatedByRemote;
                if (TrySingleFlightRefresh(token, isCancelled, registerRequest, out nTok, out nExp, out nFp, out nMtime, out rotatedByRemote))
                {
                    token = nTok;
                    expiresUtc = nExp;
                    fp = nFp;
                    res.CredFingerprint = nFp;
                    res.CredMtimeUtc = nMtime;
                    res.TokenRefreshed = rotatedByRemote;
                    refreshedAlready = true;
                }
                else if (isCancelled())
                {
                    res.Cancelled = true;
                    return res;
                }
                else if (expiresUtc.Value <= DateTime.UtcNow.AddSeconds(30))
                {
                    res.ErrorKind = UsageErrorKind.AuthExpired;
                    return res;
                }
            }

            string userAgent = ResolveUserAgent();
            string body = null;
            for (int httpAttempt = 0; httpAttempt < 2; httpAttempt++)
            {
                if (isCancelled()) { res.Cancelled = true; return res; }
                HttpWebRequest req = null;
                try
                {
                    req = (HttpWebRequest)WebRequest.Create(ApiUrl());
                    req.Method = "GET";
                    req.Timeout = 15000;
                    req.ReadWriteTimeout = 15000;
                    req.Accept = "application/json";
                    req.UserAgent = userAgent;
                    req.Headers["Authorization"] = "Bearer " + token;
                    req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                    registerRequest(req);
                    if (isCancelled()) { res.Cancelled = true; return res; }

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        res.StatusCode = (int)resp.StatusCode;
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                            body = sr.ReadToEnd();
                    }
                    break;
                }
                catch (WebException ex)
                {
                    if (isCancelled() || ex.Status == WebExceptionStatus.RequestCanceled)
                    {
                        res.Cancelled = true;
                        return res;
                    }
                    using (HttpWebResponse r = ex.Response as HttpWebResponse)
                    {
                        if (r != null)
                        {
                            int code = (int)r.StatusCode;
                            res.StatusCode = code;
                            if (code == 429)
                            {
                                if (httpAttempt == 0 && !refreshedAlready && CanRefreshForRateLimit(DateTime.UtcNow))
                                {
                                    string nTok, nFp;
                                    DateTime? nExp, nMtime;
                                    bool rotatedByRemote;
                                    if (TrySingleFlightRefresh(token, isCancelled, registerRequest, out nTok, out nExp, out nFp, out nMtime, out rotatedByRemote))
                                    {
                                        token = nTok;
                                        expiresUtc = nExp;
                                        fp = nFp;
                                        res.CredFingerprint = nFp;
                                        res.CredMtimeUtc = nMtime;
                                        res.TokenRefreshed = rotatedByRemote;
                                        refreshedAlready = true;
                                        continue;
                                    }
                                    if (isCancelled()) { res.Cancelled = true; return res; }
                                }
                                res.ErrorKind = UsageErrorKind.RateLimited;
                                res.RetryAfterUtc = ParseRetryAfterUtc(r.Headers["Retry-After"], DateTime.UtcNow);
                                return res;
                            }
                            if (code == 401 || code == 403)
                            {
                                if (httpAttempt == 0 && !refreshedAlready)
                                {
                                    string nTok, nFp;
                                    DateTime? nExp, nMtime;
                                    bool rotatedByRemote;
                                    if (TrySingleFlightRefresh(token, isCancelled, registerRequest, out nTok, out nExp, out nFp, out nMtime, out rotatedByRemote))
                                    {
                                        token = nTok;
                                        expiresUtc = nExp;
                                        fp = nFp;
                                        res.CredFingerprint = nFp;
                                        res.CredMtimeUtc = nMtime;
                                        res.TokenRefreshed = rotatedByRemote;
                                        refreshedAlready = true;
                                        continue;
                                    }
                                    if (isCancelled()) { res.Cancelled = true; return res; }
                                }
                                res.ErrorKind = UsageErrorKind.AuthExpired;
                                return res;
                            }
                            res.ErrorKind = UsageErrorKind.ServerError;
                            return res;
                        }
                    }
                    res.ErrorKind = UsageErrorKind.Offline;
                    return res;
                }
                catch (IOException)
                {
                    if (isCancelled()) { res.Cancelled = true; return res; }
                    res.ErrorKind = UsageErrorKind.Offline;
                    return res;
                }
                catch
                {
                    if (isCancelled()) { res.Cancelled = true; return res; }
                    res.ErrorKind = UsageErrorKind.Offline;
                    return res;
                }
                finally
                {
                    registerRequest(null);
                }
            }

            if (isCancelled()) { res.Cancelled = true; return res; }

            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            UsageSnapshot snap = new UsageSnapshot();
            snap.FetchedUtc = DateTime.UtcNow;
            try
            {
                Dictionary<string, object> root = ser.DeserializeObject(body) as Dictionary<string, object>;
                if (root == null) { res.ErrorKind = UsageErrorKind.ParseError; return res; }
                Add(snap, root, "five_hour", "5h", "Session (5h)");
                Add(snap, root, "seven_day", "7d", "Weekly");
                Add(snap, root, "seven_day_opus", "Opus", "Weekly Opus");
                Add(snap, root, "seven_day_sonnet", "Sonnet", "Weekly Sonnet");
            }
            catch { res.ErrorKind = UsageErrorKind.ParseError; return res; }
            if (snap.Windows.Count == 0) { res.ErrorKind = UsageErrorKind.EmptyWindows; return res; }

            res.Success = true;
            res.Snapshot = snap;
            return res;
        }

        static void Add(UsageSnapshot snap, Dictionary<string, object> root, string key, string shortName, string longName)
        {
            if (root == null || !root.ContainsKey(key)) return;
            Dictionary<string, object> w = root[key] as Dictionary<string, object>;
            if (w == null || !w.ContainsKey("utilization") || w["utilization"] == null || w["utilization"] is bool) return;
            double pct;
            try { pct = Convert.ToDouble(w["utilization"], CultureInfo.InvariantCulture); }
            catch { return; }
            UsageWindow u = new UsageWindow();
            u.Key = key; u.Short = shortName; u.Long = longName;
            u.Percent = pct;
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

    static class AgyClient
    {
        const int TimeoutMs = 20000;

        public static string ResolveBinary()
        {
            string cmdEnv = Environment.GetEnvironmentVariable("CLAUDE_USAGE_ISLAND_AGY_CMD");
            if (!string.IsNullOrEmpty(cmdEnv)) return cmdEnv;

            string binEnv = Environment.GetEnvironmentVariable("CLAUDE_USAGE_ISLAND_AGY_BIN");
            if (!string.IsNullOrEmpty(binEnv)) return File.Exists(binEnv) ? binEnv : null;

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] exts = new string[] { "agy.exe", "agy.cmd" };
            foreach (string rawDir in pathEnv.Split(';'))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir)) continue;
                for (int i = 0; i < exts.Length; i++)
                {
                    string cand = Path.Combine(dir, exts[i]);
                    if (File.Exists(cand)) return cand;
                }
            }
            string local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"agy\bin\agy.exe");
            return File.Exists(local) ? local : null;
        }

        static UsageErrorKind ClassifyCliFailure(string text)
        {
            string s = (text ?? "").ToLowerInvariant();
            if (s.Contains("not logged in") || s.Contains("unauthenticated") || s.Contains("login required") || s.Contains("sign in"))
                return UsageErrorKind.MissingCredentials;
            if (s.Contains("expired") || s.Contains("unauthorized") || s.Contains("401") || s.Contains("403") || s.Contains("re-authenticate"))
                return UsageErrorKind.AuthExpired;
            if (s.Contains("429") || s.Contains("rate limit") || s.Contains("too many requests") || s.Contains("resource_exhausted"))
                return UsageErrorKind.RateLimited;
            if (s.Contains("network") || s.Contains("offline") || s.Contains("dns") || s.Contains("econnrefused") || s.Contains("dial tcp") || s.Contains("connection"))
                return UsageErrorKind.Offline;
            return UsageErrorKind.CliError;
        }

        static int BucketRank(Dictionary<string, object> b)
        {
            string w = (b != null && b.ContainsKey("window") && b["window"] is string) ? ((string)b["window"]).ToLowerInvariant() : "";
            if (w == "5h") return 0;
            if (w == "weekly") return 1;
            return 2;
        }

        static string FirstToken(string s)
        {
            if (string.IsNullOrEmpty(s)) return "Model";
            string trimmed = s.Trim();
            int idx = trimmed.IndexOf(' ');
            return idx > 0 ? trimmed.Substring(0, idx) : trimmed;
        }

        public static FetchOutcome ParseAgyJson(FetchOutcome res, string json)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            UsageSnapshot snap = new UsageSnapshot();
            snap.FetchedUtc = DateTime.UtcNow;

            try
            {
                Dictionary<string, object> root = ser.DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) { res.ErrorKind = UsageErrorKind.ParseError; return res; }

                object statusObj;
                if (root.TryGetValue("status", out statusObj) && statusObj is string)
                {
                    string st = (string)statusObj;
                    if (!string.Equals(st, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                    {
                        string msg = "";
                        object rObj;
                        if (root.TryGetValue("response", out rObj) && rObj is string) msg += (string)rObj;
                        object eObj;
                        if (root.TryGetValue("error", out eObj) && eObj is string) msg += "\n" + (string)eObj;
                        res.ErrorKind = ClassifyCliFailure(msg + "\n" + st);
                        res.ErrorDetail = string.IsNullOrEmpty(msg.Trim()) ? ("agy status " + st) : null;
                        return res;
                    }
                }

                Dictionary<string, object> cmd = root.ContainsKey("command") ? root["command"] as Dictionary<string, object> : null;
                Dictionary<string, object> data = (cmd != null && cmd.ContainsKey("data")) ? cmd["data"] as Dictionary<string, object> : null;
                System.Collections.IList groups = (data != null && data.ContainsKey("groups")) ? data["groups"] as System.Collections.IList : null;
                if (groups == null) { res.ErrorKind = UsageErrorKind.ParseError; return res; }
                if (groups.Count == 0) { res.ErrorKind = UsageErrorKind.EmptyWindows; return res; }

                int primaryIdx = 0;
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    Dictionary<string, object> g = groups[gi] as Dictionary<string, object>;
                    string gName = (g != null && g.ContainsKey("name") && g["name"] is string) ? (string)g["name"] : "";
                    if (gName.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        primaryIdx = gi;
                        break;
                    }
                }

                List<int> order = new List<int>();
                order.Add(primaryIdx);
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    if (gi != primaryIdx) order.Add(gi);
                }

                for (int oi = 0; oi < order.Count; oi++)
                {
                    int gi = order[oi];
                    Dictionary<string, object> g = groups[gi] as Dictionary<string, object>;
                    if (g == null) continue;
                    string gName = (g.ContainsKey("name") && g["name"] is string) ? (string)g["name"] : ("Group " + (gi + 1));
                    System.Collections.IList rawBuckets = g.ContainsKey("buckets") ? g["buckets"] as System.Collections.IList : null;
                    if (rawBuckets == null || rawBuckets.Count == 0) continue;

                    List<Dictionary<string, object>> buckets = new List<Dictionary<string, object>>();
                    for (int bi = 0; bi < rawBuckets.Count; bi++)
                    {
                        Dictionary<string, object> b = rawBuckets[bi] as Dictionary<string, object>;
                        if (b != null) buckets.Add(b);
                    }
                    // Stable rank sort: 5h -> weekly -> other
                    for (int i = 1; i < buckets.Count; i++)
                    {
                        Dictionary<string, object> cur = buckets[i];
                        int curRank = BucketRank(cur);
                        int j = i - 1;
                        while (j >= 0 && BucketRank(buckets[j]) > curRank)
                        {
                            buckets[j + 1] = buckets[j];
                            j--;
                        }
                        buckets[j + 1] = cur;
                    }

                    bool isPrimary = (oi == 0);
                    for (int bi = 0; bi < buckets.Count; bi++)
                    {
                        Dictionary<string, object> b = buckets[bi];
                        if (!b.ContainsKey("remaining_fraction") || b["remaining_fraction"] == null || b["remaining_fraction"] is bool) continue;
                        double rem;
                        try { rem = Convert.ToDouble(b["remaining_fraction"], CultureInfo.InvariantCulture); }
                        catch { continue; }
                        double pct = Math.Max(0.0, Math.Min(100.0, (1.0 - rem) * 100.0));

                        string win = (b.ContainsKey("window") && b["window"] is string) ? (string)b["window"] : "";
                        string winLow = win.ToLowerInvariant();
                        string bId = (b.ContainsKey("id") && b["id"] is string) ? (string)b["id"] : (gi + "_" + bi);

                        UsageWindow u = new UsageWindow();
                        if (isPrimary)
                        {
                            if (winLow == "5h")
                            {
                                u.Key = "five_hour";
                                u.Short = "5h";
                                u.Long = "Session (5h)";
                            }
                            else if (winLow == "weekly")
                            {
                                u.Key = "seven_day";
                                u.Short = "7d";
                                u.Long = "Weekly";
                            }
                            else
                            {
                                string shortWinP = string.IsNullOrEmpty(win) ? "limit" : win;
                                u.Key = "agy_primary:" + bId;
                                u.Short = shortWinP;
                                u.Long = gName + " (" + shortWinP + ")";
                            }
                        }
                        else
                        {
                            // Extra provider groups (e.g. Claude / GPT) become their own stacked sub-row.
                            string prefix = "agy_extra_" + oi.ToString(CultureInfo.InvariantCulture) + ":";
                            if (winLow == "5h")
                            {
                                u.Key = prefix + "five_hour";
                                u.Short = "5h";
                                u.Long = "Session (5h)";
                            }
                            else if (winLow == "weekly")
                            {
                                u.Key = prefix + "seven_day";
                                u.Short = "7d";
                                u.Long = "Weekly";
                            }
                            else
                            {
                                string shortWinE = string.IsNullOrEmpty(win) ? FirstToken(gName) : win;
                                u.Key = prefix + "other_" + bId;
                                u.Short = shortWinE;
                                u.Long = gName + " (" + shortWinE + ")";
                            }
                        }
                        u.Percent = pct;

                        object rtObj;
                        if (b.TryGetValue("reset_time", out rtObj) && rtObj is string)
                        {
                            DateTimeOffset dto;
                            if (DateTimeOffset.TryParse((string)rtObj, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                                u.ResetsUtc = dto.UtcDateTime;
                        }
                        snap.Windows.Add(u);
                    }
                }
            }
            catch
            {
                res.ErrorKind = UsageErrorKind.ParseError;
                return res;
            }

            if (snap.Windows.Count == 0) { res.ErrorKind = UsageErrorKind.EmptyWindows; return res; }
            res.Success = true;
            res.Snapshot = snap;
            return res;
        }

        public static FetchOutcome Fetch(long generation, Func<bool> isCancelled, Action<Process> registerProc)
        {
            FetchOutcome res = new FetchOutcome();
            res.Generation = generation;

            string cmdEnv = Environment.GetEnvironmentVariable("CLAUDE_USAGE_ISLAND_AGY_CMD");
            string bin = string.IsNullOrEmpty(cmdEnv) ? ResolveBinary() : null;
            if (string.IsNullOrEmpty(cmdEnv) && string.IsNullOrEmpty(bin))
            {
                res.ErrorKind = UsageErrorKind.BinaryNotFound;
                return res;
            }
            if (isCancelled()) { res.Cancelled = true; return res; }

            ProcessStartInfo psi = new ProcessStartInfo();
            if (!string.IsNullOrEmpty(cmdEnv))
            {
                psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                psi.Arguments = "/d /s /c \"" + cmdEnv + "\"";
            }
            else if (bin.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || bin.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
                psi.Arguments = "/d /s /c \"\"" + bin + "\" usage --output-format json\"";
            }
            else
            {
                psi.FileName = bin;
                psi.Arguments = "usage --output-format json";
            }
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            StringBuilder stdout = new StringBuilder();
            StringBuilder stderr = new StringBuilder();
            ManualResetEvent outDone = new ManualResetEvent(false);
            ManualResetEvent errDone = new ManualResetEvent(false);

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) { try { outDone.Set(); } catch { } }
                    else stdout.AppendLine(e.Data);
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) { try { errDone.Set(); } catch { } }
                    else stderr.AppendLine(e.Data);
                };

                try
                {
                    p.Start();
                }
                catch (Win32Exception ex)
                {
                    res.ErrorKind = (ex.NativeErrorCode == 2 || ex.NativeErrorCode == 3)
                        ? UsageErrorKind.BinaryNotFound : UsageErrorKind.CliError;
                    res.StatusCode = ex.NativeErrorCode;
                    outDone.Dispose();
                    errDone.Dispose();
                    return res;
                }
                catch
                {
                    res.ErrorKind = UsageErrorKind.CliError;
                    outDone.Dispose();
                    errDone.Dispose();
                    return res;
                }

                registerProc(p);
                try
                {
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(TimeoutMs);
                    bool exited = false;
                    while (!exited)
                    {
                        if (isCancelled())
                        {
                            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(500); } } catch { }
                            res.Cancelled = true;
                            return res;
                        }
                        int remain = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                        if (remain <= 0)
                        {
                            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(500); } } catch { }
                            res.ErrorKind = UsageErrorKind.TimedOut;
                            return res;
                        }
                        exited = p.WaitForExit(Math.Min(100, remain));
                    }
                    outDone.WaitOne(1000);
                    errDone.WaitOne(1000);

                    if (isCancelled()) { res.Cancelled = true; return res; }
                    string outStr = stdout.ToString();
                    string errStr = stderr.ToString();
                    if (p.ExitCode != 0)
                    {
                        res.ErrorKind = ClassifyCliFailure(errStr + "\n" + outStr);
                        res.StatusCode = p.ExitCode;
                        return res;
                    }
                    return ParseAgyJson(res, outStr);
                }
                finally
                {
                    registerProc(null);
                    try { p.CancelOutputRead(); } catch { }
                    try { p.CancelErrorRead(); } catch { }
                    outDone.Dispose();
                    errDone.Dispose();
                }
            }
        }
    }

    // ------------------------------------------------------------------ system metrics
    class SystemMetrics
    {
        [StructLayout(LayoutKind.Sequential)]
        struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        public const int HistoryCapacity = 45;

        bool hasPrevCpu;
        ulong prevIdle, prevKernel, prevUser;
        double lastCpuPct;
        readonly List<double> cpuSamples = new List<double>();
        readonly List<double> ramSamples = new List<double>();
        public double LastUsedRamGb;
        public double LastTotalRamGb;

        static ulong ToUInt64(FILETIME ft)
        {
            return ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
        }

        static void PushSample(List<double> list, double value)
        {
            list.Add(value);
            while (list.Count > HistoryCapacity) list.RemoveAt(0);
        }

        static double[] BuildPlotArray(List<double> samples, double fallback)
        {
            double[] arr = new double[HistoryCapacity];
            if (samples.Count == 0)
            {
                for (int i = 0; i < HistoryCapacity; i++) arr[i] = fallback;
                return arr;
            }
            int pad = HistoryCapacity - samples.Count;
            double first = samples[0];
            for (int i = 0; i < pad; i++) arr[i] = first;
            for (int i = 0; i < samples.Count; i++) arr[pad + i] = samples[i];
            return arr;
        }

        public void PrimeCpuBaseline()
        {
            FILETIME idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                prevIdle = ToUInt64(idle);
                prevKernel = ToUInt64(kernel);
                prevUser = ToUInt64(user);
                hasPrevCpu = true;
            }
        }

        public void ResetCpuBaseline()
        {
            hasPrevCpu = false;
        }

        public UsageSnapshot Sample()
        {
            FILETIME idleFt, kernelFt, userFt;
            if (GetSystemTimes(out idleFt, out kernelFt, out userFt))
            {
                ulong idle = ToUInt64(idleFt);
                ulong kernel = ToUInt64(kernelFt);
                ulong user = ToUInt64(userFt);
                if (hasPrevCpu)
                {
                    ulong idleD = idle >= prevIdle ? (idle - prevIdle) : 0UL;
                    ulong kernD = kernel >= prevKernel ? (kernel - prevKernel) : 0UL;
                    ulong userD = user >= prevUser ? (user - prevUser) : 0UL;
                    ulong totalD = kernD + userD;
                    if (totalD > 0)
                    {
                        ulong busyD = totalD > idleD ? (totalD - idleD) : 0UL;
                        lastCpuPct = Math.Max(0.0, Math.Min(100.0, (busyD * 100.0) / totalD));
                        PushSample(cpuSamples, lastCpuPct);
                    }
                }
                prevIdle = idle;
                prevKernel = kernel;
                prevUser = user;
                hasPrevCpu = true;
            }

            double ramPct = 0.0;
            MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (GlobalMemoryStatusEx(ref mem))
            {
                ulong totalB = mem.ullTotalPhys;
                ulong availB = Math.Min(totalB, mem.ullAvailPhys);
                ulong usedB = totalB - availB;
                ramPct = totalB > 0 ? Math.Max(0.0, Math.Min(100.0, (usedB * 100.0) / totalB)) : 0.0;
                LastUsedRamGb = usedB / 1073741824.0;
                LastTotalRamGb = totalB / 1073741824.0;
                PushSample(ramSamples, ramPct);
            }

            double avgCpu = lastCpuPct;
            double peakCpu = lastCpuPct;
            if (cpuSamples.Count > 0)
            {
                double sum = 0.0;
                peakCpu = 0.0;
                for (int i = 0; i < cpuSamples.Count; i++)
                {
                    double v = cpuSamples[i];
                    sum += v;
                    if (v > peakCpu) peakCpu = v;
                }
                avgCpu = sum / cpuSamples.Count;
            }

            string cpuDetail = "avg " + Math.Round(avgCpu).ToString(CultureInfo.InvariantCulture) + "% - peak " + Math.Round(peakCpu).ToString(CultureInfo.InvariantCulture) + "%";
            string ramDetail = LastUsedRamGb.ToString("0.0", CultureInfo.InvariantCulture) + " / " + LastTotalRamGb.ToString("0.0", CultureInfo.InvariantCulture) + " GB";

            UsageSnapshot snap = new UsageSnapshot();
            snap.FetchedUtc = DateTime.UtcNow;

            UsageWindow wCpu = new UsageWindow();
            wCpu.Key = "sys_cpu";
            wCpu.Short = "CPU";
            wCpu.Long = "CPU";
            wCpu.Percent = lastCpuPct;
            wCpu.Detail = cpuDetail;
            wCpu.History = BuildPlotArray(cpuSamples, lastCpuPct);
            snap.Windows.Add(wCpu);

            UsageWindow wRam = new UsageWindow();
            wRam.Key = "sys_ram";
            wRam.Short = "RAM";
            wRam.Long = "RAM";
            wRam.Percent = ramPct;
            wRam.Detail = ramDetail;
            wRam.History = BuildPlotArray(ramSamples, ramPct);
            snap.Windows.Add(wRam);

            return snap;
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
        static readonly Color DividerColor = Color.FromArgb(34, 255, 255, 255);
        static readonly Color TextColor = Color.FromArgb(244, 244, 245);
        static readonly Color DimColor = Color.FromArgb(161, 161, 170);
        static readonly Color TrackColor = Color.FromArgb(60, 60, 66);
        static readonly Color Accent = Color.FromArgb(217, 119, 87);
        static readonly Color ClaudeTint = Color.FromArgb(34, 217, 119, 87);
        static readonly Color AgyAccent = Color.FromArgb(255, 52, 199, 123);
        static readonly Color AgyTint = Color.FromArgb(30, 52, 168, 83);
        static readonly Color SysAccent = Color.FromArgb(255, 249, 168, 212);
        static readonly Color SysTint = Color.FromArgb(36, 249, 168, 212);
        static readonly Color Green = Color.FromArgb(74, 222, 128);
        static readonly Color Amber = Color.FromArgb(251, 191, 36);
        static readonly Color Red = Color.FromArgb(248, 113, 113);

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string AppName = "ClaudeUsageIsland";

        Settings settings = Settings.Load();
        UsageState claudeState = new UsageState(ProviderProfile.Claude);
        UsageState agyState = new UsageState(ProviderProfile.Antigravity);
        UsageState systemState = new UsageState(ProviderProfile.System);
        SystemMetrics sysMetrics = new SystemMetrics();
        bool hovered, dragging, pendingRender, pillHidden;
        int hoverTicks;
        float dpi = 1f;

        readonly object claudeReqLock = new object();
        HttpWebRequest activeClaudeRequest;
        long activeClaudeGen;

        readonly object agyProcLock = new object();
        Process activeAgyProc;
        long activeAgyGen;

        System.Windows.Forms.Timer claudePollTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer agyPollTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer sysTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer credDebounceTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer activityDebounceTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer resetUiTimer = new System.Windows.Forms.Timer();
        FileSystemWatcher credWatcher;
        FileSystemWatcher activityWatcher;
        NotifyIcon tray = new NotifyIcon();
        ContextMenuStrip menu = new ContextMenuStrip();
        Icon trayIcon;
        IntPtr trayIconHandle = IntPtr.Zero;
        string lastTrayVisualKey;
        string lastTrayTip;

        UsageState StateFor(ProviderId id)
        {
            if (id == ProviderId.Antigravity) return agyState;
            if (id == ProviderId.System) return systemState;
            return claudeState;
        }
        System.Windows.Forms.Timer PollTimerFor(ProviderId id) { return id == ProviderId.Antigravity ? agyPollTimer : claudePollTimer; }
        bool ProviderEnabled(ProviderId id)
        {
            if (id == ProviderId.Antigravity) return settings.EffectiveShowAntigravity();
            if (id == ProviderId.System) return settings.ShowSystem;
            return settings.ShowClaude;
        }
        ProviderId[] OrderedProviderIds()
        {
            if (settings.TopProvider == "Antigravity")
                return new ProviderId[] { ProviderId.Antigravity, ProviderId.Claude, ProviderId.System };
            if (settings.TopProvider == "System")
                return new ProviderId[] { ProviderId.System, ProviderId.Claude, ProviderId.Antigravity };
            return new ProviderId[] { ProviderId.Claude, ProviderId.Antigravity, ProviderId.System };
        }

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
            claudeState.Snapshot = SnapshotCache.Load(ProviderId.Claude);
            agyState.Snapshot = SnapshotCache.Load(ProviderId.Antigravity);
            sysMetrics.PrimeCpuBaseline();
            systemState.Snapshot = sysMetrics.Sample();
            systemState.Phase = UsagePhase.Healthy;

            menu.Items.Add("Loading...");
            menu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) { BuildMenu(); e.Cancel = false; };

            tray.ContextMenuStrip = menu;
            tray.Text = "Claude usage";
            tray.Visible = true;
            tray.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    SetForegroundWindow(Handle);
                    menu.Show(Cursor.Position);
                    if (pillHidden) SetForegroundWindow(menu.Handle);
                }
            };
            UpdateTray();

            claudePollTimer.Tick += delegate
            {
                claudePollTimer.Stop();
                if (ProviderEnabled(ProviderId.Claude))
                    ApplyEffects(ProviderId.Claude, UsageStateMachine.OnPollTimerFired(claudeState, DateTime.UtcNow));
            };
            agyPollTimer.Tick += delegate
            {
                agyPollTimer.Stop();
                if (ProviderEnabled(ProviderId.Antigravity))
                    ApplyEffects(ProviderId.Antigravity, UsageStateMachine.OnPollTimerFired(agyState, DateTime.UtcNow));
            };
            sysTimer.Interval = 2000;
            sysTimer.Tick += delegate
            {
                if (claudeState.ShuttingDown || !ProviderEnabled(ProviderId.System))
                {
                    sysTimer.Stop();
                    return;
                }
                if (sysTimer.Interval != 2000) sysTimer.Interval = 2000;
                systemState.Snapshot = sysMetrics.Sample();
                systemState.Phase = UsagePhase.Healthy;
                Render();
                UpdateTray();
            };
            uiTimer.Interval = 30000;
            uiTimer.Tick += delegate { ApplyEffects(ProviderId.Claude, UsageStateMachine.OnUiClockTick()); };
            hoverTimer.Interval = 120;
            hoverTimer.Tick += delegate { CheckHover(); };
            credDebounceTimer.Interval = 300;
            credDebounceTimer.Tick += delegate
            {
                credDebounceTimer.Stop();
                if (ProviderEnabled(ProviderId.Claude) && !UsageClient.WasRecentSelfWrite(DateTime.UtcNow))
                    ApplyEffects(ProviderId.Claude, UsageStateMachine.OnCredentialsChanged(claudeState, DateTime.UtcNow));
            };
            activityDebounceTimer.Interval = 3000;
            activityDebounceTimer.Tick += delegate
            {
                activityDebounceTimer.Stop();
                if (ProviderEnabled(ProviderId.Claude))
                    ApplyEffects(ProviderId.Claude, UsageStateMachine.OnClaudeActivity(claudeState, DateTime.UtcNow));
            };
            resetUiTimer.Tick += delegate
            {
                resetUiTimer.Stop();
                Render();
                UpdateTray();
            };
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
            // Always start with Windows unless disabled in settings.
            if (!settings.HasStartWithWindows)
            {
                if (settings.AutostartConfigured && !IsAutostart()) settings.StartWithWindows = false;
                else settings.StartWithWindows = true;
                settings.HasStartWithWindows = true;
                settings.AutostartConfigured = true;
                settings.Save();
            }
            if (settings.StartWithWindows) SetAutostart(true);
            else if (IsAutostart()) SetAutostart(false);
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            if (ProviderEnabled(ProviderId.Claude))
                ApplyEffects(ProviderId.Claude, UsageStateMachine.OnAppLaunched(claudeState, DateTime.UtcNow));
            if (ProviderEnabled(ProviderId.Antigravity))
                ApplyEffects(ProviderId.Antigravity, UsageStateMachine.OnAppLaunched(agyState, DateTime.UtcNow));
            if (ProviderEnabled(ProviderId.System))
            {
                sysTimer.Stop();
                sysTimer.Interval = 250;
                sysTimer.Start();
            }
            if (!ProviderEnabled(ProviderId.Claude) && !ProviderEnabled(ProviderId.Antigravity))
            {
                Render();
                UpdateTray();
            }
            uiTimer.Start();
            hoverTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            ApplyEffects(ProviderId.Claude, UsageStateMachine.OnShutdown(claudeState));
            ApplyEffects(ProviderId.Antigravity, UsageStateMachine.OnShutdown(agyState));
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            claudePollTimer.Dispose();
            agyPollTimer.Dispose();
            sysTimer.Stop();
            sysTimer.Dispose();
            uiTimer.Dispose();
            hoverTimer.Dispose();
            credDebounceTimer.Dispose();
            activityDebounceTimer.Dispose();
            resetUiTimer.Dispose();
            DisposeMenuItems();
            menu.Dispose();
            tray.Visible = false;
            tray.Dispose();
            if (trayIcon != null) { trayIcon.Dispose(); trayIcon = null; }
            if (trayIconHandle != IntPtr.Zero) { DestroyIcon(trayIconHandle); trayIconHandle = IntPtr.Zero; }
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------ data & state machine shell
        void RefreshNow()
        {
            DateTime now = DateTime.UtcNow;
            if (ProviderEnabled(ProviderId.Claude))
                ApplyEffects(ProviderId.Claude, UsageStateMachine.OnManualRefresh(claudeState, now));
            if (ProviderEnabled(ProviderId.Antigravity))
                ApplyEffects(ProviderId.Antigravity, UsageStateMachine.OnManualRefresh(agyState, now));
            if (ProviderEnabled(ProviderId.System))
            {
                systemState.Snapshot = sysMetrics.Sample();
                systemState.Phase = UsagePhase.Healthy;
                Render();
                UpdateTray();
            }
        }

        void PostToUi(MethodInvoker action)
        {
            if (claudeState.ShuttingDown || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch { }
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            PostToUi(delegate
            {
                if (!claudeState.ShuttingDown && !IsDisposed)
                {
                    DateTime now = DateTime.UtcNow;
                    if (ProviderEnabled(ProviderId.Claude))
                        ApplyEffects(ProviderId.Claude, UsageStateMachine.OnSystemWake(claudeState, now, settings.RefreshSeconds));
                    if (ProviderEnabled(ProviderId.Antigravity))
                        ApplyEffects(ProviderId.Antigravity, UsageStateMachine.OnSystemWake(agyState, now, settings.RefreshSeconds));
                    if (ProviderEnabled(ProviderId.System))
                    {
                        sysMetrics.ResetCpuBaseline();
                        sysMetrics.PrimeCpuBaseline();
                        sysTimer.Stop();
                        sysTimer.Interval = 250;
                        sysTimer.Start();
                    }
                }
            });
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            PostToUi(delegate
            {
                if (!claudeState.ShuttingDown && !IsDisposed)
                {
                    try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f; } catch { }
                    Render();
                }
            });
        }

        void EnsureCredWatcher()
        {
            if (claudeState.ShuttingDown || credWatcher != null) return;
            string dir = UsageClient.ConfigDir();
            if (!Directory.Exists(dir)) return;
            try
            {
                FileSystemWatcher w = new FileSystemWatcher(dir, ".credentials.json");
                w.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime;
                FileSystemEventHandler onFs = delegate
                {
                    PostToUi(delegate
                    {
                        if (!claudeState.ShuttingDown && !IsDisposed && ProviderEnabled(ProviderId.Claude))
                        {
                            credDebounceTimer.Stop();
                            credDebounceTimer.Start();
                        }
                    });
                };
                RenamedEventHandler onRen = delegate
                {
                    PostToUi(delegate
                    {
                        if (!claudeState.ShuttingDown && !IsDisposed && ProviderEnabled(ProviderId.Claude))
                        {
                            credDebounceTimer.Stop();
                            credDebounceTimer.Start();
                        }
                    });
                };
                w.Changed += onFs;
                w.Created += onFs;
                w.Renamed += onRen;
                w.EnableRaisingEvents = true;
                credWatcher = w;
            }
            catch { }
            EnsureActivityWatcher();
        }

        void EnsureActivityWatcher()
        {
            if (claudeState.ShuttingDown || activityWatcher != null) return;
            string cfgDir = UsageClient.ConfigDir();
            string projDir = Path.Combine(cfgDir, "projects");
            string watchDir = Directory.Exists(projDir) ? projDir : cfgDir;
            if (!Directory.Exists(watchDir)) return;
            try
            {
                FileSystemWatcher aw = new FileSystemWatcher(watchDir);
                aw.IncludeSubdirectories = true;
                aw.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime;
                FileSystemEventHandler onAct = delegate(object sender, FileSystemEventArgs e)
                {
                    string name = e != null ? (e.Name ?? "") : "";
                    if (name.IndexOf(".credentials", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                        return;
                    PostToUi(delegate
                    {
                        if (!claudeState.ShuttingDown && !IsDisposed && ProviderEnabled(ProviderId.Claude))
                        {
                            activityDebounceTimer.Stop();
                            activityDebounceTimer.Start();
                        }
                    });
                };
                aw.Changed += onAct;
                aw.Created += onAct;
                aw.EnableRaisingEvents = true;
                activityWatcher = aw;
            }
            catch { }
        }

        void StopCredWatcher()
        {
            if (credWatcher != null)
            {
                try
                {
                    credWatcher.EnableRaisingEvents = false;
                    credWatcher.Dispose();
                }
                catch { }
                credWatcher = null;
            }
            if (activityWatcher != null)
            {
                try
                {
                    activityWatcher.EnableRaisingEvents = false;
                    activityWatcher.Dispose();
                }
                catch { }
                activityWatcher = null;
            }
        }

        void CancelInFlight(ProviderId id, long gen)
        {
            if (id == ProviderId.Claude)
            {
                HttpWebRequest toAbort = null;
                lock (claudeReqLock)
                {
                    if (activeClaudeGen == gen)
                    {
                        activeClaudeGen = 0;
                        toAbort = activeClaudeRequest;
                        activeClaudeRequest = null;
                    }
                }
                if (toAbort != null)
                {
                    try { toAbort.Abort(); }
                    catch { }
                }
            }
            else
            {
                Process toKill = null;
                lock (agyProcLock)
                {
                    if (activeAgyGen == gen)
                    {
                        activeAgyGen = 0;
                        toKill = activeAgyProc;
                        activeAgyProc = null;
                    }
                }
                if (toKill != null)
                {
                    try { if (!toKill.HasExited) toKill.Kill(); }
                    catch { }
                }
            }
        }

        void StartWorkerFetch(ProviderId id, long gen, string localOnlyFp, bool skipExpiryCheck)
        {
            UsageState st = StateFor(id);
            if (id == ProviderId.Claude)
            {
                lock (claudeReqLock)
                {
                    activeClaudeGen = gen;
                    activeClaudeRequest = null;
                }
            }
            else
            {
                lock (agyProcLock)
                {
                    activeAgyGen = gen;
                    activeAgyProc = null;
                }
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                FetchOutcome outcome;
                if (id == ProviderId.Claude)
                {
                    Func<bool> isCancelled = delegate
                    {
                        if (st.ShuttingDown) return true;
                        lock (claudeReqLock) { return activeClaudeGen != gen; }
                    };
                    Action<HttpWebRequest> registerReq = delegate(HttpWebRequest req)
                    {
                        bool abortNow = false;
                        lock (claudeReqLock)
                        {
                            if (req == null)
                            {
                                if (activeClaudeGen == gen) activeClaudeRequest = null;
                            }
                            else if (activeClaudeGen == gen && !st.ShuttingDown)
                            {
                                activeClaudeRequest = req;
                            }
                            else
                            {
                                abortNow = true;
                            }
                        }
                        if (abortNow && req != null)
                        {
                            try { req.Abort(); }
                            catch { }
                        }
                    };
                    outcome = UsageClient.Fetch(gen, localOnlyFp, skipExpiryCheck, isCancelled, registerReq);
                }
                else
                {
                    Func<bool> isCancelled = delegate
                    {
                        if (st.ShuttingDown) return true;
                        lock (agyProcLock) { return activeAgyGen != gen; }
                    };
                    Action<Process> registerProc = delegate(Process p)
                    {
                        bool killNow = false;
                        lock (agyProcLock)
                        {
                            if (p == null)
                            {
                                if (activeAgyGen == gen) activeAgyProc = null;
                            }
                            else if (activeAgyGen == gen && !st.ShuttingDown)
                            {
                                activeAgyProc = p;
                            }
                            else
                            {
                                killNow = true;
                            }
                        }
                        if (killNow && p != null)
                        {
                            try { if (!p.HasExited) p.Kill(); }
                            catch { }
                        }
                    };
                    outcome = AgyClient.Fetch(gen, isCancelled, registerProc);
                }

                PostToUi(delegate
                {
                    if (!st.ShuttingDown && !IsDisposed)
                    {
                        ApplyEffects(id, UsageStateMachine.OnFetchCompleted(st, DateTime.UtcNow, settings.RefreshSeconds, outcome));
                        if (outcome.Success && outcome.Snapshot != null && st.Snapshot == outcome.Snapshot)
                            SnapshotCache.Save(id, outcome.Snapshot);
                    }
                });
            });
        }

        void ApplyEffects(ProviderId id, StateEffects fx)
        {
            if (fx == null) return;
            UsageState st = StateFor(id);
            System.Windows.Forms.Timer pt = PollTimerFor(id);

            if (fx.CancelInFlight) CancelInFlight(id, fx.CancelGeneration);
            if (fx.StopAllTimers)
            {
                claudePollTimer.Stop();
                agyPollTimer.Stop();
                sysTimer.Stop();
                uiTimer.Stop();
                hoverTimer.Stop();
                credDebounceTimer.Stop();
                activityDebounceTimer.Stop();
                resetUiTimer.Stop();
            }
            else if (fx.StopPollTimer)
            {
                pt.Stop();
            }
            if (fx.StopCredWatch && id == ProviderId.Claude) StopCredWatcher();
            if (fx.StartCredWatch && id == ProviderId.Claude) EnsureCredWatcher();
            if (fx.SchedulePollAtUtc.HasValue && !st.ShuttingDown && ProviderEnabled(id))
            {
                double ms = (fx.SchedulePollAtUtc.Value - DateTime.UtcNow).TotalMilliseconds;
                int interval = (int)Math.Max(100.0, Math.Min((double)int.MaxValue, Math.Ceiling(ms)));
                pt.Stop();
                pt.Interval = interval;
                pt.Start();
            }
            if (fx.StartFetch && !st.ShuttingDown)
            {
                StartWorkerFetch(id, fx.FetchGeneration, fx.LocalOnlyFingerprint, fx.SkipExpiryCheck);
            }
            if (fx.RenderUi && !claudeState.ShuttingDown && !agyState.ShuttingDown)
            {
                Render();
                UpdateTray();
            }
            if (fx.KeepOnTop && !claudeState.ShuttingDown) KeepOnTop();
        }

        static bool IsSessionWindowKey(string key)
        {
            return key == "five_hour" || (key != null && key.EndsWith(":five_hour", StringComparison.Ordinal));
        }

        static bool IsWeeklyWindowKey(string key)
        {
            return key == "seven_day" || (key != null && key.EndsWith(":seven_day", StringComparison.Ordinal));
        }

        // Returns "agy_extra_<N>" for keys of an extra Antigravity group, otherwise null.
        static string AgyExtraGroupPrefix(string key)
        {
            if (key == null || !key.StartsWith("agy_extra_", StringComparison.Ordinal)) return null;
            int c = key.IndexOf(':');
            return c > 0 ? key.Substring(0, c) : null;
        }

        enum RowIconKind { Claude, Antigravity, System }

        class IslandRow
        {
            public UsageState State;
            public RowIconKind Icon;
            public Color Tint;
            public List<UsageWindow> Windows;
            public bool ShowStaleBadge;
        }

        List<UsageWindow> VisibleWindows(UsageState st)
        {
            List<UsageWindow> list = new List<UsageWindow>();
            if (st == null || st.Snapshot == null) return list;
            if (st.Profile.Id == ProviderId.System)
            {
                foreach (UsageWindow w in st.Snapshot.Windows)
                {
                    if (w.Key == "sys_cpu" && settings.ShowCpu) list.Add(w);
                    else if (w.Key == "sys_ram" && settings.ShowRam) list.Add(w);
                }
                return list;
            }
            foreach (UsageWindow w in st.Snapshot.Windows)
            {
                if (w.Key == "five_hour" && settings.ShowSession) list.Add(w);
                else if (w.Key == "seven_day" && settings.ShowWeekly) list.Add(w);
                else if (w.Key != "five_hour" && w.Key != "seven_day" && settings.ShowModels) list.Add(w);
            }
            return list;
        }

        List<IslandRow> BuildCandidateRows(ProviderId id)
        {
            List<IslandRow> rows = new List<IslandRow>();
            if (id == ProviderId.Claude)
            {
                IslandRow r = new IslandRow();
                r.State = claudeState; r.Icon = RowIconKind.Claude; r.Tint = ClaudeTint;
                r.Windows = VisibleWindows(claudeState); r.ShowStaleBadge = true;
                rows.Add(r);
                return rows;
            }
            if (id == ProviderId.System)
            {
                IslandRow r = new IslandRow();
                r.State = systemState; r.Icon = RowIconKind.System; r.Tint = SysTint;
                r.Windows = VisibleWindows(systemState); r.ShowStaleBadge = false;
                rows.Add(r);
                return rows;
            }

            // Antigravity: primary (Gemini) row, then extra provider groups stacked downward.
            List<UsageWindow> primary = new List<UsageWindow>();
            List<string> prefixes = new List<string>();
            Dictionary<string, List<UsageWindow>> groups = new Dictionary<string, List<UsageWindow>>();
            if (agyState.Snapshot != null)
            {
                foreach (UsageWindow w in agyState.Snapshot.Windows)
                {
                    string pfx = AgyExtraGroupPrefix(w.Key);
                    if (pfx == null)
                    {
                        if (w.Key == "five_hour" && settings.ShowSession) primary.Add(w);
                        else if (w.Key == "seven_day" && settings.ShowWeekly) primary.Add(w);
                        else if (w.Key != "five_hour" && w.Key != "seven_day" && (settings.ShowSession || settings.ShowWeekly)) primary.Add(w);
                    }
                    else if (settings.ShowAgyModels)
                    {
                        bool keep;
                        if (IsSessionWindowKey(w.Key)) keep = settings.ShowSession;
                        else if (IsWeeklyWindowKey(w.Key)) keep = settings.ShowWeekly;
                        else keep = true;
                        if (!keep) continue;
                        List<UsageWindow> g;
                        if (!groups.TryGetValue(pfx, out g)) { g = new List<UsageWindow>(); groups[pfx] = g; prefixes.Add(pfx); }
                        g.Add(w);
                    }
                }
            }
            List<IslandRow> extra = new List<IslandRow>();
            foreach (string pfx in prefixes)
            {
                if (groups[pfx].Count == 0) continue;
                IslandRow er = new IslandRow();
                er.State = agyState; er.Icon = RowIconKind.Claude; er.Tint = AgyTint;
                er.Windows = groups[pfx]; er.ShowStaleBadge = false;
                extra.Add(er);
            }
            if (!(primary.Count == 0 && extra.Count > 0))
            {
                IslandRow pr = new IslandRow();
                pr.State = agyState; pr.Icon = RowIconKind.Antigravity; pr.Tint = AgyTint;
                pr.Windows = primary; pr.ShowStaleBadge = true;
                rows.Add(pr);
            }
            rows.AddRange(extra);
            return rows;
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
            return Math.Min(59, Math.Max(1, (int)Math.Ceiling(d.TotalMinutes))) + "m";
        }

        static string ResetTime(DateTime resetsUtc)
        {
            if (resetsUtc <= DateTime.UtcNow) return "now";
            return resetsUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        }

        static string Pct(double p) { return Math.Round(p).ToString(CultureInfo.InvariantCulture) + "%"; }

        // ------------------------------------------------------------ drawing
        float UiScale
        {
            get
            {
                return (Math.Max(50, Math.Min(200, settings.SizePercent)) / 100f) * dpi;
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

        static GraphicsPath SteppedRounded(List<RowBand> bands, int H, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            int n = bands.Count;
            float left = 0.5f, top = 0.5f, bottom = H - 0.5f;
            float[] right = new float[n];
            for (int i = 0; i < n; i++) right[i] = bands[i].Width - 0.5f;

            float[] ySplit = new float[Math.Max(0, n - 1)];
            for (int i = 0; i < n - 1; i++)
            {
                float rawSplit = (float)Math.Round(bands[i].Top + bands[i].Height);
                if (right[i] > right[i + 1]) ySplit[i] = rawSplit - 0.5f;
                else if (right[i] < right[i + 1]) ySplit[i] = rawSplit + 0.5f;
                else ySplit[i] = rawSplit;
            }

            float rTL = Math.Min(radius, Math.Min((bottom - top) / 2f, (right[0] - left) / 2f));
            float rBL = Math.Min(radius, Math.Min((bottom - top) / 2f, (right[n - 1] - left) / 2f));
            p.AddArc(left, top, rTL * 2f, rTL * 2f, 180, 90);

            for (int i = 0; i < n; i++)
            {
                float yStart = (i == 0) ? top : ySplit[i - 1];
                float yEnd = (i == n - 1) ? bottom : ySplit[i];
                float availH = Math.Max(2f, yEnd - yStart);

                float rTop = 0f;
                if (i == 0) rTop = Math.Min(radius, Math.Min(availH / 2f, (right[0] - left) / 2f));
                else if (right[i] > right[i - 1]) rTop = Math.Min(radius, Math.Min(availH / 2f, right[i] - right[i - 1]));

                float rBot = 0f;
                if (i == n - 1) rBot = Math.Min(radius, Math.Min(availH / 2f, (right[n - 1] - left) / 2f));
                else if (right[i] > right[i + 1]) rBot = Math.Min(radius, Math.Min(availH / 2f, right[i] - right[i + 1]));

                if (rTop > 0.5f)
                    p.AddArc(right[i] - rTop * 2f, yStart, rTop * 2f, rTop * 2f, 270, 90);

                if (rBot > 0.5f)
                {
                    p.AddArc(right[i] - rBot * 2f, yEnd - rBot * 2f, rBot * 2f, rBot * 2f, 0, 90);
                    if (i < n - 1)
                        p.AddLine(right[i] - rBot, yEnd, right[i + 1], yEnd);
                }
                else
                {
                    p.AddLine(right[i], yStart + rTop, right[i], yEnd);
                }
            }

            p.AddArc(left, bottom - rBL * 2f, rBL * 2f, rBL * 2f, 90, 90);
            p.CloseFigure();
            return p;
        }

        static string FormatAgo(DateTime utc, DateTime nowUtc)
        {
            TimeSpan d = nowUtc - utc;
            if (d.TotalMinutes < 1) return "just now";
            if (d.TotalHours < 1) return (int)d.TotalMinutes + " min ago";
            if (d.TotalDays < 1) return (int)d.TotalHours + "h ago";
            return (int)d.TotalDays + "d ago";
        }

        static string FormatRetryIn(DateTime? targetUtc, DateTime nowUtc)
        {
            if (!targetUtc.HasValue) return null;
            TimeSpan d = targetUtc.Value - nowUtc;
            if (d.TotalSeconds <= 0) return null;
            if (d.TotalMinutes < 1) return Math.Max(1, (int)Math.Ceiling(d.TotalSeconds)) + "s";
            if (d.TotalHours < 1) return Math.Max(1, (int)Math.Ceiling(d.TotalMinutes)) + "m";
            return (int)d.TotalHours + "h " + d.Minutes + "m";
        }

        class RowBand
        {
            public float Left, Top, Width, Height;
            public Color Tint;
            public ProviderId Provider;
        }

        class CellLayout
        {
            public string Label, Pct, Countdown, Sub;
            public double Percent, Frac;
            public float LabelW, PctW, SubW, CdW;
            public bool HasGraph;
            public double[] History;
        }

        List<RectangleF> hitBands = new List<RectangleF>();

        static readonly Bitmap ClaudeIconBmp = DecodePng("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");
        static readonly Bitmap AgyIconBmp = DecodePng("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");

        static Bitmap DecodePng(string b64)
        {
            byte[] bytes = Convert.FromBase64String(b64);
            using (MemoryStream ms = new MemoryStream(bytes))
            using (Bitmap tmp = new Bitmap(ms))
                return new Bitmap(tmp);
        }

        static void DrawIconImage(Graphics g, Bitmap bmp, float cx, float cy, float size, int alpha)
        {
            InterpolationMode oldInterp = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            RectangleF dest = new RectangleF(cx - size / 2f, cy - size / 2f, size, size);
            if (alpha >= 255)
            {
                g.DrawImage(bmp, dest);
            }
            else
            {
                ColorMatrix cm = new ColorMatrix();
                cm.Matrix33 = alpha / 255f;
                using (ImageAttributes ia = new ImageAttributes())
                {
                    ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    PointF[] pts = new PointF[] {
                        new PointF(dest.Left, dest.Top),
                        new PointF(dest.Right, dest.Top),
                        new PointF(dest.Left, dest.Bottom)
                    };
                    g.DrawImage(bmp, pts, new RectangleF(0, 0, bmp.Width, bmp.Height), GraphicsUnit.Pixel, ia);
                }
            }
            g.InterpolationMode = oldInterp;
        }

        static void DrawSystemIcon(Graphics g, float cx, float cy, float size, int alpha)
        {
            Color col = Color.FromArgb(alpha, SysAccent);
            float body = size * 0.58f;
            float half = body / 2f;
            float outer = size * 0.44f;
            float pinOff = size * 0.14f;
            float strokeW = Math.Max(1.1f, size * 0.095f);

            using (Pen pen = new Pen(col, strokeW))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                // Top and bottom pins
                g.DrawLine(pen, cx - pinOff, cy - half, cx - pinOff, cy - outer);
                g.DrawLine(pen, cx + pinOff, cy - half, cx + pinOff, cy - outer);
                g.DrawLine(pen, cx - pinOff, cy + half, cx - pinOff, cy + outer);
                g.DrawLine(pen, cx + pinOff, cy + half, cx + pinOff, cy + outer);
                // Left and right pins
                g.DrawLine(pen, cx - half, cy - pinOff, cx - outer, cy - pinOff);
                g.DrawLine(pen, cx - half, cy + pinOff, cx - outer, cy + pinOff);
                g.DrawLine(pen, cx + half, cy - pinOff, cx + outer, cy - pinOff);
                g.DrawLine(pen, cx + half, cy + pinOff, cx + outer, cy + pinOff);

                using (GraphicsPath bp = Rounded(new RectangleF(cx - half, cy - half, body, body), size * 0.13f))
                    g.DrawPath(pen, bp);
            }

            float core = size * 0.22f;
            using (SolidBrush br = new SolidBrush(col))
                g.FillRectangle(br, cx - core / 2f, cy - core / 2f, core, core);
        }

        static void DrawSparkline(Graphics gg, float gx, float gy, float gw, float gh, double[] hist, Color lineColor, int alpha, float s)
        {
            float gr = Math.Min(3.5f * s, gh / 2f);
            RectangleF rect = new RectangleF(gx, gy, gw, gh);
            using (GraphicsPath gp = Rounded(rect, gr))
            {
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(alpha * 210 / 255, 11, 11, 13)))
                    gg.FillPath(bg, gp);

                GraphicsState saved = gg.Save();
                gg.SetClip(gp, CombineMode.Intersect);

                using (Pen gridPen = new Pen(Color.FromArgb(alpha * 22 / 255, 255, 255, 255), 1f))
                    gg.DrawLine(gridPen, gx + 1f, gy + gh * 0.5f, gx + gw - 1f, gy + gh * 0.5f);

                if (hist != null && hist.Length > 0)
                {
                    int n = hist.Length == 1 ? 2 : hist.Length;
                    float plotL = gx + 1f;
                    float plotR = gx + gw - 1f;
                    float plotT = gy + 2f * s;
                    float plotB = gy + gh - 1.5f * s;
                    float plotH = Math.Max(1f, plotB - plotT);

                    PointF[] pts = new PointF[n];
                    for (int k = 0; k < n; k++)
                    {
                        double v = hist.Length == 1 ? hist[0] : hist[k];
                        float frac = (float)Math.Max(0.0, Math.Min(1.0, v / 100.0));
                        float px = plotL + (plotR - plotL) * k / (float)(n - 1);
                        float py = plotB - frac * plotH;
                        pts[k] = new PointF(px, py);
                    }

                    using (GraphicsPath area = new GraphicsPath())
                    {
                        area.AddLine(plotL, gy + gh, pts[0].X, pts[0].Y);
                        area.AddLines(pts);
                        area.AddLine(pts[n - 1].X, pts[n - 1].Y, plotR, gy + gh);
                        area.CloseFigure();
                        using (LinearGradientBrush fill = new LinearGradientBrush(
                            new PointF(gx, gy), new PointF(gx, gy + gh),
                            Color.FromArgb(alpha * 96 / 255, lineColor),
                            Color.FromArgb(alpha * 14 / 255, lineColor)))
                        {
                            gg.FillPath(fill, area);
                        }
                    }

                    using (Pen linePen = new Pen(Color.FromArgb(alpha, lineColor), Math.Max(1.15f, 1.3f * s)))
                    {
                        linePen.LineJoin = LineJoin.Round;
                        linePen.StartCap = LineCap.Round;
                        linePen.EndCap = LineCap.Round;
                        gg.DrawLines(linePen, pts);
                    }
                }

                gg.Restore(saved);
                using (Pen borderPen = new Pen(Color.FromArgb(alpha * 145 / 255, 72, 72, 80), 1f))
                    gg.DrawPath(borderPen, gp);
            }
        }

        bool RowLimitReached(IslandRow row, DateTime nowUtc, out DateTime? earliestReset)
        {
            earliestReset = null;
            if (row.Icon == RowIconKind.System) return false;
            if (!settings.HideWhenLimitReached) return false;
            List<UsageWindow> wins = row.Windows;
            if (wins.Count == 0) return false;
            bool reached = false;
            foreach (UsageWindow w in wins)
            {
                if (!IsReset(w, nowUtc) && w.Percent >= 100.0)
                {
                    reached = true;
                    if (w.ResetsUtc.HasValue && (!earliestReset.HasValue || w.ResetsUtc.Value < earliestReset.Value))
                        earliestReset = w.ResetsUtc.Value;
                }
            }
            return reached;
        }

        List<IslandRow> ActiveVisibleRows(DateTime nowUtc, out bool allHidden, out DateTime? nextResetUtc)
        {
            allHidden = false;
            nextResetUtc = null;
            List<IslandRow> candidates = new List<IslandRow>();
            ProviderId[] order = OrderedProviderIds();
            for (int i = 0; i < order.Length; i++)
            {
                if (ProviderEnabled(order[i])) candidates.AddRange(BuildCandidateRows(order[i]));
            }

            List<IslandRow> visible = new List<IslandRow>();
            int hiddenCount = 0;
            foreach (IslandRow row in candidates)
            {
                DateTime? rowReset;
                if (RowLimitReached(row, nowUtc, out rowReset))
                {
                    hiddenCount++;
                    if (rowReset.HasValue && (!nextResetUtc.HasValue || rowReset.Value < nextResetUtc.Value))
                        nextResetUtc = rowReset.Value;
                }
                else
                {
                    visible.Add(row);
                }
            }
            if (candidates.Count > 0 && hiddenCount == candidates.Count)
                allHidden = true;

            // Show the stale/error badge only once per provider (first visible Antigravity row).
            bool agyBadgeUsed = false;
            foreach (IslandRow row in visible)
            {
                if (row.State.Profile.Id != ProviderId.Antigravity) continue;
                if (agyBadgeUsed) row.ShowStaleBadge = false;
                else { row.ShowStaleBadge = true; agyBadgeUsed = true; }
            }
            return visible;
        }

        bool AnyRowHasWindows(List<IslandRow> rows)
        {
            foreach (IslandRow row in rows)
                if (row.Windows.Count > 0) return true;
            return false;
        }

        // Lays out (and optionally draws) the island. Returns its size.
        Size PaintIsland(Graphics g, List<IslandRow> rows, bool expanded, bool draw)
        {
            float s = UiScale;
            bool island = expanded || settings.Style == "Island";
            float padX = (island ? 12f : 10f) * s;
            float iconSize = (island ? 14f : 13f) * s;
            float iconGap = 7f * s;

            using (Font fLabel = new Font("Segoe UI", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fPct = new Font("Segoe UI Semibold", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fBig = new Font("Segoe UI Semibold", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (Font fSmall = new Font("Segoe UI", 10f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

                List<Action<Graphics>> ops = new List<Action<Graphics>>();
                List<RowBand> bands = new List<RowBand>();
                float singleH = (island ? 30f : 26f) * s;
                float maxRowWidth = 0f;
                float totalH = 0f;
                bool stepped = false;

                if (rows.Count == 0)
                {
                    float rh = singleH;
                    string msg = "Nothing selected";
                    float tw = g.MeasureString(msg, fLabel, PointF.Empty, sf).Width;
                    float tx = padX;
                    ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(TextColor)) gg.DrawString(msg, fLabel, b, new RectangleF(tx, 0, tw + 4, rh), sf); });
                    maxRowWidth = padX + tw + padX;
                    totalH = rh;
                }
                else
                {
                    float gap = island ? 14f * s : 12f * s;
                    float bw = 34f * s, bh = 5f * s;
                    float gw = 48f * s, gh = 16f * s;
                    DateTime nowUtc = DateTime.UtcNow;

                    List<List<UsageWindow>> rowWins = new List<List<UsageWindow>>();
                    int maxCols = 0;
                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        List<UsageWindow> wins = rows[ri].Windows;
                        rowWins.Add(wins);
                        if (wins.Count > maxCols) maxCols = wins.Count;
                    }

                    // Single-pass measurement per cell, tracking both column-aligned and natural row widths.
                    CellLayout[][] rowCells = new CellLayout[rows.Count][];
                    string[] emptyMsg = new string[rows.Count];
                    float[] emptyMsgW = new float[rows.Count];
                    float[] staleBadgeW = new float[rows.Count];
                    float[] colLabelW = new float[maxCols];
                    float[] colVisualW = new float[maxCols];
                    float[] colPctW = new float[maxCols];
                    float[] colSubW = new float[maxCols];
                    float[] colItemW = new float[maxCols];
                    bool[] colHasCd = new bool[maxCols];

                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        UsageState st = rows[ri].State;
                        List<UsageWindow> wins = rowWins[ri];
                        rowCells[ri] = new CellLayout[wins.Count];
                        if (wins.Count == 0)
                        {
                            string msg = st.ErrorMessage ?? (st.Snapshot == null ? st.Profile.LoadingMessage : "Nothing selected");
                            emptyMsg[ri] = msg;
                            emptyMsgW[ri] = g.MeasureString(msg, fLabel, PointF.Empty, sf).Width;
                            continue;
                        }
                        bool rowExpanded = expanded && wins.Count > 0;
                        bool quiet = st.Phase == UsagePhase.AuthExpired && st.Snapshot != null;
                        bool stale = st.Snapshot != null && st.ErrorBadge != null && !quiet && rows[ri].ShowStaleBadge;
                        if (stale)
                            staleBadgeW[ri] = g.MeasureString(st.ErrorBadge, fLabel, PointF.Empty, sf).Width;

                        for (int i = 0; i < wins.Count; i++)
                        {
                            UsageWindow w = wins[i];
                            bool wasReset = w.ResetsUtc.HasValue && w.ResetsUtc.Value <= nowUtc;
                            double percent = wasReset ? 0 : w.Percent;
                            string pct = Pct(percent);
                            string countdown = null;
                            if (w.ResetsUtc.HasValue && !wasReset &&
                                (IsSessionWindowKey(w.Key) || (settings.CountdownLabels && IsWeeklyWindowKey(w.Key))))
                                countdown = Countdown(w.ResetsUtc.Value);

                            CellLayout cell = new CellLayout();
                            cell.Percent = percent;
                            cell.Frac = Math.Max(0, Math.Min(1, percent / 100.0));
                            cell.Pct = pct;
                            cell.PctW = g.MeasureString(pct, island ? fPct : fBig, PointF.Empty, sf).Width;
                            if (cell.PctW > colPctW[i]) colPctW[i] = cell.PctW;

                            if (island)
                            {
                                cell.Label = countdown ?? w.Short;
                                cell.LabelW = g.MeasureString(cell.Label, fLabel, PointF.Empty, sf).Width;
                                if (cell.LabelW > colLabelW[i]) colLabelW[i] = cell.LabelW;
                                cell.HasGraph = settings.ShowSystemGraphs && w.History != null && w.History.Length > 0;
                                cell.History = w.History;
                                float vwReq = cell.HasGraph ? gw : bw;
                                if (vwReq > colVisualW[i]) colVisualW[i] = vwReq;
                                if (rowExpanded)
                                {
                                    string sub;
                                    if (!string.IsNullOrEmpty(w.Detail)) sub = w.Detail;
                                    else if (!w.ResetsUtc.HasValue) sub = w.Long;
                                    else if (IsSessionWindowKey(w.Key)) sub = w.ResetsUtc.Value <= nowUtc ? "resets now" : "resets at " + ResetTime(w.ResetsUtc.Value);
                                    else sub = "resets in " + Until(w.ResetsUtc);
                                    if (string.IsNullOrEmpty(w.Detail) && !IsSessionWindowKey(w.Key) && !IsWeeklyWindowKey(w.Key))
                                        sub = w.Long.Replace("Weekly ", "") + " - " + sub;
                                    cell.Sub = sub;
                                    cell.SubW = g.MeasureString(sub, fSmall, PointF.Empty, sf).Width;
                                    if (cell.SubW > colSubW[i]) colSubW[i] = cell.SubW;
                                }
                            }
                            else
                            {
                                if (countdown != null && settings.CountdownLabels)
                                {
                                    cell.Countdown = countdown;
                                    cell.CdW = g.MeasureString(countdown, fLabel, PointF.Empty, sf).Width;
                                    colHasCd[i] = true;
                                    if (cell.CdW > colLabelW[i]) colLabelW[i] = cell.CdW;
                                }
                            }
                            rowCells[ri][i] = cell;
                        }
                    }
                    for (int i = 0; i < maxCols; i++)
                    {
                        if (island)
                        {
                            float vw = colVisualW[i] > 0f ? colVisualW[i] : bw;
                            colVisualW[i] = vw;
                            colItemW[i] = Math.Max(colLabelW[i] + 6f * s + vw + 6f * s + colPctW[i], colSubW[i]);
                        }
                        else
                        {
                            colItemW[i] = (colHasCd[i] ? colLabelW[i] + 5f * s : 0f) + colPctW[i];
                        }
                    }

                    float[] alignedRowW = new float[rows.Count];
                    float maxAlignedW = 0f;
                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        List<UsageWindow> wins = rowWins[ri];
                        float aw = padX + iconSize + iconGap + padX;
                        if (wins.Count == 0)
                        {
                            aw += emptyMsgW[ri];
                        }
                        else
                        {
                            for (int i = 0; i < wins.Count; i++)
                            {
                                aw += colItemW[i];
                                if (i < wins.Count - 1) aw += gap;
                            }
                            if (staleBadgeW[ri] > 0f)
                                aw += gap + staleBadgeW[ri];
                        }
                        alignedRowW[ri] = Math.Max(aw, singleH);
                        if (alignedRowW[ri] > maxAlignedW) maxAlignedW = alignedRowW[ri];
                    }

                    float baseRadius = (rows.Count > 1 ? 11f : 15f) * s;
                    int snapThresh = (int)Math.Ceiling(baseRadius);
                    int[] rowW = new int[rows.Count];
                    for (int ri = 0; ri < rows.Count; ri++) rowW[ri] = R(alignedRowW[ri]);
                    for (int pass = 0; pass < rows.Count; pass++)
                    {
                        for (int a = 0; a < rows.Count; a++)
                        {
                            for (int b = 0; b < rows.Count; b++)
                            {
                                if (rowW[a] < rowW[b] && (rowW[b] - rowW[a]) < snapThresh)
                                    rowW[a] = rowW[b];
                            }
                        }
                    }
                    int totalW = R(singleH);
                    for (int ri = 0; ri < rows.Count; ri++)
                        if (rowW[ri] > totalW) totalW = rowW[ri];
                    maxRowWidth = (float)totalW;
                    stepped = false;
                    if (rows.Count > 1)
                    {
                        for (int ri = 0; ri < rows.Count; ri++)
                            if (rowW[ri] != totalW) { stepped = true; break; }
                    }

                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        UsageState st = rows[ri].State;
                        List<UsageWindow> wins = rowWins[ri];
                        bool rowExpanded = expanded && wins.Count > 0;
                        float rowTop = totalH;
                        float rh = island ? (rowExpanded ? 44f : 30f) * s : 26f * s;
                        float cy1 = rowTop + (rowExpanded ? 16f * s : rh / 2f);
                        float cy2 = rowTop + 31f * s;

                        // While login is expired, show last numbers dimmed with no badge; menu and tray tooltip still say why.
                        bool quiet = st.Phase == UsagePhase.AuthExpired && st.Snapshot != null;
                        bool stale = st.Snapshot != null && st.ErrorBadge != null && !quiet && rows[ri].ShowStaleBadge;
                        int alpha = quiet ? 115 : 255;
                        Color dim = Color.FromArgb(alpha, DimColor), track = Color.FromArgb(alpha, TrackColor);

                        RowBand band = new RowBand();
                        band.Left = 0f;
                        band.Top = rowTop;
                        band.Width = stepped ? (float)rowW[ri] : (float)totalW;
                        band.Height = rh;
                        band.Tint = rows[ri].Tint;
                        band.Provider = st.Profile.Id;
                        bands.Add(band);

                        float x = padX;
                        float icx = x + iconSize / 2f;
                        float icy = cy1;
                        int iconAlpha = alpha;
                        RowIconKind iconKind = rows[ri].Icon;
                        ops.Add(delegate(Graphics gg)
                        {
                            if (iconKind == RowIconKind.System)
                                DrawSystemIcon(gg, icx, icy, iconSize, iconAlpha);
                            else
                                DrawIconImage(gg, iconKind == RowIconKind.Antigravity ? AgyIconBmp : ClaudeIconBmp, icx, icy, iconSize, iconAlpha);
                        });
                        x += iconSize + iconGap;

                        if (wins.Count == 0)
                        {
                            string msg = emptyMsg[ri];
                            Color mc = st.ErrorMessage != null ? Amber : TextColor;
                            float tw = emptyMsgW[ri];
                            float tx = x;
                            float ty = cy1 - 10f * s;
                            ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(mc)) gg.DrawString(msg, fLabel, b, new RectangleF(tx, ty, tw + 4, 20f * s), sf); });
                            x += tw;
                        }
                        else
                        {
                            for (int i = 0; i < wins.Count; i++)
                            {
                                CellLayout cell = rowCells[ri][i];
                                Color c = Color.FromArgb(alpha, ColorFor(cell.Percent));
                                float startX = x;
                                if (island)
                                {
                                    string label = cell.Label;
                                    float lw = cell.LabelW;
                                    float pw = cell.PctW;
                                    float vw = colVisualW[i];
                                    float lx = x, bx = x + colLabelW[i] + 6f * s;
                                    float px = bx + vw + 6f * s + (colPctW[i] - pw);
                                    double frac = cell.Frac;
                                    string pct = cell.Pct;
                                    bool hasGraph = cell.HasGraph;
                                    double[] hist = cell.History;
                                    Color baseCol = ColorFor(cell.Percent);
                                    int cellAlpha = alpha;
                                    ops.Add(delegate(Graphics gg)
                                    {
                                        using (SolidBrush b = new SolidBrush(dim)) gg.DrawString(label, fLabel, b, new RectangleF(lx, cy1 - 10f * s, lw + 4, 20f * s), sf);
                                        if (hasGraph)
                                        {
                                            DrawSparkline(gg, bx, cy1 - gh / 2f, vw, gh, hist, baseCol, cellAlpha, s);
                                        }
                                        else
                                        {
                                            using (GraphicsPath tp = Rounded(new RectangleF(bx, cy1 - bh / 2, vw, bh), bh / 2))
                                            using (SolidBrush tb = new SolidBrush(track)) gg.FillPath(tb, tp);
                                            if (frac > 0)
                                            {
                                                float fw = Math.Max(bh, (float)(vw * frac));
                                                using (GraphicsPath fp = Rounded(new RectangleF(bx, cy1 - bh / 2, fw, bh), bh / 2))
                                                using (SolidBrush fb = new SolidBrush(c)) gg.FillPath(fb, fp);
                                            }
                                        }
                                        using (SolidBrush b = new SolidBrush(c)) gg.DrawString(pct, fPct, b, new RectangleF(px, cy1 - 10f * s, pw + 4, 20f * s), sf);
                                    });
                                    if (rowExpanded)
                                    {
                                        string sub = cell.Sub;
                                        float swCopy = cell.SubW;
                                        float sx = x;
                                        ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(dim)) gg.DrawString(sub, fSmall, b, new RectangleF(sx, cy2 - 8f * s, swCopy + 4, 16f * s), sf); });
                                    }
                                    x = startX + colItemW[i];
                                }
                                else
                                {
                                    float yTop = rowTop;
                                    float hh = rh;
                                    if (cell.Countdown != null)
                                    {
                                        string cd = cell.Countdown;
                                        float cwCopy = cell.CdW;
                                        float cx = x;
                                        ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(dim)) gg.DrawString(cd, fLabel, b, new RectangleF(cx, yTop, cwCopy + 4, hh), sf); });
                                    }
                                    float pw = cell.PctW;
                                    string pct = cell.Pct;
                                    float px = x + (colHasCd[i] ? colLabelW[i] + 5f * s : 0f) + (colPctW[i] - pw);
                                    x = startX + colItemW[i];
                                    ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(c)) gg.DrawString(pct, fBig, b, new RectangleF(px, yTop, pw + 4, hh), sf); });
                                }
                                if (i < wins.Count - 1) x += gap;
                            }
                            if (stale)
                            {
                                string note = st.ErrorBadge;
                                float nw = staleBadgeW[ri];
                                float nx = x + gap;
                                float yy = cy1;
                                ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(Amber)) gg.DrawString(note, fLabel, b, new RectangleF(nx, yy - 10f * s, nw + 4, 20f * s), sf); });
                                x = nx + nw;
                            }
                        }

                        totalH += rh;
                    }
                }

                int W = Math.Max(R(maxRowWidth), R(singleH));
                int H = R(totalH);
                if (draw)
                {
                    g.Clear(Color.Transparent);
                    float radius = Math.Min(H / 2f, (bands.Count > 1 ? 11f : 15f) * s);
                    using (GraphicsPath p = (stepped && bands.Count >= 2)
                        ? SteppedRounded(bands, H, radius)
                        : Rounded(new RectangleF(0.5f, 0.5f, W - 1f, H - 1f), radius))
                    {
                        using (SolidBrush b = new SolidBrush(BgColor)) g.FillPath(b, p);
                        GraphicsState saved = g.Save();
                        g.SetClip(p, CombineMode.Intersect);
                        for (int bi = 0; bi < bands.Count; )
                        {
                            RowBand band = bands[bi];
                            float h = band.Height;
                            while (bi + 1 < bands.Count && bands[bi + 1].Provider == band.Provider && bands[bi + 1].Width == band.Width)
                            {
                                bi++;
                                h += bands[bi].Height;
                            }
                            using (SolidBrush tb = new SolidBrush(band.Tint))
                                g.FillRectangle(tb, 0f, band.Top, band.Width, h);
                            bi++;
                        }
                        if (bands.Count > 1)
                        {
                            using (Pen divPen = new Pen(DividerColor, 1f))
                            {
                                for (int bi = 0; bi < bands.Count - 1; bi++)
                                {
                                    if (bands[bi].Provider == bands[bi + 1].Provider) continue;
                                    float splitY = (float)Math.Round(bands[bi].Top + bands[bi].Height)
                                        + (bands[bi].Width > bands[bi + 1].Width ? -0.5f : 0.5f);
                                    float seamW = Math.Min(bands[bi].Width, bands[bi + 1].Width) - 0.5f;
                                    g.DrawLine(divPen, 0.5f, splitY, seamW, splitY);
                                }
                            }
                        }
                        g.Restore(saved);

                        foreach (Action<Graphics> op in ops) op(g);
                    }
                    hitBands.Clear();
                    if (stepped && bands.Count >= 2)
                    {
                        for (int bi = 0; bi < bands.Count; bi++)
                        {
                            float topPad = bi > 0 ? 1f : 0f;
                            hitBands.Add(new RectangleF(0, bands[bi].Top - topPad, bands[bi].Width, bands[bi].Height + 1f));
                        }
                    }
                    else
                    {
                        hitBands.Add(new RectangleF(0, 0, W, H));
                    }
                }
                return new Size(W, H);
            }
        }

        static bool IsReset(UsageWindow w, DateTime nowUtc)
        {
            return w.ResetsUtc.HasValue && w.ResetsUtc.Value <= nowUtc;
        }

        static double EffectivePercent(UsageWindow w, DateTime nowUtc)
        {
            return IsReset(w, nowUtc) ? 0 : w.Percent;
        }

        void Render()
        {
            if (claudeState.ShuttingDown || IsDisposed || !IsHandleCreated) return;
            if (dragging) { pendingRender = true; return; }

            DateTime nowUtc = DateTime.UtcNow;
            bool allHidden;
            DateTime? nextResetUtc;
            List<IslandRow> rows = ActiveVisibleRows(nowUtc, out allHidden, out nextResetUtc);

            if (nextResetUtc.HasValue)
            {
                double ms = (nextResetUtc.Value - nowUtc).TotalMilliseconds + 1000.0;
                int interval = (int)Math.Max(1000.0, Math.Min((double)int.MaxValue, Math.Ceiling(ms)));
                resetUiTimer.Stop();
                resetUiTimer.Interval = interval;
                resetUiTimer.Start();
            }
            else
            {
                resetUiTimer.Stop();
            }

            if (allHidden)
            {
                hovered = false;
                hoverTicks = 0;
                if (!pillHidden)
                {
                    pillHidden = true;
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0080);
                }
                return;
            }

            bool expanded = hovered && settings.ExpandOnHover && AnyRowHasWindows(rows);
            Size actual;
            using (Bitmap mb = new Bitmap(1, 1))
            using (Graphics mg = Graphics.FromImage(mb))
            {
                mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                actual = PaintIsland(mg, rows, expanded, false);
            }
            using (Bitmap bmp = new Bitmap(actual.Width, actual.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    PaintIsland(g, rows, expanded, true);
                }
                Point pos = Placement(actual);
                Push(bmp, pos);
            }
            if (pillHidden)
            {
                pillHidden = false;
                SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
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
            if (settings.Locked) { RefreshNow(); return; }
            Point before = WindowRect().Location;
            dragging = true;
            pendingRender = false;
            ReleaseCapture();
            SendMessage(Handle, 0xA1 /*WM_NCLBUTTONDOWN*/, (IntPtr)2 /*HTCAPTION*/, IntPtr.Zero);
            dragging = false;
            Point after = WindowRect().Location;
            if (Math.Abs(after.X - before.X) + Math.Abs(after.Y - before.Y) > 2)
            {
                pendingRender = false;
                OnDragEnd();
            }
            else
            {
                if (pendingRender) { pendingRender = false; Render(); }
                RefreshNow();
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (Program.WakeMessage != 0 && (uint)m.Msg == Program.WakeMessage)
            {
                Render();
                KeepOnTop();
                RefreshNow();
                return;
            }
            // Caption right-click (from the drag trick) -> our menu instead of the system menu.
            // The menu only closes on an outside click if our app is in the foreground, and WS_EX_NOACTIVATE prevents that.
            if (m.Msg == 0x7B /*WM_CONTEXTMENU*/) { SetForegroundWindow(Handle); menu.Show(Cursor.Position); return; }
            if (m.Msg == 0xA3 /*WM_NCLBUTTONDBLCLK*/) return;
            base.WndProc(ref m);
        }

        bool CursorOverPill()
        {
            Rectangle wr = WindowRect();
            Point cur = Cursor.Position;
            if (!wr.Contains(cur)) return false;
            if (hitBands == null || hitBands.Count == 0) return true;
            float lx = cur.X - wr.Left;
            float ly = cur.Y - wr.Top;
            for (int i = 0; i < hitBands.Count; i++)
                if (hitBands[i].Contains(lx, ly)) return true;
            return false;
        }

        void CheckHover()
        {
            if (dragging || pillHidden) return;
            if (!settings.ExpandOnHover) { hoverTicks = 0; hovered = false; return; }
            bool over = CursorOverPill();
            if (over) hoverTicks++; else hoverTicks = 0;
            bool want = hoverTicks >= 2;
            if (want != hovered) { hovered = want; Render(); }
        }

        void KeepOnTop()
        {
            if (IsHandleCreated && !pillHidden) SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        }

        void ApplyClickThrough()
        {
            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            ex = settings.ClickThrough ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
            SetWindowLong(Handle, GWL_EXSTYLE, ex);
        }

        // ------------------------------------------------------------ tray
        static UsageWindow FindWindow(UsageState st, string key)
        {
            if (st == null || st.Snapshot == null) return null;
            foreach (UsageWindow w in st.Snapshot.Windows)
                if (w.Key == key) return w;
            return null;
        }

        static UsageWindow PrimarySessionWindow(UsageState st)
        {
            return FindWindow(st, "five_hour") ?? FindWindow(st, "seven_day");
        }

        static string FormatTrayLine(string prefix, UsageState st, DateTime nowUtc)
        {
            if (st.Snapshot == null)
                return prefix + ": " + (st.ErrorBadge ?? "Loading");
            UsageWindow s5 = FindWindow(st, "five_hour");
            UsageWindow s7 = FindWindow(st, "seven_day");
            if (st.ErrorBadge != null)
            {
                string head = s5 != null ? (prefix + ": 5h " + Pct(EffectivePercent(s5, nowUtc))) : prefix;
                return head + " - " + st.ErrorBadge;
            }
            List<string> parts = new List<string>();
            if (s5 != null) parts.Add("5h " + Pct(EffectivePercent(s5, nowUtc)));
            if (s7 != null) parts.Add("7d " + Pct(EffectivePercent(s7, nowUtc)));
            return parts.Count > 0 ? (prefix + ": " + string.Join(", ", parts.ToArray())) : (prefix + ": ready");
        }

        static string FormatSingleTrayTip(UsageState st, DateTime nowUtc)
        {
            UsageWindow session = FindWindow(st, "five_hour");
            UsageWindow weekly = FindWindow(st, "seven_day");
            if (st.Snapshot == null)
                return st.ErrorMessage ?? (st.Profile.Name + " usage");
            if (st.ErrorBadge != null)
            {
                string head = session != null ? "5h " + Pct(EffectivePercent(session, nowUtc)) : st.Profile.Name;
                string withErr = head + " - " + st.ErrorBadge;
                if (weekly != null)
                {
                    string both = head + ", 7d " + Pct(EffectivePercent(weekly, nowUtc)) + " - " + st.ErrorBadge;
                    return both.Length <= 63 ? both : withErr;
                }
                return withErr;
            }
            StringBuilder sb = new StringBuilder();
            if (session != null)
            {
                sb.Append(session.Long + ": " + Pct(EffectivePercent(session, nowUtc)));
                if (session.ResetsUtc.HasValue && !IsReset(session, nowUtc)) sb.Append(" (resets " + ResetTime(session.ResetsUtc.Value) + ")");
            }
            if (weekly != null)
            {
                if (sb.Length > 0) sb.Append("\n");
                sb.Append(weekly.Long + ": " + Pct(EffectivePercent(weekly, nowUtc)));
                if (weekly.ResetsUtc.HasValue && !IsReset(weekly, nowUtc)) sb.Append(" (" + Until(weekly.ResetsUtc) + ")");
            }
            return sb.Length == 0 ? (st.Profile.Name + " usage") : sb.ToString();
        }

        string FormatSystemTrayLine(bool compact)
        {
            UsageWindow cpu = FindWindow(systemState, "sys_cpu");
            UsageWindow ram = FindWindow(systemState, "sys_ram");
            List<string> parts = new List<string>();
            if (settings.ShowCpu && cpu != null) parts.Add("CPU " + Pct(cpu.Percent));
            if (settings.ShowRam && ram != null) parts.Add("RAM " + Pct(ram.Percent));
            if (parts.Count == 0) return "System: hidden";
            if (compact) return string.Join(", ", parts.ToArray());
            string line = "Sys: " + string.Join(", ", parts.ToArray());
            if (!compact && settings.ShowRam && ram != null && !string.IsNullOrEmpty(ram.Detail))
            {
                string withGb = "CPU: " + (cpu != null ? Pct(cpu.Percent) : "-") + "\nRAM: " + Pct(ram.Percent) + " (" + ram.Detail + ")";
                if (!settings.ShowCpu) withGb = "RAM: " + Pct(ram.Percent) + " (" + ram.Detail + ")";
                return withGb;
            }
            return line;
        }

        void UpdateTray()
        {
            if (claudeState.ShuttingDown || IsDisposed) return;
            DateTime nowUtc = DateTime.UtcNow;
            bool showC = ProviderEnabled(ProviderId.Claude);
            bool showA = ProviderEnabled(ProviderId.Antigravity);
            bool showS = ProviderEnabled(ProviderId.System);

            // NotifyIcon.Text has a hard 63-char limit; ensure any active error badge isn't clipped off.
            string tip;
            if (showC && showA)
            {
                List<string> lines = new List<string>();
                ProviderId[] ord = OrderedProviderIds();
                for (int i = 0; i < ord.Length; i++)
                {
                    if (ord[i] == ProviderId.Claude && showC) lines.Add(FormatTrayLine("Claude", claudeState, nowUtc));
                    else if (ord[i] == ProviderId.Antigravity && showA) lines.Add(FormatTrayLine("Agy", agyState, nowUtc));
                    else if (ord[i] == ProviderId.System && showS) lines.Add(FormatSystemTrayLine(true));
                }
                tip = string.Join("\n", lines.ToArray());
                if (tip.Length > 63 && showS)
                {
                    // Compact quota lines to 5h so all 3 rows fit within 63 chars.
                    lines.Clear();
                    for (int i = 0; i < ord.Length; i++)
                    {
                        if (ord[i] == ProviderId.Claude && showC)
                        {
                            UsageWindow s5 = PrimarySessionWindow(claudeState);
                            lines.Add(s5 != null ? ("Claude " + Pct(EffectivePercent(s5, nowUtc)) + (claudeState.ErrorBadge != null ? " - " + claudeState.ErrorBadge : "")) : FormatTrayLine("Claude", claudeState, nowUtc));
                        }
                        else if (ord[i] == ProviderId.Antigravity && showA)
                        {
                            UsageWindow s5 = PrimarySessionWindow(agyState);
                            lines.Add(s5 != null ? ("Agy " + Pct(EffectivePercent(s5, nowUtc)) + (agyState.ErrorBadge != null ? " - " + agyState.ErrorBadge : "")) : FormatTrayLine("Agy", agyState, nowUtc));
                        }
                        else if (ord[i] == ProviderId.System && showS)
                        {
                            lines.Add(FormatSystemTrayLine(true));
                        }
                    }
                    tip = string.Join("\n", lines.ToArray());
                }
            }
            else if (showC)
            {
                tip = FormatSingleTrayTip(claudeState, nowUtc);
                if (showS)
                {
                    string sysLine = FormatSystemTrayLine(true);
                    if (tip.Length + 1 + sysLine.Length <= 63) tip += "\n" + sysLine;
                    else tip = FormatTrayLine("Claude", claudeState, nowUtc) + "\n" + sysLine;
                }
            }
            else if (showA)
            {
                tip = FormatSingleTrayTip(agyState, nowUtc);
                if (showS)
                {
                    string sysLine = FormatSystemTrayLine(true);
                    if (tip.Length + 1 + sysLine.Length <= 63) tip += "\n" + sysLine;
                    else tip = FormatTrayLine("Agy", agyState, nowUtc) + "\n" + sysLine;
                }
            }
            else if (showS)
            {
                tip = FormatSystemTrayLine(false);
            }
            else
            {
                tip = "Claude Usage Island (no providers shown)";
            }

            string clippedTip = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (clippedTip != lastTrayTip)
            {
                tray.Text = clippedTip;
                lastTrayTip = clippedTip;
            }

            // Build a visual cache key so 2s SystemMetrics ticks don't churn GDI HICON handles unnecessarily.
            string visualKey;
            UsageWindow cpuWin = showS ? FindWindow(systemState, "sys_cpu") : null;
            UsageWindow ramWin = showS ? FindWindow(systemState, "sys_ram") : null;
            if (showC && showA)
            {
                UsageWindow cw = PrimarySessionWindow(claudeState);
                UsageWindow aw = PrimarySessionWindow(agyState);
                visualKey = "CA|" + settings.TopProvider + "|"
                    + (cw != null ? Math.Round(EffectivePercent(cw, nowUtc)).ToString(CultureInfo.InvariantCulture) : "n") + "|"
                    + (aw != null ? Math.Round(EffectivePercent(aw, nowUtc)).ToString(CultureInfo.InvariantCulture) : "n") + "|"
                    + (claudeState.ErrorBadge != null ? "1" : "0") + (agyState.ErrorBadge != null ? "1" : "0") + "|"
                    + (claudeState.ErrorMessage != null ? "1" : "0") + (agyState.ErrorMessage != null ? "1" : "0");
            }
            else if (showC || showA)
            {
                UsageState single = showA ? agyState : claudeState;
                UsageWindow sw = PrimarySessionWindow(single);
                visualKey = (showA ? "A|" : "C|")
                    + (sw != null ? Math.Round(EffectivePercent(sw, nowUtc)).ToString(CultureInfo.InvariantCulture) : "n") + "|"
                    + (single.ErrorBadge != null ? "1" : "0") + (single.ErrorMessage != null ? "1" : "0");
            }
            else if (showS)
            {
                visualKey = "S|" + (settings.ShowCpu && cpuWin != null ? Math.Round(cpuWin.Percent).ToString(CultureInfo.InvariantCulture) : "n")
                    + "|" + (settings.ShowRam && ramWin != null ? Math.Round(ramWin.Percent).ToString(CultureInfo.InvariantCulture) : "n");
            }
            else
            {
                visualKey = "NONE";
            }

            if (visualKey == lastTrayVisualKey && trayIcon != null) return;
            lastTrayVisualKey = visualKey;

            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 24, 24, 27))) g.FillEllipse(bg, 1, 1, 30, 30);

                    if (showC && showA)
                    {
                        bool agyTop = settings.TopProvider == "Antigravity";
                        UsageState outerSt = agyTop ? agyState : claudeState;
                        UsageState innerSt = agyTop ? claudeState : agyState;
                        Color outerAccent = agyTop ? AgyAccent : Accent;
                        Color innerAccent = agyTop ? Accent : AgyAccent;
                        UsageWindow outerWin = PrimarySessionWindow(outerSt);
                        UsageWindow innerWin = PrimarySessionWindow(innerSt);
                        using (Pen track = new Pen(TrackColor, 3.5f))
                        {
                            g.DrawEllipse(track, 3, 3, 26, 26);
                            g.DrawEllipse(track, 9, 9, 14, 14);
                        }
                        if (outerWin != null)
                        {
                            double p = EffectivePercent(outerWin, nowUtc);
                            float sweep = (float)(Math.Max(0, Math.Min(100, p)) * 3.6);
                            if (sweep > 0)
                                using (Pen arc = new Pen(ColorFor(p), 3.5f)) g.DrawArc(arc, 3, 3, 26, 26, -90, Math.Max(sweep, 8));
                        }
                        else
                        {
                            using (SolidBrush b = new SolidBrush(outerSt.ErrorMessage != null ? Amber : outerAccent)) g.FillEllipse(b, 14, 2, 4, 4);
                        }
                        if (innerWin != null)
                        {
                            double p = EffectivePercent(innerWin, nowUtc);
                            float sweep = (float)(Math.Max(0, Math.Min(100, p)) * 3.6);
                            if (sweep > 0)
                                using (Pen arc = new Pen(ColorFor(p), 3.5f)) g.DrawArc(arc, 9, 9, 14, 14, -90, Math.Max(sweep, 8));
                        }
                        else
                        {
                            using (SolidBrush b = new SolidBrush(innerSt.ErrorMessage != null ? Amber : innerAccent)) g.FillEllipse(b, 13, 13, 6, 6);
                        }
                        if ((claudeState.Snapshot != null && claudeState.ErrorBadge != null) ||
                            (agyState.Snapshot != null && agyState.ErrorBadge != null))
                        {
                            using (SolidBrush badge = new SolidBrush(Amber)) g.FillEllipse(badge, 22, 22, 8, 8);
                        }
                    }
                    else if (showC || showA)
                    {
                        UsageState single = showA ? agyState : claudeState;
                        UsageWindow session = PrimarySessionWindow(single);
                        using (Pen track = new Pen(TrackColor, 5f)) g.DrawEllipse(track, 5, 5, 22, 22);
                        if (session != null)
                        {
                            double sPct = EffectivePercent(session, nowUtc);
                            float sweep = (float)(Math.Max(0, Math.Min(100, sPct)) * 3.6);
                            if (sweep > 0)
                                using (Pen arc = new Pen(ColorFor(sPct), 5f)) g.DrawArc(arc, 5, 5, 22, 22, -90, Math.Max(sweep, 8));
                            if (single.ErrorBadge != null)
                            {
                                using (SolidBrush badge = new SolidBrush(Amber)) g.FillEllipse(badge, 21, 21, 9, 9);
                            }
                        }
                        else
                        {
                            Color dotColor = single.ErrorMessage != null ? Amber : (showA ? AgyAccent : Accent);
                            using (SolidBrush b = new SolidBrush(dotColor)) g.FillEllipse(b, 12, 12, 8, 8);
                        }
                    }
                    else if (showS && ((settings.ShowCpu && cpuWin != null) || (settings.ShowRam && ramWin != null)))
                    {
                        bool hasCpu = settings.ShowCpu && cpuWin != null;
                        bool hasRam = settings.ShowRam && ramWin != null;
                        if (hasCpu && hasRam)
                        {
                            using (Pen track = new Pen(TrackColor, 3.5f))
                            {
                                g.DrawEllipse(track, 3, 3, 26, 26);
                                g.DrawEllipse(track, 9, 9, 14, 14);
                            }
                            float cSweep = (float)(Math.Max(0, Math.Min(100, cpuWin.Percent)) * 3.6);
                            if (cSweep > 0)
                                using (Pen arc = new Pen(ColorFor(cpuWin.Percent), 3.5f)) g.DrawArc(arc, 3, 3, 26, 26, -90, Math.Max(cSweep, 8));
                            float rSweep = (float)(Math.Max(0, Math.Min(100, ramWin.Percent)) * 3.6);
                            if (rSweep > 0)
                                using (Pen arc = new Pen(ColorFor(ramWin.Percent), 3.5f)) g.DrawArc(arc, 9, 9, 14, 14, -90, Math.Max(rSweep, 8));
                        }
                        else
                        {
                            double p = hasCpu ? cpuWin.Percent : ramWin.Percent;
                            using (Pen track = new Pen(TrackColor, 5f)) g.DrawEllipse(track, 5, 5, 22, 22);
                            float sweep = (float)(Math.Max(0, Math.Min(100, p)) * 3.6);
                            if (sweep > 0)
                                using (Pen arc = new Pen(ColorFor(p), 5f)) g.DrawArc(arc, 5, 5, 22, 22, -90, Math.Max(sweep, 8));
                        }
                    }
                    else
                    {
                        using (Pen track = new Pen(TrackColor, 5f)) g.DrawEllipse(track, 5, 5, 22, 22);
                        using (SolidBrush b = new SolidBrush(showS ? SysAccent : DimColor)) g.FillEllipse(b, 12, 12, 8, 8);
                    }
                }
                IntPtr h = bmp.GetHicon();
                Icon nextIcon = Icon.FromHandle(h);
                Icon prevIcon = trayIcon;
                IntPtr prevHandle = trayIconHandle;
                tray.Icon = nextIcon;
                trayIcon = nextIcon;
                trayIconHandle = h;
                if (prevIcon != null) prevIcon.Dispose();
                if (prevHandle != IntPtr.Zero) DestroyIcon(prevHandle);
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

        static string FormatProviderMenuStatus(UsageState st, DateTime nowUtc)
        {
            if (st.Profile.Id == ProviderId.System)
            {
                UsageWindow cpu = FindWindow(st, "sys_cpu");
                UsageWindow ram = FindWindow(st, "sys_ram");
                if (cpu == null && ram == null) return "System: sampling...";
                List<string> parts = new List<string>();
                if (cpu != null) parts.Add("CPU " + Pct(cpu.Percent));
                if (ram != null)
                {
                    string r = "RAM " + Pct(ram.Percent);
                    if (!string.IsNullOrEmpty(ram.Detail)) r += " (" + ram.Detail + ")";
                    parts.Add(r);
                }
                return "System: " + string.Join(", ", parts.ToArray());
            }
            string statusText;
            if (st.Snapshot != null)
            {
                statusText = "Updated " + FormatAgo(st.Snapshot.FetchedUtc, nowUtc);
                if (st.ErrorMessage != null)
                {
                    statusText += "  -  " + st.ErrorMessage;
                    if (st.Phase == UsagePhase.StaleBackoff)
                    {
                        string retryIn = FormatRetryIn(st.NextFetchUtc, nowUtc);
                        if (retryIn != null) statusText += " (retry in " + retryIn + ")";
                    }
                }
                else if (st.IsFetching)
                {
                    statusText += "  -  Refreshing...";
                }
            }
            else
            {
                statusText = st.ErrorMessage ?? ("Loading " + st.Profile.Name + "...");
                if (st.Phase == UsagePhase.StaleBackoff)
                {
                    string retryIn = FormatRetryIn(st.NextFetchUtc, nowUtc);
                    if (retryIn != null) statusText += " (retry in " + retryIn + ")";
                }
            }
            return st.Profile.Name + ": " + statusText;
        }

        void ToggleProvider(ProviderId id, bool enable)
        {
            if (id == ProviderId.System)
            {
                settings.ShowSystem = enable;
                settings.Save();
                if (enable)
                {
                    sysMetrics.ResetCpuBaseline();
                    sysMetrics.PrimeCpuBaseline();
                    systemState.Snapshot = sysMetrics.Sample();
                    systemState.Phase = UsagePhase.Healthy;
                    sysTimer.Stop();
                    sysTimer.Interval = 250;
                    sysTimer.Start();
                }
                else
                {
                    sysTimer.Stop();
                }
                Render();
                UpdateTray();
                return;
            }
            UsageState st = StateFor(id);
            if (id == ProviderId.Claude) settings.ShowClaude = enable;
            else settings.ShowAntigravity = enable;
            settings.Save();
            if (enable)
                ApplyEffects(id, UsageStateMachine.OnAppLaunched(st, DateTime.UtcNow));
            else
                ApplyEffects(id, UsageStateMachine.OnProviderDisabled(st));
        }

        void DisposeMenuItems()
        {
            if (menu.Items.Count == 0) return;
            ToolStripItem[] old = new ToolStripItem[menu.Items.Count];
            menu.Items.CopyTo(old, 0);
            menu.Items.Clear();
            for (int i = 0; i < old.Length; i++)
            {
                try { old[i].Dispose(); } catch { }
            }
        }

        void BuildMenu()
        {
            DisposeMenuItems();
            DateTime nowUtc = DateTime.UtcNow;
            bool showC = ProviderEnabled(ProviderId.Claude);
            bool showA = ProviderEnabled(ProviderId.Antigravity);
            bool showS = ProviderEnabled(ProviderId.System);

            ProviderId[] ord = OrderedProviderIds();
            for (int i = 0; i < ord.Length; i++)
            {
                if (!ProviderEnabled(ord[i])) continue;
                ToolStripMenuItem info = new ToolStripMenuItem(FormatProviderMenuStatus(StateFor(ord[i]), nowUtc));
                info.Enabled = false;
                menu.Items.Add(info);
            }
            if (!showC && !showA && !showS)
            {
                ToolStripMenuItem infoNone = new ToolStripMenuItem("No providers shown");
                infoNone.Enabled = false;
                menu.Items.Add(infoNone);
            }

            bool canRefresh = showC || showA || showS;
            ToolStripMenuItem refreshItem = Item("Refresh Usage", false, delegate { RefreshNow(); });
            refreshItem.Enabled = canRefresh;
            menu.Items.Add(refreshItem);
            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add(Item("Lock position", settings.Locked, delegate { settings.Locked = !settings.Locked; Changed(); }));

            ToolStripMenuItem style = new ToolStripMenuItem("Style");
            style.DropDownItems.Add(Item("Island (labels + bars)", settings.Style == "Island", delegate { settings.Style = "Island"; Changed(); }));
            style.DropDownItems.Add(Item("Number only", settings.Style == "Number", delegate { settings.Style = "Number"; Changed(); }));
            style.DropDownItems.Add(new ToolStripSeparator());
            style.DropDownItems.Add(Item("Expand on hover (reset times)", settings.ExpandOnHover, delegate { settings.ExpandOnHover = !settings.ExpandOnHover; Changed(); }));
            menu.Items.Add(style);

            ToolStripMenuItem show = new ToolStripMenuItem("Show");
            show.DropDownItems.Add(Item("Claude", showC, delegate { ToggleProvider(ProviderId.Claude, !showC); }));
            show.DropDownItems.Add(Item("Antigravity (agy)", showA, delegate { ToggleProvider(ProviderId.Antigravity, !showA); }));
            show.DropDownItems.Add(Item("System (CPU & RAM)", showS, delegate { ToggleProvider(ProviderId.System, !showS); }));
            show.DropDownItems.Add(Item("Antigravity other providers (Claude / GPT)", settings.ShowAgyModels, delegate { settings.ShowAgyModels = !settings.ShowAgyModels; Changed(); }));
            ToolStripMenuItem topRow = new ToolStripMenuItem("Top row");
            topRow.DropDownItems.Add(Item("Claude", settings.TopProvider != "Antigravity" && settings.TopProvider != "System", delegate { settings.TopProvider = "Claude"; Changed(); }));
            topRow.DropDownItems.Add(Item("Antigravity (agy)", settings.TopProvider == "Antigravity", delegate { settings.TopProvider = "Antigravity"; Changed(); }));
            topRow.DropDownItems.Add(Item("System (CPU & RAM)", settings.TopProvider == "System", delegate { settings.TopProvider = "System"; Changed(); }));
            show.DropDownItems.Add(topRow);
            show.DropDownItems.Add(new ToolStripSeparator());
            show.DropDownItems.Add(Item("Session limit (5h)", settings.ShowSession, delegate { settings.ShowSession = !settings.ShowSession; Changed(); }));
            show.DropDownItems.Add(Item("Weekly limit (7d)", settings.ShowWeekly, delegate { settings.ShowWeekly = !settings.ShowWeekly; Changed(); }));
            show.DropDownItems.Add(Item("Claude model-specific weekly limits", settings.ShowModels, delegate { settings.ShowModels = !settings.ShowModels; Changed(); }));
            show.DropDownItems.Add(new ToolStripSeparator());
            show.DropDownItems.Add(Item("CPU usage", settings.ShowCpu, delegate { settings.ShowCpu = !settings.ShowCpu; Changed(); }));
            show.DropDownItems.Add(Item("RAM usage", settings.ShowRam, delegate { settings.ShowRam = !settings.ShowRam; Changed(); }));
            show.DropDownItems.Add(Item("CPU & RAM graphs", settings.ShowSystemGraphs, delegate { settings.ShowSystemGraphs = !settings.ShowSystemGraphs; Changed(); }));
            show.DropDownItems.Add(new ToolStripSeparator());
            show.DropDownItems.Add(Item("Countdown labels (time until reset)", settings.CountdownLabels, delegate { settings.CountdownLabels = !settings.CountdownLabels; Changed(); }));
            show.DropDownItems.Add(Item("Hide when limits reached", settings.HideWhenLimitReached, delegate { settings.HideWhenLimitReached = !settings.HideWhenLimitReached; Changed(); }));
            menu.Items.Add(show);

            ToolStripMenuItem size = new ToolStripMenuItem("Size (" + settings.SizePercent + "%)");
            Panel sizePanel = new Panel();
            sizePanel.Size = new Size(214, 32);
            sizePanel.BackColor = Color.Transparent;
            TrackBar sizeTrack = new TrackBar();
            sizeTrack.Minimum = 50;
            sizeTrack.Maximum = 200;
            sizeTrack.Value = Math.Max(50, Math.Min(200, settings.SizePercent));
            sizeTrack.TickStyle = TickStyle.None;
            sizeTrack.SmallChange = 5;
            sizeTrack.LargeChange = 10;
            sizeTrack.AutoSize = false;
            sizeTrack.Location = new Point(6, 4);
            sizeTrack.Size = new Size(154, 24);
            Label sizeLbl = new Label();
            sizeLbl.Text = settings.SizePercent + "%";
            sizeLbl.Location = new Point(162, 0);
            sizeLbl.Size = new Size(46, 32);
            sizeLbl.TextAlign = ContentAlignment.MiddleRight;
            sizeTrack.ValueChanged += delegate
            {
                settings.SizePercent = sizeTrack.Value;
                sizeLbl.Text = sizeTrack.Value + "%";
                size.Text = "Size (" + sizeTrack.Value + "%)";
                Render();
            };
            sizeTrack.MouseUp += delegate { settings.Save(); };
            size.DropDownClosed += delegate { settings.Save(); };
            sizePanel.Controls.Add(sizeTrack);
            sizePanel.Controls.Add(sizeLbl);
            ToolStripControlHost sizeHost = new ToolStripControlHost(sizePanel);
            sizeHost.Padding = Padding.Empty;
            sizeHost.Margin = Padding.Empty;
            size.DropDownItems.Add(sizeHost);
            size.DropDownItems.Add(new ToolStripSeparator());
            size.DropDownItems.Add(Item("Reset (100%)", settings.SizePercent == 100, delegate
            {
                settings.SizePercent = 100;
                Changed();
            }));
            menu.Items.Add(size);

            ToolStripMenuItem op = new ToolStripMenuItem("Opacity");
            foreach (int o in new[] { 100, 90, 75, 60, 40 })
            {
                int v = o;
                op.DropDownItems.Add(Item(o + "%", settings.Opacity == o, delegate { settings.Opacity = v; Changed(); }));
            }
            menu.Items.Add(op);

            ToolStripMenuItem every = new ToolStripMenuItem("Refresh every");
            foreach (int sec in new[] { 15, 30, 60, 120, 300, 600, 720, 900 })
            {
                int v = sec;
                string label = sec < 60 ? (sec + " sec") : ((sec / 60) + " min");
                every.DropDownItems.Add(Item(label, settings.RefreshSeconds == sec, delegate
                {
                    settings.RefreshSeconds = v;
                    settings.Save();
                    DateTime now = DateTime.UtcNow;
                    if (ProviderEnabled(ProviderId.Claude))
                        ApplyEffects(ProviderId.Claude, UsageStateMachine.OnRefreshIntervalChanged(claudeState, now, v));
                    if (ProviderEnabled(ProviderId.Antigravity))
                        ApplyEffects(ProviderId.Antigravity, UsageStateMachine.OnRefreshIntervalChanged(agyState, now, v));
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
            menu.Items.Add(Item("Start with Windows", settings.StartWithWindows, delegate
            {
                settings.StartWithWindows = !settings.StartWithWindows;
                settings.HasStartWithWindows = true;
                settings.AutostartConfigured = true;
                SetAutostart(settings.StartWithWindows);
                settings.Save();
            }));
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
