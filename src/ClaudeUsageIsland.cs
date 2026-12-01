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
using System.Security.Cryptography;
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
            ServicePointManager.DefaultConnectionLimit = 8;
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
        public bool HideWhenLimitReached = false;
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
                        case "HideWhenLimitReached": if (bool.TryParse(v, out b)) s.HideWhenLimitReached = b; break;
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
                sb.AppendLine("HideWhenLimitReached=" + HideWhenLimitReached);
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

    // Last good numbers, so the pill has something to show after a reboot while the login is still expired.
    // Holds only percentages and reset times, never the token.
    static class SnapshotCache
    {
        static string FilePath { get { return Path.Combine(Settings.Dir, "last-usage.txt"); } }

        public static void Save(UsageSnapshot snap)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Fetched=" + snap.FetchedUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                foreach (UsageWindow w in snap.Windows)
                {
                    sb.AppendLine(string.Join("|", new string[] {
                        w.Key, w.Short, w.Long,
                        w.Percent.ToString("R", CultureInfo.InvariantCulture),
                        w.ResetsUtc.HasValue ? w.ResetsUtc.Value.Ticks.ToString(CultureInfo.InvariantCulture) : "" }));
                }
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }

        public static UsageSnapshot Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                UsageSnapshot snap = new UsageSnapshot();
                long ticks;
                foreach (string line in File.ReadAllLines(FilePath))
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
        EmptyWindows
    }

    class FetchOutcome
    {
        public long Generation;
        public bool Cancelled;
        public bool Success;
        public UsageSnapshot Snapshot;
        public UsageErrorKind ErrorKind;
        public int StatusCode;
        public DateTime? RetryAfterUtc;
        public string CredFingerprint;
        public DateTime? CredMtimeUtc;
    }

    class UsageState
    {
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
        const int ManualDebounceSeconds = 30;
        static readonly Random Rng = new Random();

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
            double baseSec = Math.Min(Math.Max(refreshSeconds, 120) * (double)(1 << shift), 1800.0);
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
                else baseWait = Math.Max(60.0, Math.Min(3600.0, (double)(300 << Math.Min(Math.Max(0, failures - 1), 4))));
            }
            else
            {
                baseWait = Math.Max(60.0, Math.Min(3600.0, (double)(300 << Math.Min(Math.Max(0, failures - 1), 4))));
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
            s.Phase = UsagePhase.Loading;
            fx.StartCredWatch = true;
            BeginFetch(s, fx, nowUtc, null, false, true);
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
            string localOnlyFp = authPaused ? s.LastCredFingerprint : null;
            if (authPaused) fx.StartCredWatch = true;
            BeginFetch(s, fx, nowUtc, localOnlyFp, false, !authPaused);
            if (!authPaused) fx.RenderUi = true;
            return fx;
        }

        public static StateEffects OnManualRefresh(UsageState s, DateTime nowUtc)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown || s.IsRateLimited(nowUtc)) return fx;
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

        public static StateEffects OnRefreshIntervalChanged(UsageState s, DateTime nowUtc, int newRefreshSeconds)
        {
            StateEffects fx = new StateEffects();
            if (s.ShuttingDown) return fx;
            int sec = Math.Max(120, newRefreshSeconds);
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
                fx.StartCredWatch = true;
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
            int sec = Math.Max(120, refreshSeconds);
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
                DateTime next = nowUtc.AddSeconds(Math.Max(120, refreshSeconds));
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
                s.ErrorMessage = "Sign in to Claude Code first";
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

            if (outcome.ErrorKind == UsageErrorKind.AuthExpired)
            {
                s.Phase = UsagePhase.AuthExpired;
                // Preserve last good snapshot per HANDOFF.md so the pill keeps showing numbers + "Login expired".
                s.ErrorKind = UsageErrorKind.AuthExpired;
                s.ErrorMessage = "Login expired - open Claude Code";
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
                s.ErrorMessage = "Rate limited, retrying at " + FormatRetryAt(next);
                s.ErrorBadge = "Rate limited";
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
            fx.StopCredWatch = true;
            return fx;
        }
    }

    static class UsageClient
    {
        static readonly DateTime EpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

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

        static bool ReadCredential(Func<bool> isCancelled, out string token, out DateTime? expiresUtc, out string fingerprint, out DateTime? mtimeUtc, out UsageErrorKind errKind)
        {
            token = null;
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
                        if (string.IsNullOrEmpty(tok))
                        {
                            errKind = UsageErrorKind.MissingCredentials;
                            return false;
                        }
                        token = tok;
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
            if (!skipExpiryCheck && expiresUtc.HasValue && expiresUtc.Value <= DateTime.UtcNow.AddSeconds(30))
            {
                res.ErrorKind = UsageErrorKind.AuthExpired;
                return res;
            }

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
                    req.UserAgent = "claude-usage-island/1.0";
                    req.Headers["Authorization"] = "Bearer " + token;
                    req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                    registerRequest(req);
                    if (isCancelled()) { res.Cancelled = true; return res; }

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                        body = sr.ReadToEnd();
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
                            if (code == 429)
                            {
                                res.ErrorKind = UsageErrorKind.RateLimited;
                                res.RetryAfterUtc = ParseRetryAfterUtc(r.Headers["Retry-After"], DateTime.UtcNow);
                                return res;
                            }
                            if (code == 401 || code == 403)
                            {
                                if (httpAttempt == 0)
                                {
                                    string nTok, nFp;
                                    DateTime? nExp, nMtime;
                                    UsageErrorKind nErr;
                                    if (ReadCredential(isCancelled, out nTok, out nExp, out nFp, out nMtime, out nErr)
                                        && nFp != fp
                                        && (!nExp.HasValue || nExp.Value > DateTime.UtcNow.AddSeconds(30)))
                                    {
                                        token = nTok;
                                        fp = nFp;
                                        res.CredFingerprint = nFp;
                                        res.CredMtimeUtc = nMtime;
                                        continue;
                                    }
                                    if (isCancelled()) { res.Cancelled = true; return res; }
                                }
                                res.ErrorKind = UsageErrorKind.AuthExpired;
                                return res;
                            }
                            res.ErrorKind = UsageErrorKind.ServerError;
                            res.StatusCode = code;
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
        UsageState state = new UsageState();
        bool hovered, dragging, pendingRender, pillHidden;
        int hoverTicks;
        float dpi = 1f;

        readonly object reqLock = new object();
        HttpWebRequest activeRequest;
        long activeRequestGen;

        System.Windows.Forms.Timer pollTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer credDebounceTimer = new System.Windows.Forms.Timer();
        System.Windows.Forms.Timer resetUiTimer = new System.Windows.Forms.Timer();
        FileSystemWatcher credWatcher;
        NotifyIcon tray = new NotifyIcon();
        ContextMenuStrip menu = new ContextMenuStrip();
        Icon trayIcon;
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
            state.Snapshot = SnapshotCache.Load();

            menu.Items.Add("Loading...");
            menu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) { BuildMenu(); e.Cancel = false; };

            tray.ContextMenuStrip = menu;
            tray.Text = "Claude usage";
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) RefreshNow(); };
            UpdateTray();

            pollTimer.Tick += delegate
            {
                pollTimer.Stop();
                ApplyEffects(UsageStateMachine.OnPollTimerFired(state, DateTime.UtcNow));
            };
            uiTimer.Interval = 30000;
            uiTimer.Tick += delegate { ApplyEffects(UsageStateMachine.OnUiClockTick()); };
            hoverTimer.Interval = 120;
            hoverTimer.Tick += delegate { CheckHover(); };
            credDebounceTimer.Interval = 300;
            credDebounceTimer.Tick += delegate
            {
                credDebounceTimer.Stop();
                ApplyEffects(UsageStateMachine.OnCredentialsChanged(state, DateTime.UtcNow));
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
            // Start with Windows is on by default; after the first run, respect whatever the user chose.
            if (!settings.AutostartConfigured)
            {
                SetAutostart(true);
                settings.AutostartConfigured = true;
                settings.Save();
            }
            else if (IsAutostart()) SetAutostart(true); // keeps the registered path current if the exe was moved
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            ApplyEffects(UsageStateMachine.OnAppLaunched(state, DateTime.UtcNow));
            uiTimer.Start();
            hoverTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            ApplyEffects(UsageStateMachine.OnShutdown(state));
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            pollTimer.Dispose();
            uiTimer.Dispose();
            hoverTimer.Dispose();
            credDebounceTimer.Dispose();
            resetUiTimer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            if (trayIcon != null) { trayIcon.Dispose(); trayIcon = null; }
            if (trayIconHandle != IntPtr.Zero) { DestroyIcon(trayIconHandle); trayIconHandle = IntPtr.Zero; }
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------ data & state machine shell
        void RefreshNow()
        {
            ApplyEffects(UsageStateMachine.OnManualRefresh(state, DateTime.UtcNow));
        }

        void PostToUi(MethodInvoker action)
        {
            if (state.ShuttingDown || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch { }
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            PostToUi(delegate
            {
                if (!state.ShuttingDown && !IsDisposed)
                    ApplyEffects(UsageStateMachine.OnSystemWake(state, DateTime.UtcNow, settings.RefreshSeconds));
            });
        }

        void EnsureCredWatcher()
        {
            if (state.ShuttingDown || credWatcher != null) return;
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
                        if (!state.ShuttingDown && !IsDisposed)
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
                        if (!state.ShuttingDown && !IsDisposed)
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
        }

        void StopCredWatcher()
        {
            if (credWatcher == null) return;
            try
            {
                credWatcher.EnableRaisingEvents = false;
                credWatcher.Dispose();
            }
            catch { }
            credWatcher = null;
        }

        void CancelInFlight(long gen)
        {
            HttpWebRequest toAbort = null;
            lock (reqLock)
            {
                if (activeRequestGen == gen)
                {
                    activeRequestGen = 0;
                    toAbort = activeRequest;
                    activeRequest = null;
                }
            }
            if (toAbort != null)
            {
                try { toAbort.Abort(); }
                catch { }
            }
        }

        void StartWorkerFetch(long gen, string localOnlyFp, bool skipExpiryCheck)
        {
            lock (reqLock)
            {
                activeRequestGen = gen;
                activeRequest = null;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                Func<bool> isCancelled = delegate
                {
                    if (state.ShuttingDown) return true;
                    lock (reqLock) { return activeRequestGen != gen; }
                };
                Action<HttpWebRequest> registerReq = delegate(HttpWebRequest req)
                {
                    bool abortNow = false;
                    lock (reqLock)
                    {
                        if (req == null)
                        {
                            if (activeRequestGen == gen) activeRequest = null;
                        }
                        else if (activeRequestGen == gen && !state.ShuttingDown)
                        {
                            activeRequest = req;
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

                FetchOutcome outcome = UsageClient.Fetch(gen, localOnlyFp, skipExpiryCheck, isCancelled, registerReq);
                PostToUi(delegate
                {
                    if (!state.ShuttingDown && !IsDisposed)
                    {
                        ApplyEffects(UsageStateMachine.OnFetchCompleted(state, DateTime.UtcNow, settings.RefreshSeconds, outcome));
                        if (outcome.Success && outcome.Snapshot != null && state.Snapshot == outcome.Snapshot) SnapshotCache.Save(outcome.Snapshot);
                    }
                });
            });
        }

        void ApplyEffects(StateEffects fx)
        {
            if (fx == null) return;
            if (fx.CancelInFlight) CancelInFlight(fx.CancelGeneration);
            if (fx.StopAllTimers)
            {
                pollTimer.Stop();
                uiTimer.Stop();
                hoverTimer.Stop();
                credDebounceTimer.Stop();
                resetUiTimer.Stop();
            }
            else if (fx.StopPollTimer)
            {
                pollTimer.Stop();
            }
            if (fx.StopCredWatch) StopCredWatcher();
            if (fx.StartCredWatch) EnsureCredWatcher();
            if (fx.SchedulePollAtUtc.HasValue && !state.ShuttingDown)
            {
                double ms = (fx.SchedulePollAtUtc.Value - DateTime.UtcNow).TotalMilliseconds;
                int interval = (int)Math.Max(100.0, Math.Min((double)int.MaxValue, Math.Ceiling(ms)));
                pollTimer.Stop();
                pollTimer.Interval = interval;
                pollTimer.Start();
            }
            if (fx.StartFetch && !state.ShuttingDown)
            {
                StartWorkerFetch(fx.FetchGeneration, fx.LocalOnlyFingerprint, fx.SkipExpiryCheck);
            }
            if (fx.RenderUi && !state.ShuttingDown)
            {
                Render();
                UpdateTray();
            }
            if (fx.KeepOnTop && !state.ShuttingDown) KeepOnTop();
        }

        List<UsageWindow> VisibleWindows()
        {
            List<UsageWindow> list = new List<UsageWindow>();
            if (state.Snapshot == null) return list;
            foreach (UsageWindow w in state.Snapshot.Windows)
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

        // Lays out (and optionally draws) the island. Returns its size.
        Size PaintIsland(Graphics g, bool expanded, bool draw)
        {
            float s = UiScale;
            List<UsageWindow> wins = VisibleWindows();
            bool island = expanded || settings.Style == "Island";
            // While the login is expired (e.g. after a reboot, until Claude Code/OpenCode renews it), show the last
            // numbers dimmed with no badge; the menu and tray tooltip still say why.
            bool quiet = state.Phase == UsagePhase.AuthExpired && state.Snapshot != null;
            bool stale = state.Snapshot != null && state.ErrorBadge != null && !quiet;
            int alpha = quiet ? 115 : 255;
            Color dim = Color.FromArgb(alpha, DimColor), track = Color.FromArgb(alpha, TrackColor);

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
                    string msg = state.ErrorMessage ?? (state.Snapshot == null ? "Claude usage..." : "Nothing selected");
                    Color mc = state.ErrorMessage != null ? Amber : TextColor;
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
                        // A window whose reset time has passed (e.g. overnight, shown from the cache) starts again at 0%.
                        bool wasReset = w.ResetsUtc.HasValue && w.ResetsUtc.Value <= DateTime.UtcNow;
                        double percent = wasReset ? 0 : w.Percent;
                        Color c = Color.FromArgb(alpha, ColorFor(percent));
                        string pct = Pct(percent);
                        float startX = x;
                        string countdown = null;
                        if (settings.CountdownLabels && w.ResetsUtc.HasValue && !wasReset)
                        {
                            if (w.Key == "five_hour") countdown = ResetTime(w.ResetsUtc.Value);
                            else if (w.Key == "seven_day") countdown = Countdown(w.ResetsUtc.Value);
                        }
                        if (island)
                        {
                            string label = countdown ?? w.Short;
                            float lw = g.MeasureString(label, fLabel, PointF.Empty, sf).Width;
                            float bw = 34f * s, bh = 5f * s;
                            float pw = g.MeasureString(pct, fPct, PointF.Empty, sf).Width;
                            float lx = x, bx = x + lw + 6f * s, px = bx + bw + 6f * s;
                            float rowW = px + pw - x;
                            double frac = Math.Max(0, Math.Min(1, percent / 100.0));
                            ops.Add(delegate(Graphics gg)
                            {
                                using (SolidBrush b = new SolidBrush(dim)) gg.DrawString(label, fLabel, b, new RectangleF(lx, cy1 - 10f * s, lw + 4, 20f * s), sf);
                                using (GraphicsPath tp = Rounded(new RectangleF(bx, cy1 - bh / 2, bw, bh), bh / 2))
                                using (SolidBrush tb = new SolidBrush(track)) gg.FillPath(tb, tp);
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
                                string sub;
                                if (!w.ResetsUtc.HasValue) sub = w.Long;
                                else if (w.Key == "five_hour") sub = w.ResetsUtc.Value <= DateTime.UtcNow ? "resets now" : "resets at " + ResetTime(w.ResetsUtc.Value);
                                else sub = "resets in " + Until(w.ResetsUtc);
                                if (w.Key != "five_hour" && w.Key != "seven_day") sub = w.Long.Replace("Weekly ", "") + " - " + sub;
                                float sw = g.MeasureString(sub, fSmall, PointF.Empty, sf).Width;
                                float sx = x;
                                ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(dim)) gg.DrawString(sub, fSmall, b, new RectangleF(sx, cy2 - 8f * s, sw + 4, 16f * s), sf); });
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
                                ops.Add(delegate(Graphics gg) { using (SolidBrush b = new SolidBrush(dim)) gg.DrawString(countdown, fLabel, b, new RectangleF(cx, 0, cw + 4, hh), sf); });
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
                        string note = state.ErrorBadge;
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

        static bool IsReset(UsageWindow w, DateTime nowUtc)
        {
            return w.ResetsUtc.HasValue && w.ResetsUtc.Value <= nowUtc;
        }

        static double EffectivePercent(UsageWindow w, DateTime nowUtc)
        {
            return IsReset(w, nowUtc) ? 0 : w.Percent;
        }

        bool LimitsReached(DateTime nowUtc, out DateTime? nextResetUtc)
        {
            nextResetUtc = null;
            if (!settings.HideWhenLimitReached) return false;
            List<UsageWindow> wins = VisibleWindows();
            if (wins.Count == 0) return false;
            bool reached = false;
            foreach (UsageWindow w in wins)
            {
                if (!IsReset(w, nowUtc) && w.Percent >= 100.0)
                {
                    reached = true;
                    if (w.ResetsUtc.HasValue && (!nextResetUtc.HasValue || w.ResetsUtc.Value < nextResetUtc.Value))
                        nextResetUtc = w.ResetsUtc.Value;
                }
            }
            return reached;
        }

        void Render()
        {
            if (state.ShuttingDown || IsDisposed || !IsHandleCreated) return;
            if (dragging) { pendingRender = true; return; }

            DateTime nowUtc = DateTime.UtcNow;
            DateTime? nextResetUtc;
            if (LimitsReached(nowUtc, out nextResetUtc))
            {
                hovered = false;
                hoverTicks = 0;
                if (!pillHidden)
                {
                    pillHidden = true;
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0080);
                }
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
                return;
            }

            resetUiTimer.Stop();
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
            // Caption right-click (from the drag trick) -> our menu instead of the system menu.
            // The menu only closes on an outside click if our app is in the foreground, and WS_EX_NOACTIVATE prevents that.
            if (m.Msg == 0x7B /*WM_CONTEXTMENU*/) { SetForegroundWindow(Handle); menu.Show(Cursor.Position); return; }
            if (m.Msg == 0xA3 /*WM_NCLBUTTONDBLCLK*/) return;
            base.WndProc(ref m);
        }

        void CheckHover()
        {
            if (dragging || pillHidden) return;
            bool over = WindowRect().Contains(Cursor.Position);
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
        void UpdateTray()
        {
            if (state.ShuttingDown || IsDisposed) return;
            DateTime nowUtc = DateTime.UtcNow;
            UsageWindow session = null;
            UsageWindow weekly = null;
            if (state.Snapshot != null)
            {
                foreach (UsageWindow w in state.Snapshot.Windows)
                {
                    if (w.Key == "five_hour") session = w;
                    else if (w.Key == "seven_day") weekly = w;
                }
            }

            // NotifyIcon.Text has a hard 63-char limit; ensure any active error badge isn't clipped off.
            string tip;
            if (state.Snapshot == null)
            {
                tip = state.ErrorMessage ?? "Claude usage";
            }
            else if (state.ErrorBadge != null)
            {
                string head = session != null ? "5h " + Pct(EffectivePercent(session, nowUtc)) : "Claude";
                string withErr = head + " - " + state.ErrorBadge;
                if (weekly != null)
                {
                    string both = head + ", 7d " + Pct(EffectivePercent(weekly, nowUtc)) + " - " + state.ErrorBadge;
                    tip = both.Length <= 63 ? both : withErr;
                }
                else tip = withErr;
            }
            else
            {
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
                tip = sb.Length == 0 ? "Claude usage" : sb.ToString();
            }
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;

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
                        double sPct = EffectivePercent(session, nowUtc);
                        float sweep = (float)(Math.Max(0, Math.Min(100, sPct)) * 3.6);
                        if (sweep > 0)
                            using (Pen arc = new Pen(ColorFor(sPct), 5f)) g.DrawArc(arc, 5, 5, 22, 22, -90, Math.Max(sweep, 8));
                        if (state.ErrorBadge != null)
                        {
                            using (SolidBrush badge = new SolidBrush(Amber)) g.FillEllipse(badge, 21, 21, 9, 9);
                        }
                    }
                    else
                    {
                        using (SolidBrush b = new SolidBrush(state.ErrorMessage != null ? Amber : Accent)) g.FillEllipse(b, 12, 12, 8, 8);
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

        void BuildMenu()
        {
            menu.Items.Clear();
            DateTime nowUtc = DateTime.UtcNow;

            string statusText;
            if (state.Snapshot != null)
            {
                statusText = "Updated " + FormatAgo(state.Snapshot.FetchedUtc, nowUtc);
                if (state.ErrorMessage != null)
                {
                    statusText += "  -  " + state.ErrorMessage;
                    if (state.Phase == UsagePhase.StaleBackoff)
                    {
                        string retryIn = FormatRetryIn(state.NextFetchUtc, nowUtc);
                        if (retryIn != null) statusText += " (retry in " + retryIn + ")";
                    }
                }
                else if (state.IsFetching)
                {
                    statusText += "  -  Refreshing...";
                }
            }
            else
            {
                statusText = state.ErrorMessage ?? "Loading usage...";
                if (state.Phase == UsagePhase.StaleBackoff)
                {
                    string retryIn = FormatRetryIn(state.NextFetchUtc, nowUtc);
                    if (retryIn != null) statusText += " (retry in " + retryIn + ")";
                }
            }
            ToolStripMenuItem info = new ToolStripMenuItem(statusText);
            info.Enabled = false;
            menu.Items.Add(info);

            ToolStripMenuItem refreshItem = Item("Refresh now", false, delegate { RefreshNow(); });
            refreshItem.Enabled = !state.IsRateLimited(nowUtc);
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
            show.DropDownItems.Add(Item("Session limit (5h)", settings.ShowSession, delegate { settings.ShowSession = !settings.ShowSession; Changed(); }));
            show.DropDownItems.Add(Item("Weekly limit (7d)", settings.ShowWeekly, delegate { settings.ShowWeekly = !settings.ShowWeekly; Changed(); }));
            show.DropDownItems.Add(Item("Model-specific weekly limits (when reported)", settings.ShowModels, delegate { settings.ShowModels = !settings.ShowModels; Changed(); }));
            show.DropDownItems.Add(new ToolStripSeparator());
            show.DropDownItems.Add(Item("Countdown labels (time until reset)", settings.CountdownLabels, delegate { settings.CountdownLabels = !settings.CountdownLabels; Changed(); }));
            show.DropDownItems.Add(Item("Hide when limits reached", settings.HideWhenLimitReached, delegate { settings.HideWhenLimitReached = !settings.HideWhenLimitReached; Changed(); }));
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
                    settings.Save();
                    ApplyEffects(UsageStateMachine.OnRefreshIntervalChanged(state, DateTime.UtcNow, v));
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
