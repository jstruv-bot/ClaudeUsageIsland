// Claude Usage Island for macOS - a tiny always-on-top overlay showing your Claude usage limits.
// Reads the Claude Code login (read-only) from the "Claude Code-credentials" Keychain item, falling back to
// ~/.claude/.credentials.json, and polls https://api.anthropic.com/api/oauth/usage.

import AppKit
import CryptoKit
import ServiceManagement

// MARK: - Settings

final class Settings {
    private let d = UserDefaults.standard

    init() {
        d.register(defaults: [
            "Style": "Island",
            "ShowSession": true, "ShowWeekly": true, "ShowModels": true, "ShowAgyModels": false,
            "ShowClaude": true, "TopProvider": "Claude",
            "Opacity": 95, "RefreshSeconds": 300,
            "ClickThrough": false, "ExpandOnHover": true, "Locked": false, "CountdownLabels": false,
            "HideWhenLimitReached": false,
        ])
    }

    var style: String { get { d.string(forKey: "Style") ?? "Island" } set { d.set(newValue, forKey: "Style") } }
    var sizePercent: Int {
        get {
            if let num = d.object(forKey: "SizePercent") as? NSNumber {
                return max(50, min(200, num.intValue))
            }
            if let legacy = d.string(forKey: "Size") {
                if legacy == "Small" { return 85 }
                if legacy == "Large" { return 130 }
            }
            return 100
        }
        set { d.set(max(50, min(200, newValue)), forKey: "SizePercent") }
    }
    var showSession: Bool { get { d.bool(forKey: "ShowSession") } set { d.set(newValue, forKey: "ShowSession") } }
    var showWeekly: Bool { get { d.bool(forKey: "ShowWeekly") } set { d.set(newValue, forKey: "ShowWeekly") } }
    var showModels: Bool { get { d.bool(forKey: "ShowModels") } set { d.set(newValue, forKey: "ShowModels") } }
    var showAgyModels: Bool { get { d.bool(forKey: "ShowAgyModels") } set { d.set(newValue, forKey: "ShowAgyModels") } }
    var showClaude: Bool { get { d.bool(forKey: "ShowClaude") } set { d.set(newValue, forKey: "ShowClaude") } }
    var topProvider: String {
        get { d.string(forKey: "TopProvider") == "Antigravity" ? "Antigravity" : "Claude" }
        set { d.set(newValue == "Antigravity" ? "Antigravity" : "Claude", forKey: "TopProvider") }
    }
    var showAntigravity: Bool? {
        get { d.object(forKey: "ShowAntigravity") as? Bool }
        set {
            if let v = newValue { d.set(v, forKey: "ShowAntigravity") }
            else { d.removeObject(forKey: "ShowAntigravity") }
        }
    }
    func effectiveShowAntigravity() -> Bool { showAntigravity ?? (AgyClient.resolveBinary() != nil) }
    var opacity: Int { get { max(20, min(100, d.integer(forKey: "Opacity"))) } set { d.set(newValue, forKey: "Opacity") } }
    var refreshSeconds: Int { get { max(120, d.integer(forKey: "RefreshSeconds")) } set { d.set(newValue, forKey: "RefreshSeconds") } }
    var clickThrough: Bool { get { d.bool(forKey: "ClickThrough") } set { d.set(newValue, forKey: "ClickThrough") } }
    var expandOnHover: Bool { get { d.bool(forKey: "ExpandOnHover") } set { d.set(newValue, forKey: "ExpandOnHover") } }
    var locked: Bool { get { d.bool(forKey: "Locked") } set { d.set(newValue, forKey: "Locked") } }
    var countdownLabels: Bool { get { d.bool(forKey: "CountdownLabels") } set { d.set(newValue, forKey: "CountdownLabels") } }
    var hideWhenLimitReached: Bool { get { d.bool(forKey: "HideWhenLimitReached") } set { d.set(newValue, forKey: "HideWhenLimitReached") } }
    var autostartConfigured: Bool { get { d.bool(forKey: "AutostartConfigured") } set { d.set(newValue, forKey: "AutostartConfigured") } }
    var openAtLogin: Bool? {
        get { d.object(forKey: "OpenAtLogin") as? Bool }
        set {
            if let v = newValue { d.set(v, forKey: "OpenAtLogin") }
            else { d.removeObject(forKey: "OpenAtLogin") }
        }
    }

    // Anchor point of the collapsed pill: its left/center/right edge (by screen third) and top/bottom edge (by half).
    var position: NSPoint? {
        get {
            guard d.object(forKey: "PosX") != nil, d.object(forKey: "PosY") != nil else { return nil }
            return NSPoint(x: d.double(forKey: "PosX"), y: d.double(forKey: "PosY"))
        }
        set {
            if let p = newValue {
                d.set(Double(p.x), forKey: "PosX")
                d.set(Double(p.y), forKey: "PosY")
            } else {
                d.removeObject(forKey: "PosX")
                d.removeObject(forKey: "PosY")
            }
        }
    }
}

// MARK: - Usage API

enum ProviderId {
    case claude
    case antigravity
}

struct ProviderProfile {
    let id: ProviderId
    let name: String
    let usesCredWatcher: Bool
    let loadingMessage: String
    let missingAuthMessage: String
    let expiredAuthMessage: String
    let missingBinaryMessage: String?
    let missingBinaryBadge: String?

    static let claude = ProviderProfile(
        id: .claude, name: "Claude", usesCredWatcher: true,
        loadingMessage: "Claude usage...",
        missingAuthMessage: "Sign in to Claude Code first",
        expiredAuthMessage: "Login expired - open Claude Code",
        missingBinaryMessage: nil, missingBinaryBadge: nil)

    static let antigravity = ProviderProfile(
        id: .antigravity, name: "Antigravity", usesCredWatcher: false,
        loadingMessage: "Antigravity usage...",
        missingAuthMessage: "Sign in to Antigravity (agy)",
        expiredAuthMessage: "agy login expired",
        missingBinaryMessage: "agy CLI not found",
        missingBinaryBadge: "No agy")
}

struct UsageWindow {
    let key: String
    let short: String
    let long: String
    let percent: Double
    let resets: Date?
}

struct Snapshot {
    var windows: [UsageWindow]
    var fetched: Date
}

// Last good numbers, so the pill has something to show after a restart while the login is still expired.
// Holds only percentages and reset times, never the token.
enum SnapshotCache {
    private static func key(for provider: ProviderId) -> String {
        provider == .antigravity ? "LastUsageAgy" : "LastUsage"
    }

    static func save(_ provider: ProviderId, _ snap: Snapshot) {
        let wins: [[String: Any]] = snap.windows.map { w in
            var d: [String: Any] = ["key": w.key, "short": w.short, "long": w.long, "percent": w.percent]
            if let r = w.resets { d["resets"] = r.timeIntervalSince1970 }
            return d
        }
        UserDefaults.standard.set(["fetched": snap.fetched.timeIntervalSince1970, "windows": wins], forKey: key(for: provider))
    }

    static func load(_ provider: ProviderId) -> Snapshot? {
        guard let d = UserDefaults.standard.dictionary(forKey: key(for: provider)),
              let fetched = d["fetched"] as? Double,
              let raw = d["windows"] as? [[String: Any]] else { return nil }
        let wins: [UsageWindow] = raw.compactMap { w in
            guard let k = w["key"] as? String, let sh = w["short"] as? String, let lo = w["long"] as? String,
                  let p = w["percent"] as? Double else { return nil }
            let r = (w["resets"] as? Double).map { Date(timeIntervalSince1970: $0) }
            return UsageWindow(key: k, short: sh, long: lo, percent: p, resets: r)
        }
        return wins.isEmpty ? nil : Snapshot(windows: wins, fetched: Date(timeIntervalSince1970: fetched))
    }
}

// MARK: - State Machine

enum UsagePhase {
    case loading
    case healthy
    case staleBackoff
    case rateLimited
    case authExpired
    case unauthenticated
}

enum UsageErrorKind {
    case none
    case missingCredentials
    case credentialBusy
    case keychainLocked
    case authExpired
    case rateLimited
    case serverError
    case offline
    case parseError
    case emptyWindows
    case binaryNotFound
    case timedOut
    case cliError
}

struct FetchOutcome {
    var generation: UInt64
    var cancelled: Bool = false
    var success: Bool = false
    var snapshot: Snapshot? = nil
    var errorKind: UsageErrorKind = .none
    var statusCode: Int = 0
    var errorDetail: String? = nil
    var retryAfterUtc: Date? = nil
    var credFingerprint: String? = nil
    var credMtimeUtc: Date? = nil
}

struct UsageState {
    let profile: ProviderProfile
    var phase: UsagePhase = .loading
    var snapshot: Snapshot? = nil
    var errorKind: UsageErrorKind = .none
    var errorMessage: String? = nil
    var errorBadge: String? = nil
    var consecutiveFailures: Int = 0
    var rateLimitStreak: Int = 0
    var nextGeneration: UInt64 = 0
    var inFlightGeneration: UInt64 = 0
    var nextFetchUtc: Date? = nil
    var retryAfterUtc: Date? = nil
    var lastRequestUtc: Date? = nil
    var lastSuccessUtc: Date? = nil
    var lastCredFingerprint: String? = nil
    var lastCredMtimeUtc: Date? = nil
    var shuttingDown: Bool = false

    init(profile: ProviderProfile) {
        self.profile = profile
    }

    var isFetching: Bool { inFlightGeneration != 0 }

    func isRateLimited(_ nowUtc: Date) -> Bool {
        phase == .rateLimited && retryAfterUtc.map { nowUtc < $0 } ?? false
    }
}

struct StateEffects {
    var cancelInFlight: Bool = false
    var cancelGeneration: UInt64 = 0
    var startFetch: Bool = false
    var fetchGeneration: UInt64 = 0
    var localOnlyFingerprint: String? = nil
    var skipExpiryCheck: Bool = false
    var stopPollTimer: Bool = false
    var schedulePollAtUtc: Date? = nil
    var startCredWatch: Bool = false
    var stopAllTimers: Bool = false
    var stopCredWatch: Bool = false
    var renderUi: Bool = false
}

enum UsageStateMachine {
    static let authSafetyPollSeconds: TimeInterval = 300
    static let manualDebounceSeconds: TimeInterval = 30

    private static func beginFetch(_ s: inout UsageState, _ fx: inout StateEffects, nowUtc: Date, localOnlyFp: String?, skipExpiryCheck: Bool, countAsRequest: Bool) {
        if s.inFlightGeneration != 0 {
            fx.cancelInFlight = true
            fx.cancelGeneration = s.inFlightGeneration
        }
        s.nextGeneration &+= 1
        s.inFlightGeneration = s.nextGeneration
        s.nextFetchUtc = nil
        if countAsRequest { s.lastRequestUtc = nowUtc }
        fx.stopPollTimer = true
        fx.startFetch = true
        fx.fetchGeneration = s.inFlightGeneration
        fx.localOnlyFingerprint = localOnlyFp
        fx.skipExpiryCheck = skipExpiryCheck
    }

    private static func nextTransientBackoffSeconds(failures: Int, refreshSeconds: Int) -> TimeInterval {
        let shift = min(max(0, failures - 1), 4)
        let baseSec = min(Double(max(refreshSeconds, 120) * (1 << shift)), 1800.0)
        let jitter = Double.random(in: 0.85...1.15)
        return max(30.0, baseSec * jitter)
    }

    private static func nextRateLimitWaitSeconds(failures: Int, retryAfterUtc: Date?, nowUtc: Date) -> (TimeInterval, Date) {
        let baseWait: TimeInterval
        if let ra = retryAfterUtc {
            let raw = ra.timeIntervalSince(nowUtc)
            if raw > 0 { baseWait = max(60.0, min(3600.0, raw)) }
            else { baseWait = max(60.0, min(3600.0, Double(300 << min(max(0, failures - 1), 4)))) }
        } else {
            baseWait = max(60.0, min(3600.0, Double(300 << min(max(0, failures - 1), 4))))
        }
        let floorUtc = nowUtc.addingTimeInterval(baseWait)
        let jitter = Double.random(in: 1.0...5.0)
        return (baseWait + jitter, floorUtc)
    }

    static func formatRetryAt(_ date: Date) -> String {
        let f = DateFormatter()
        f.dateStyle = .none
        f.timeStyle = .short
        return f.string(from: date)
    }

    static func onAppLaunched(_ s: inout UsageState, nowUtc: Date) -> StateEffects {
        var fx = StateEffects()
        s.shuttingDown = false
        if s.profile.usesCredWatcher { fx.startCredWatch = true }
        if s.isRateLimited(nowUtc) {
            fx.schedulePollAtUtc = s.nextFetchUtc ?? s.retryAfterUtc
            fx.renderUi = true
            return fx
        }
        s.phase = .loading
        beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: true)
        fx.renderUi = true
        return fx
    }

    static func onProviderDisabled(_ s: inout UsageState) -> StateEffects {
        var fx = StateEffects()
        if s.inFlightGeneration != 0 {
            fx.cancelInFlight = true
            fx.cancelGeneration = s.inFlightGeneration
            s.inFlightGeneration = 0
        }
        s.nextFetchUtc = nil
        fx.stopPollTimer = true
        if s.profile.usesCredWatcher { fx.stopCredWatch = true }
        fx.renderUi = true
        return fx
    }

    static func onPollTimerFired(_ s: inout UsageState, nowUtc: Date) -> StateEffects {
        var fx = StateEffects()
        if s.shuttingDown || s.isFetching { return fx }
        if s.isRateLimited(nowUtc) {
            fx.schedulePollAtUtc = s.nextFetchUtc ?? s.retryAfterUtc
            return fx
        }
        let authPaused = s.phase == .authExpired || s.phase == .unauthenticated
        let localOnlyFp = (authPaused && s.profile.usesCredWatcher) ? s.lastCredFingerprint : nil
        if authPaused && s.profile.usesCredWatcher { fx.startCredWatch = true }
        beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: localOnlyFp, skipExpiryCheck: false, countAsRequest: !authPaused)
        if !authPaused { fx.renderUi = true }
        return fx
    }

    static func onManualRefresh(_ s: inout UsageState, nowUtc: Date) -> StateEffects {
        var fx = StateEffects()
        if s.shuttingDown || s.isRateLimited(nowUtc) { return fx }
        if let lastReq = s.lastRequestUtc, nowUtc.timeIntervalSince(lastReq) < manualDebounceSeconds { return fx }
        if s.snapshot == nil {
            s.phase = .loading
            s.errorKind = .none
            s.errorMessage = nil
            s.errorBadge = nil
        }
        beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: true, countAsRequest: true)
        fx.renderUi = true
        return fx
    }

    static func onRefreshIntervalChanged(_ s: inout UsageState, nowUtc: Date, newRefreshSeconds: Int) -> StateEffects {
        var fx = StateEffects()
        if s.shuttingDown { return fx }
        let sec = max(120, newRefreshSeconds)
        if s.phase == .healthy && !s.isFetching {
            let anchor = s.lastSuccessUtc ?? nowUtc
            let target = anchor.addingTimeInterval(TimeInterval(sec))
            if target <= nowUtc {
                beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: true)
            } else {
                s.nextFetchUtc = target
                fx.schedulePollAtUtc = target
            }
        }
        fx.renderUi = true
        return fx
    }

    static func onSystemWake(_ s: inout UsageState, nowUtc: Date, refreshSeconds: Int) -> StateEffects {
        var fx = StateEffects()
        if s.shuttingDown { return fx }
        if s.isRateLimited(nowUtc) {
            fx.schedulePollAtUtc = s.nextFetchUtc ?? s.retryAfterUtc
            fx.renderUi = true
            return fx
        }
        if s.phase == .authExpired || s.phase == .unauthenticated {
            if s.profile.usesCredWatcher { fx.startCredWatch = true }
            beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: false)
            fx.renderUi = true
            return fx
        }
        if s.isFetching {
            beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: true)
            fx.renderUi = true
            return fx
        }
        let sec = TimeInterval(max(120, refreshSeconds))
        if let lastOk = s.lastSuccessUtc, nowUtc.timeIntervalSince(lastOk) < sec {
            let target = lastOk.addingTimeInterval(sec)
            s.nextFetchUtc = target
            fx.schedulePollAtUtc = target
        } else {
            beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: true)
        }
        fx.renderUi = true
        return fx
    }

    static func onCredentialsChanged(_ s: inout UsageState, nowUtc: Date) -> StateEffects {
        var fx = StateEffects()
        if s.shuttingDown || s.isRateLimited(nowUtc) { return fx }
        if s.snapshot == nil {
            s.phase = .loading
            s.errorKind = .none
            s.errorMessage = nil
            s.errorBadge = nil
        }
        s.consecutiveFailures = 0
        s.retryAfterUtc = nil
        beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: true)
        fx.renderUi = true
        return fx
    }

    static func onFetchCompleted(_ s: inout UsageState, nowUtc: Date, refreshSeconds: Int, outcome: FetchOutcome) -> StateEffects {
        var fx = StateEffects()
        if s.shuttingDown || outcome.generation != s.inFlightGeneration { return fx }
        s.inFlightGeneration = 0

        if outcome.cancelled {
            fx.renderUi = true
            return fx
        }

        if outcome.success, let snap = outcome.snapshot {
            s.phase = .healthy
            s.snapshot = snap
            s.errorKind = .none
            s.errorMessage = nil
            s.errorBadge = nil
            s.consecutiveFailures = 0
            s.rateLimitStreak = 0
            s.retryAfterUtc = nil
            s.lastSuccessUtc = nowUtc
            s.lastCredFingerprint = outcome.credFingerprint
            s.lastCredMtimeUtc = outcome.credMtimeUtc
            let next = nowUtc.addingTimeInterval(TimeInterval(max(120, refreshSeconds)))
            s.nextFetchUtc = next
            fx.schedulePollAtUtc = next
            fx.renderUi = true
            return fx
        }

        switch outcome.errorKind {
        case .missingCredentials:
            s.phase = .unauthenticated
            s.snapshot = nil
            s.errorKind = .missingCredentials
            s.errorMessage = s.profile.missingAuthMessage
            s.errorBadge = "Sign in"
            s.consecutiveFailures = 0
            s.rateLimitStreak = 0
            s.retryAfterUtc = nil
            s.lastCredFingerprint = nil
            s.lastCredMtimeUtc = nil
            let next = nowUtc.addingTimeInterval(authSafetyPollSeconds)
            s.nextFetchUtc = next
            fx.schedulePollAtUtc = next
            fx.renderUi = true
            return fx

        case .binaryNotFound:
            s.phase = .unauthenticated
            s.snapshot = nil
            s.errorKind = .binaryNotFound
            s.errorMessage = s.profile.missingBinaryMessage ?? "\(s.profile.name) not found"
            s.errorBadge = s.profile.missingBinaryBadge ?? "Missing"
            s.consecutiveFailures = 0
            s.rateLimitStreak = 0
            s.retryAfterUtc = nil
            s.lastCredFingerprint = nil
            s.lastCredMtimeUtc = nil
            let next = nowUtc.addingTimeInterval(authSafetyPollSeconds)
            s.nextFetchUtc = next
            fx.schedulePollAtUtc = next
            fx.renderUi = true
            return fx

        case .authExpired:
            s.phase = .authExpired
            // Preserve last good snapshot per HANDOFF.md so the pill keeps showing numbers + "Login expired".
            s.errorKind = .authExpired
            s.errorMessage = s.profile.expiredAuthMessage
            s.errorBadge = "Login expired"
            s.consecutiveFailures = 0
            s.retryAfterUtc = nil
            if let fp = outcome.credFingerprint, !fp.isEmpty { s.lastCredFingerprint = fp }
            if let mt = outcome.credMtimeUtc { s.lastCredMtimeUtc = mt }
            let next = nowUtc.addingTimeInterval(authSafetyPollSeconds)
            s.nextFetchUtc = next
            fx.schedulePollAtUtc = next
            fx.renderUi = true
            return fx

        case .rateLimited:
            s.phase = .rateLimited
            s.rateLimitStreak += 1
            s.errorKind = .rateLimited
            let (waitSec, floorUtc) = nextRateLimitWaitSeconds(failures: s.rateLimitStreak, retryAfterUtc: outcome.retryAfterUtc, nowUtc: nowUtc)
            let next = nowUtc.addingTimeInterval(waitSec)
            s.retryAfterUtc = floorUtc
            s.nextFetchUtc = next
            s.errorMessage = "Rate limited, retrying at " + formatRetryAt(next)
            s.errorBadge = "Rate limited"
            fx.schedulePollAtUtc = next
            fx.renderUi = true
            return fx

        default:
            s.phase = .staleBackoff
            s.consecutiveFailures += 1
            s.errorKind = outcome.errorKind
            s.retryAfterUtc = nil
            switch outcome.errorKind {
            case .serverError:
                s.errorMessage = "Usage API error \(outcome.statusCode)"
                s.errorBadge = "API \(outcome.statusCode)"
            case .parseError:
                s.errorMessage = "Unexpected response"
                s.errorBadge = "Bad data"
            case .emptyWindows:
                s.errorMessage = "No limits reported"
                s.errorBadge = "No limits"
            case .credentialBusy:
                s.errorMessage = "Credentials busy, will retry"
                s.errorBadge = "Auth busy"
            case .keychainLocked:
                s.errorMessage = "Keychain locked"
                s.errorBadge = "Keychain"
            case .timedOut:
                s.errorMessage = "\(s.profile.name) timed out"
                s.errorBadge = "Timeout"
            case .cliError:
                s.errorMessage = outcome.errorDetail ?? "\(s.profile.name) error \(outcome.statusCode)"
                s.errorBadge = "agy err"
            default:
                s.errorMessage = "Offline"
                s.errorBadge = "Offline"
            }
            let next = nowUtc.addingTimeInterval(nextTransientBackoffSeconds(failures: s.consecutiveFailures, refreshSeconds: refreshSeconds))
            s.nextFetchUtc = next
            fx.schedulePollAtUtc = next
            fx.renderUi = true
            return fx
        }
    }

    static func onUiClockTick() -> StateEffects {
        var fx = StateEffects()
        fx.renderUi = true
        return fx
    }

    static func onShutdown(_ s: inout UsageState) -> StateEffects {
        var fx = StateEffects()
        s.shuttingDown = true
        if s.inFlightGeneration != 0 {
            fx.cancelInFlight = true
            fx.cancelGeneration = s.inFlightGeneration
            s.inFlightGeneration = 0
        }
        s.nextFetchUtc = nil
        fx.stopAllTimers = true
        if s.profile.usesCredWatcher { fx.stopCredWatch = true }
        return fx
    }
}

// MARK: - Usage Client

enum UsageClient {
    private static let keychainQueue = DispatchQueue(label: "io.github.jstruv-bot.ClaudeUsageIsland.keychain", qos: .utility)

    private static let session: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.timeoutIntervalForRequest = 15
        cfg.timeoutIntervalForResource = 20
        return URLSession(configuration: cfg)
    }()

    private enum KeychainReadResult {
        case ok(Data)
        case missing
        case locked
        case cancelled
    }

    private struct CredentialInfo {
        let token: String
        let expiresUtc: Date?
        let fingerprint: String
        let mtimeUtc: Date?
    }

    private final class KeychainBox: @unchecked Sendable {
        let lock = NSLock()
        var proc: Process?
        var cancelled = false
        var timedOut = false
        var done = false
    }

    static func configDir() -> String {
        if let env = ProcessInfo.processInfo.environment["CLAUDE_CONFIG_DIR"], !env.isEmpty { return env }
        return NSHomeDirectory() + "/.claude"
    }

    // For testing against a local mock server; only localhost URLs are accepted so the token can't be sent elsewhere.
    static func apiURL() -> URL {
        if let o = ProcessInfo.processInfo.environment["CLAUDE_USAGE_ISLAND_API_URL"],
           o.hasPrefix("http://127.0.0.1:") || o.hasPrefix("http://localhost:"),
           let u = URL(string: o) { return u }
        return URL(string: "https://api.anthropic.com/api/oauth/usage")!
    }

    private static func sha256Hex(_ token: String) -> String {
        SHA256.hash(data: Data(token.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    // Claude Code creates this item with /usr/bin/security, which is on the item's access list, so reading it
    // through the same tool doesn't prompt. Run on a dedicated queue with a 3s timeout so it never stalls Swift's pool.
    private static func keychainItem() async -> KeychainReadResult {
        let box = KeychainBox()
        return await withTaskCancellationHandler {
            await withCheckedContinuation { cont in
                keychainQueue.async {
                    box.lock.lock()
                    if box.cancelled || Task.isCancelled {
                        box.done = true
                        box.lock.unlock()
                        cont.resume(returning: .cancelled)
                        return
                    }
                    let p = Process()
                    p.executableURL = URL(fileURLWithPath: "/usr/bin/security")
                    p.arguments = ["find-generic-password", "-s", "Claude Code-credentials", "-w"]
                    let out = Pipe()
                    p.standardOutput = out
                    p.standardError = FileHandle.nullDevice
                    box.proc = p
                    box.lock.unlock()

                    do {
                        try p.run()
                    } catch {
                        box.lock.lock()
                        box.proc = nil
                        box.done = true
                        let wasCancelled = box.cancelled
                        box.lock.unlock()
                        cont.resume(returning: wasCancelled ? .cancelled : .missing)
                        return
                    }

                    let timeoutItem = DispatchWorkItem {
                        box.lock.lock()
                        let shouldTerminate = !box.done
                        if shouldTerminate { box.timedOut = true }
                        let proc = box.proc
                        box.lock.unlock()
                        if shouldTerminate { proc?.terminate() }
                    }
                    DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 3.0, execute: timeoutItem)

                    let data = out.fileHandleForReading.readDataToEndOfFile()
                    p.waitUntilExit()
                    timeoutItem.cancel()

                    box.lock.lock()
                    box.proc = nil
                    box.done = true
                    let wasCancelled = box.cancelled
                    let wasTimedOut = box.timedOut
                    box.lock.unlock()

                    if wasCancelled { cont.resume(returning: .cancelled) }
                    else if wasTimedOut { cont.resume(returning: .locked) }
                    else if p.terminationStatus == 0 { cont.resume(returning: .ok(data)) }
                    else { cont.resume(returning: .missing) }
                }
            }
        } onCancel: {
            box.lock.lock()
            box.cancelled = true
            let proc = box.proc
            box.lock.unlock()
            proc?.terminate()
        }
    }

    private static func decodeHexIfNeeded(_ data: Data) -> Data {
        guard let raw = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty, !raw.hasPrefix("{"), raw.count % 2 == 0 else { return data }
        var bytes = [UInt8]()
        bytes.reserveCapacity(raw.count / 2)
        var idx = raw.startIndex
        while idx < raw.endIndex {
            let next = raw.index(idx, offsetBy: 2)
            guard let b = UInt8(raw[idx..<next], radix: 16) else { return data }
            bytes.append(b)
            idx = next
        }
        let decoded = Data(bytes)
        if let s = String(data: decoded, encoding: .utf8), s.trimmingCharacters(in: .whitespacesAndNewlines).hasPrefix("{") {
            return decoded
        }
        return data
    }

    private static func parseCredentialData(_ rawData: Data, mtimeUtc: Date?) -> CredentialInfo? {
        let data = decodeHexIfNeeded(rawData)
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let oauth = root["claudeAiOauth"] as? [String: Any],
              let token = oauth["accessToken"] as? String, !token.isEmpty else { return nil }
        var expiresUtc: Date? = nil
        if let num = oauth["expiresAt"] as? NSNumber, CFGetTypeID(num as CFTypeRef) != CFBooleanGetTypeID() {
            let ms = num.doubleValue
            if ms > 1_000_000_000_000 { expiresUtc = Date(timeIntervalSince1970: ms / 1000.0) }
            else if ms > 1_000_000_000 { expiresUtc = Date(timeIntervalSince1970: ms) }
        }
        return CredentialInfo(token: token, expiresUtc: expiresUtc, fingerprint: sha256Hex(token), mtimeUtc: mtimeUtc)
    }

    private static func readFileCredential() async -> (CredentialInfo?, UsageErrorKind) {
        let path = configDir() + "/.credentials.json"
        let fm = FileManager.default
        if !fm.fileExists(atPath: path) { return (nil, .missingCredentials) }

        let backoffNs: [UInt64] = [50_000_000, 100_000_000, 200_000_000]
        for attempt in 0..<3 {
            if Task.isCancelled { return (nil, .missingCredentials) }
            if !fm.fileExists(atPath: path) { return (nil, .missingCredentials) }
            let mtime = (try? fm.attributesOfItem(atPath: path)[.modificationDate]) as? Date
            if let data = fm.contents(atPath: path), !data.isEmpty {
                if let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] {
                    if let info = parseCredentialData(data, mtimeUtc: mtime) { return (info, .none) }
                    if root["claudeAiOauth"] == nil || (root["claudeAiOauth"] as? [String: Any])?["accessToken"] == nil {
                        return (nil, .missingCredentials)
                    }
                }
            }
            if attempt < 2 { try? await Task.sleep(nanoseconds: backoffNs[attempt]) }
        }
        return (nil, .credentialBusy)
    }

    private static func loadCredential() async -> (CredentialInfo?, UsageErrorKind) {
        let customDir = ProcessInfo.processInfo.environment["CLAUDE_CONFIG_DIR"].map { !$0.isEmpty } ?? false
        let (fileInfo, fileErr) = await readFileCredential()
        if Task.isCancelled { return (nil, .missingCredentials) }
        if customDir { return (fileInfo, fileErr) }

        let kcResult = await keychainItem()
        if Task.isCancelled { return (nil, .missingCredentials) }

        var kcInfo: CredentialInfo? = nil
        var kcLocked = false
        switch kcResult {
        case .ok(let data): kcInfo = parseCredentialData(data, mtimeUtc: nil)
        case .locked: kcLocked = true
        case .missing, .cancelled: break
        }

        if let kc = kcInfo, let fi = fileInfo {
            switch (kc.expiresUtc, fi.expiresUtc) {
            case let (k?, f?): return (f > k ? fi : kc, .none)
            case (nil, .some): return (fi, .none)
            case (.some, nil): return (kc, .none)
            case (nil, nil): return (kc, .none)
            }
        }
        if let kc = kcInfo { return (kc, .none) }
        if let fi = fileInfo { return (fi, .none) }
        if kcLocked { return (nil, .keychainLocked) }
        return (nil, fileErr)
    }

    static func parseRetryAfterUtc(_ v: String?, nowUtc: Date) -> Date? {
        guard let v = v?.trimmingCharacters(in: .whitespaces), !v.isEmpty else { return nil }
        if let secs = Int(v) {
            return secs > 0 ? nowUtc.addingTimeInterval(TimeInterval(secs)) : nil
        }
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
        if let d = f.date(from: v), d > nowUtc { return d }
        return nil
    }

    static func fetch(generation: UInt64, localOnlyFp: String?, skipExpiryCheck: Bool) async -> FetchOutcome {
        var out = FetchOutcome(generation: generation)
        let (credOpt, credErr) = await loadCredential()
        if Task.isCancelled { out.cancelled = true; return out }
        guard var cred = credOpt else {
            out.errorKind = credErr
            return out
        }

        out.credFingerprint = cred.fingerprint
        out.credMtimeUtc = cred.mtimeUtc

        if let fpOnly = localOnlyFp, cred.fingerprint == fpOnly {
            out.errorKind = .authExpired
            return out
        }
        if !skipExpiryCheck, let exp = cred.expiresUtc, exp <= Date().addingTimeInterval(30) {
            out.errorKind = .authExpired
            return out
        }

        var responseData: Data? = nil
        for httpAttempt in 0..<2 {
            if Task.isCancelled { out.cancelled = true; return out }
            var req = URLRequest(url: apiURL(), timeoutInterval: 15)
            req.setValue("Bearer " + cred.token, forHTTPHeaderField: "Authorization")
            req.setValue("oauth-2025-04-20", forHTTPHeaderField: "anthropic-beta")
            req.setValue("application/json", forHTTPHeaderField: "Accept")
            req.setValue("claude-usage-island-mac/1.0", forHTTPHeaderField: "User-Agent")

            let data: Data
            let http: HTTPURLResponse?
            do {
                let (d, resp) = try await session.data(for: req)
                data = d
                http = resp as? HTTPURLResponse
            } catch let err as URLError where err.code == .cancelled {
                out.cancelled = true
                return out
            } catch is CancellationError {
                out.cancelled = true
                return out
            } catch {
                if Task.isCancelled { out.cancelled = true; return out }
                out.errorKind = .offline
                return out
            }

            if Task.isCancelled { out.cancelled = true; return out }
            let code = http?.statusCode ?? 0
            if code == 429 {
                out.errorKind = .rateLimited
                out.retryAfterUtc = parseRetryAfterUtc(http?.value(forHTTPHeaderField: "Retry-After"), nowUtc: Date())
                return out
            }
            if code == 401 || code == 403 {
                if httpAttempt == 0 {
                    let (newCredOpt, _) = await loadCredential()
                    if Task.isCancelled { out.cancelled = true; return out }
                    if let newCred = newCredOpt, newCred.fingerprint != cred.fingerprint,
                       (newCred.expiresUtc.map { $0 > Date().addingTimeInterval(30) } ?? true) {
                        cred = newCred
                        out.credFingerprint = newCred.fingerprint
                        out.credMtimeUtc = newCred.mtimeUtc
                        continue
                    }
                }
                out.errorKind = .authExpired
                return out
            }
            if code != 200 {
                out.errorKind = .serverError
                out.statusCode = code
                return out
            }
            responseData = data
            break
        }

        guard let bodyData = responseData,
              let root = (try? JSONSerialization.jsonObject(with: bodyData)) as? [String: Any] else {
            out.errorKind = .parseError
            return out
        }
        var snap = Snapshot(windows: [], fetched: Date())
        add(&snap, root, "five_hour", "5h", "Session (5h)")
        add(&snap, root, "seven_day", "7d", "Weekly")
        add(&snap, root, "seven_day_opus", "Opus", "Weekly Opus")
        add(&snap, root, "seven_day_sonnet", "Sonnet", "Weekly Sonnet")
        if snap.windows.isEmpty {
            out.errorKind = .emptyWindows
            return out
        }
        out.success = true
        out.snapshot = snap
        return out
    }

    private static func add(_ snap: inout Snapshot, _ root: [String: Any], _ key: String, _ short: String, _ long: String) {
        guard let w = root[key] as? [String: Any],
              let num = w["utilization"] as? NSNumber,
              CFGetTypeID(num as CFTypeRef) != CFBooleanGetTypeID() else { return }
        let pct = num.doubleValue
        var resets: Date? = nil
        if let s = w["resets_at"] as? String { resets = parseDate(s) }
        snap.windows.append(UsageWindow(key: key, short: short, long: long, percent: pct, resets: resets))
    }

    static func parseDate(_ s: String) -> Date? {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = f.date(from: s) { return d }
        f.formatOptions = [.withInternetDateTime]
        if let d = f.date(from: s) { return d }
        let trimmed = s.replacingOccurrences(of: "\\.\\d+", with: "", options: .regularExpression)
        return f.date(from: trimmed)
    }
}

// MARK: - Antigravity Client

enum AgyClient {
    private static let agyQueue = DispatchQueue(label: "io.github.jstruv-bot.ClaudeUsageIsland.agy", qos: .utility)
    private static let timeoutSeconds: TimeInterval = 20.0

    private final class ProcBox: @unchecked Sendable {
        let lock = NSLock()
        var proc: Process?
        var cancelled = false
        var timedOut = false
        var done = false
    }

    private final class DataBox: @unchecked Sendable {
        var data = Data()
    }

    static func resolveBinary() -> String? {
        let env = ProcessInfo.processInfo.environment
        if let cmd = env["CLAUDE_USAGE_ISLAND_AGY_CMD"], !cmd.isEmpty { return cmd }
        let fm = FileManager.default
        if let bin = env["CLAUDE_USAGE_ISLAND_AGY_BIN"], !bin.isEmpty {
            return fm.isExecutableFile(atPath: bin) ? bin : nil
        }
        var candidates: [String] = [
            "/opt/homebrew/bin/agy",
            "/usr/local/bin/agy",
            NSHomeDirectory() + "/.local/bin/agy"
        ]
        if let pathEnv = env["PATH"] {
            for dir in pathEnv.split(separator: ":") {
                candidates.append(String(dir) + "/agy")
            }
        }
        for c in candidates where fm.isExecutableFile(atPath: c) { return c }
        return nil
    }

    private static func classifyFailure(_ text: String) -> UsageErrorKind {
        let s = text.lowercased()
        if s.contains("not logged in") || s.contains("unauthenticated") || s.contains("login required") || s.contains("sign in") {
            return .missingCredentials
        }
        if s.contains("expired") || s.contains("unauthorized") || s.contains("401") || s.contains("403") || s.contains("re-authenticate") {
            return .authExpired
        }
        if s.contains("429") || s.contains("rate limit") || s.contains("too many requests") || s.contains("resource_exhausted") {
            return .rateLimited
        }
        if s.contains("network") || s.contains("offline") || s.contains("dns") || s.contains("econnrefused") || s.contains("dial tcp") || s.contains("connection") {
            return .offline
        }
        return .cliError
    }

    private static func bucketRank(_ b: [String: Any]) -> Int {
        let w = (b["window"] as? String ?? "").lowercased()
        if w == "5h" { return 0 }
        if w == "weekly" { return 1 }
        return 2
    }

    private static func firstToken(_ s: String) -> String {
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.isEmpty { return "Model" }
        return t.split(separator: " ").first.map(String.init) ?? t
    }

    static func parseAgyJson(_ outcome: FetchOutcome, data: Data) -> FetchOutcome {
        var out = outcome
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            out.errorKind = .parseError
            return out
        }
        if let st = root["status"] as? String, st.caseInsensitiveCompare("SUCCESS") != .orderedSame {
            let msg = ((root["response"] as? String) ?? "") + "\n" + ((root["error"] as? String) ?? "")
            out.errorKind = classifyFailure(msg + "\n" + st)
            if msg.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                out.errorDetail = "agy status \(st)"
            }
            return out
        }
        guard let cmd = root["command"] as? [String: Any],
              let cmdData = cmd["data"] as? [String: Any],
              let groups = cmdData["groups"] as? [[String: Any]] else {
            out.errorKind = .parseError
            return out
        }
        if groups.isEmpty {
            out.errorKind = .emptyWindows
            return out
        }

        let primaryIdx = groups.firstIndex { (($0["name"] as? String) ?? "").range(of: "gemini", options: .caseInsensitive) != nil } ?? 0
        var order = [primaryIdx]
        for gi in groups.indices where gi != primaryIdx { order.append(gi) }

        var snap = Snapshot(windows: [], fetched: Date())
        for (oi, gi) in order.enumerated() {
            let g = groups[gi]
            let gName = (g["name"] as? String) ?? "Group \(gi + 1)"
            guard let rawBuckets = g["buckets"] as? [[String: Any]] else { continue }
            let sorted = rawBuckets.enumerated().sorted { lhs, rhs in
                let r1 = bucketRank(lhs.element), r2 = bucketRank(rhs.element)
                return r1 != r2 ? r1 < r2 : lhs.offset < rhs.offset
            }.map { $0.element }

            let isPrimary = (oi == 0)
            for (bi, b) in sorted.enumerated() {
                guard let num = b["remaining_fraction"] as? NSNumber,
                      CFGetTypeID(num as CFTypeRef) != CFBooleanGetTypeID() else { continue }
                let pct = max(0.0, min(100.0, (1.0 - num.doubleValue) * 100.0))
                let win = (b["window"] as? String) ?? ""
                let winLow = win.lowercased()
                let bId = (b["id"] as? String) ?? "\(gi)_\(bi)"
                let resets = (b["reset_time"] as? String).flatMap { UsageClient.parseDate($0) }

                let key: String, short: String, long: String
                if isPrimary && winLow == "5h" {
                    key = "five_hour"; short = "5h"; long = "Session (5h)"
                } else if isPrimary && winLow == "weekly" {
                    key = "seven_day"; short = "7d"; long = "Weekly"
                } else {
                    let shortWin = winLow == "5h" ? "5h" : winLow == "weekly" ? "7d" : (win.isEmpty ? "limit" : win)
                    key = "agy_model_" + bId
                    short = firstToken(gName) + " " + shortWin
                    long = "\(gName) (\(shortWin))"
                }
                snap.windows.append(UsageWindow(key: key, short: short, long: long, percent: pct, resets: resets))
            }
        }
        if snap.windows.isEmpty {
            out.errorKind = .emptyWindows
            return out
        }
        out.success = true
        out.snapshot = snap
        return out
    }

    static func fetch(generation: UInt64) async -> FetchOutcome {
        var out = FetchOutcome(generation: generation)
        let env = ProcessInfo.processInfo.environment
        let cmdEnv = env["CLAUDE_USAGE_ISLAND_AGY_CMD"]
        let bin = (cmdEnv?.isEmpty ?? true) ? resolveBinary() : nil
        if (cmdEnv?.isEmpty ?? true) && bin == nil {
            out.errorKind = .binaryNotFound
            return out
        }

        let box = ProcBox()
        let result: (status: Int32, stdout: Data, stderr: Data, cancelled: Bool, timedOut: Bool, launchErr: Bool) =
            await withTaskCancellationHandler {
                await withCheckedContinuation { cont in
                    agyQueue.async {
                        box.lock.lock()
                        if box.cancelled || Task.isCancelled {
                            box.done = true; box.lock.unlock()
                            cont.resume(returning: (0, Data(), Data(), true, false, false))
                            return
                        }
                        let p = Process()
                        if let cmd = cmdEnv, !cmd.isEmpty {
                            p.executableURL = URL(fileURLWithPath: "/bin/sh")
                            p.arguments = ["-c", cmd]
                        } else {
                            p.executableURL = URL(fileURLWithPath: bin!)
                            p.arguments = ["usage", "--output-format", "json"]
                        }
                        let outPipe = Pipe(), errPipe = Pipe()
                        p.standardOutput = outPipe
                        p.standardError = errPipe
                        box.proc = p
                        box.lock.unlock()

                        do { try p.run() } catch {
                            box.lock.lock()
                            box.proc = nil; box.done = true
                            let wasC = box.cancelled
                            box.lock.unlock()
                            cont.resume(returning: (0, Data(), Data(), wasC, false, true))
                            return
                        }

                        let timeoutItem = DispatchWorkItem {
                            box.lock.lock()
                            let shouldKill = !box.done
                            if shouldKill { box.timedOut = true }
                            let proc = box.proc
                            box.lock.unlock()
                            if shouldKill, let pr = proc {
                                pr.terminate()
                                let pid = pr.processIdentifier
                                DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 1.0) {
                                    if pr.isRunning { kill(pid, SIGKILL) }
                                }
                            }
                        }
                        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + timeoutSeconds, execute: timeoutItem)

                        // Drain stdout and stderr concurrently to avoid pipe buffer deadlocks.
                        let errBox = DataBox()
                        let grp = DispatchGroup()
                        grp.enter()
                        DispatchQueue.global(qos: .utility).async {
                            errBox.data = errPipe.fileHandleForReading.readDataToEndOfFile()
                            grp.leave()
                        }
                        let outData = outPipe.fileHandleForReading.readDataToEndOfFile()
                        grp.wait()
                        let errData = errBox.data
                        p.waitUntilExit()
                        timeoutItem.cancel()

                        box.lock.lock()
                        box.proc = nil; box.done = true
                        let wasC = box.cancelled, wasT = box.timedOut
                        box.lock.unlock()
                        cont.resume(returning: (p.terminationStatus, outData, errData, wasC, wasT, false))
                    }
                }
            } onCancel: {
                box.lock.lock()
                box.cancelled = true
                let proc = box.proc
                box.lock.unlock()
                proc?.terminate()
            }

        if result.cancelled { out.cancelled = true; return out }
        if result.timedOut { out.errorKind = .timedOut; return out }
        if result.launchErr { out.errorKind = .binaryNotFound; return out }
        if result.status != 0 {
            let combined = (String(data: result.stderr, encoding: .utf8) ?? "") + "\n" +
                           (String(data: result.stdout, encoding: .utf8) ?? "")
            out.errorKind = classifyFailure(combined)
            out.statusCode = Int(result.status)
            return out
        }
        return parseAgyJson(out, data: result.stdout)
    }
}

// MARK: - Helpers

let bgColor = NSColor(srgbRed: 18 / 255, green: 18 / 255, blue: 20 / 255, alpha: 236 / 255)
let dividerColor = NSColor(white: 1, alpha: 34 / 255)
let dimColor = NSColor(srgbRed: 161 / 255, green: 161 / 255, blue: 170 / 255, alpha: 1)
let trackColor = NSColor(srgbRed: 60 / 255, green: 60 / 255, blue: 66 / 255, alpha: 1)
let accentColor = NSColor(srgbRed: 217 / 255, green: 119 / 255, blue: 87 / 255, alpha: 1)
let claudeTint = NSColor(srgbRed: 217 / 255, green: 119 / 255, blue: 87 / 255, alpha: 34 / 255)
let agyAccent = NSColor(srgbRed: 52 / 255, green: 199 / 255, blue: 123 / 255, alpha: 1)
let agyTint = NSColor(srgbRed: 52 / 255, green: 168 / 255, blue: 83 / 255, alpha: 30 / 255)
let green = NSColor(srgbRed: 74 / 255, green: 222 / 255, blue: 128 / 255, alpha: 1)
let amber = NSColor(srgbRed: 251 / 255, green: 191 / 255, blue: 36 / 255, alpha: 1)
let red = NSColor(srgbRed: 248 / 255, green: 113 / 255, blue: 113 / 255, alpha: 1)
let textColor = NSColor(srgbRed: 244 / 255, green: 244 / 255, blue: 245 / 255, alpha: 1)

func colorFor(_ pct: Double) -> NSColor { pct >= 80 ? red : pct >= 50 ? amber : green }

func pctText(_ p: Double) -> String { "\(Int(p.rounded()))%" }

func until(_ date: Date?) -> String {
    guard let date = date else { return "" }
    let d = date.timeIntervalSinceNow
    if d <= 0 { return "now" }
    let mins = Int(d / 60), hours = Int(d / 3600), days = Int(d / 86400)
    if hours < 1 { return "\(max(1, mins))m" }
    if hours < 24 { return "\(hours)h \(mins % 60)m" }
    return "\(days)d \(hours % 24)h"
}

func countdown(_ date: Date) -> String {
    let d = date.timeIntervalSinceNow
    if d >= 86400 { return "\(Int(d / 86400))d" }
    if d >= 3600 { return "\(Int(d / 3600))h" }
    return "\(max(0, Int((d / 60).rounded(.up))))m"
}

func resetTime(_ date: Date) -> String {
    if date.timeIntervalSinceNow <= 0 { return "now" }
    let f = DateFormatter()
    f.dateStyle = .none
    f.timeStyle = .short
    return f.string(from: date)
}

func formatAgo(_ utc: Date, nowUtc: Date) -> String {
    let sec = max(0, nowUtc.timeIntervalSince(utc))
    if sec < 60 { return "just now" }
    if sec < 3600 { return "\(Int(sec / 60)) min ago" }
    if sec < 86400 { return "\(Int(sec / 3600))h ago" }
    return "\(Int(sec / 86400))d ago"
}

func formatRetryIn(_ targetUtc: Date?, nowUtc: Date) -> String? {
    guard let target = targetUtc else { return nil }
    let d = target.timeIntervalSince(nowUtc)
    if d <= 0 { return nil }
    if d < 60 { return "\(max(1, Int(ceil(d))))s" }
    if d < 3600 { return "\(max(1, Int(ceil(d / 60))))m" }
    let hrs = Int(d / 3600)
    let mins = Int((d.truncatingRemainder(dividingBy: 3600)) / 60)
    return "\(hrs)h \(mins)m"
}

final class ActionItem: NSMenuItem {
    private let handler: () -> Void

    init(_ title: String, checked: Bool = false, _ handler: @escaping () -> Void) {
        self.handler = handler
        super.init(title: title, action: #selector(fire), keyEquivalent: "")
        target = self
        state = checked ? .on : .off
    }

    required init(coder: NSCoder) { fatalError("not used") }

    @objc private func fire() { handler() }
}

final class SliderMenuView: NSView {
    private let slider: NSSlider
    private let label: NSTextField
    private let onChange: (Int) -> Void

    init(value: Int, minVal: Int, maxVal: Int, onChange: @escaping (Int) -> Void) {
        self.onChange = onChange
        self.slider = NSSlider(value: Double(value), minValue: Double(minVal), maxValue: Double(maxVal), target: nil, action: nil)
        self.label = NSTextField(labelWithString: "\(value)%")
        super.init(frame: NSRect(x: 0, y: 0, width: 214, height: 30))

        slider.isContinuous = true
        slider.target = self
        slider.action = #selector(sliderChanged(_:))
        slider.frame = NSRect(x: 14, y: 5, width: 144, height: 20)
        addSubview(slider)

        label.font = NSFont.monospacedDigitSystemFont(ofSize: 12, weight: .regular)
        label.alignment = .right
        label.frame = NSRect(x: 162, y: 6, width: 40, height: 18)
        addSubview(label)
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    @objc private func sliderChanged(_ sender: NSSlider) {
        let v = Int(sender.doubleValue.rounded())
        label.stringValue = "\(v)%"
        onChange(v)
    }
}

// MARK: - Brand icons (tight-cropped 64x64 PNGs from official Claude & Antigravity assets)

let claudeIconImg: NSImage? = Data(base64Encoded: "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").flatMap { NSImage(data: $0) }
let agyIconImg: NSImage? = Data(base64Encoded: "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").flatMap { NSImage(data: $0) }

func drawProviderIcon(_ img: NSImage?, cx: CGFloat, cy: CGFloat, size: CGFloat, alpha: CGFloat) {
    guard let img = img else { return }
    let rect = NSRect(x: cx - size / 2, y: cy - size / 2, width: size, height: size)
    let ctx = NSGraphicsContext.current
    let oldInterp = ctx?.imageInterpolation ?? .default
    ctx?.imageInterpolation = .high
    img.draw(in: rect, from: .zero, operation: .sourceOver, fraction: alpha, respectFlipped: true, hints: nil)
    ctx?.imageInterpolation = oldInterp
}

// MARK: - Island view

struct RowBand {
    let rect: NSRect
    let tint: NSColor
}

final class IslandView: NSView {
    weak var controller: AppController?
    var ops: [() -> Void] = []
    var bands: [RowBand] = []
    var splitRows: Bool = false
    var rowScale: CGFloat = 1
    var radius: CGFloat = 15

    override var isFlipped: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.clear.set()
        bounds.fill(using: .copy)
        if splitRows {
            for band in bands {
                let r = band.rect.insetBy(dx: 0.5, dy: 0.5)
                let rad = min(r.height / 2, 15 * rowScale)
                let p = NSBezierPath(roundedRect: r, xRadius: rad, yRadius: rad)
                bgColor.setFill()
                p.fill()
                band.tint.setFill()
                p.fill()
            }
            for op in ops { op() }
            return
        }
        let r = bounds.insetBy(dx: 0.5, dy: 0.5)
        let p = NSBezierPath(roundedRect: r, xRadius: radius, yRadius: radius)
        bgColor.setFill()
        p.fill()

        NSGraphicsContext.saveGraphicsState()
        p.addClip()
        for band in bands {
            band.tint.setFill()
            band.rect.fill(using: .sourceOver)
        }
        if bands.count > 1 {
            let splitY = round(bands[0].rect.maxY) + 0.5
            let seam = NSBezierPath()
            seam.move(to: NSPoint(x: 0.5, y: splitY))
            seam.line(to: NSPoint(x: bounds.width - 0.5, y: splitY))
            dividerColor.setStroke()
            seam.lineWidth = 1
            seam.stroke()
        }
        NSGraphicsContext.restoreGraphicsState()

        for op in ops { op() }
    }

    override func mouseDown(with event: NSEvent) { controller?.mouseDown(event) }
    override func mouseDragged(with event: NSEvent) { controller?.mouseDragged(event) }
    override func mouseUp(with event: NSEvent) { controller?.mouseUp(event) }
    override func rightMouseDown(with event: NSEvent) { controller?.showMenu(event) }
}

// MARK: - App

@MainActor
final class AppController: NSObject, NSApplicationDelegate, NSMenuDelegate {
    let st = Settings()
    var panel: NSPanel!
    let view = IslandView()
    var statusItem: NSStatusItem!
    let menu = NSMenu()

    var claudeState = UsageState(profile: .claude)
    var agyState = UsageState(profile: .antigravity)
    var hovered = false
    var hoverTicks = 0
    var dragging = false
    var pendingRender = false
    var pillHidden = false
    var mouseMoved = false
    var downMouse = NSPoint.zero
    var downOrigin = NSPoint.zero

    var claudeTask: Task<Void, Never>?
    var agyTask: Task<Void, Never>?
    var claudePollTimer: Timer?
    var agyPollTimer: Timer?
    var uiTimer: Timer?
    var hoverTimer: Timer?
    var credDebounceTimer: Timer?
    var resetUiTimer: Timer?
    var dirSource: DispatchSourceFileSystemObject?
    var fileSource: DispatchSourceFileSystemObject?

    private func providerEnabled(_ id: ProviderId) -> Bool {
        id == .antigravity ? st.effectiveShowAntigravity() : st.showClaude
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        let others = NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")
            .filter { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }
        if !others.isEmpty { NSApp.terminate(nil); return }

        // Always open at login unless disabled in settings.
        if #available(macOS 13.0, *) {
            let status = SMAppService.mainApp.status
            if st.openAtLogin == nil {
                st.openAtLogin = (st.autostartConfigured && status != .enabled) ? false : true
                st.autostartConfigured = true
            }
            if st.openAtLogin ?? true {
                if status != .enabled { try? SMAppService.mainApp.register() }
            } else if status == .enabled {
                try? SMAppService.mainApp.unregister()
            }
        } else if !st.autostartConfigured {
            st.autostartConfigured = true
        }

        claudeState.snapshot = SnapshotCache.load(.claude)
        agyState.snapshot = SnapshotCache.load(.antigravity)

        panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 10, height: 10),
                        styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.level = .statusBar
        panel.hidesOnDeactivate = false
        panel.isMovable = false
        panel.collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary, .ignoresCycle]
        view.controller = self
        view.autoresizingMask = [.width, .height]
        panel.contentView = view
        panel.ignoresMouseEvents = st.clickThrough

        menu.delegate = self
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem.menu = menu
        statusItem.button?.imagePosition = .imageLeft
        statusItem.button?.font = NSFont.monospacedDigitSystemFont(ofSize: 12, weight: .regular)

        NotificationCenter.default.addObserver(self, selector: #selector(render),
                                               name: NSApplication.didChangeScreenParametersNotification, object: nil)
        NSWorkspace.shared.notificationCenter.addObserver(self, selector: #selector(onWake),
                                                         name: NSWorkspace.didWakeNotification, object: nil)

        render()
        updateStatusItem()
        let now = Date()
        if providerEnabled(.claude) {
            applyEffects(.claude, UsageStateMachine.onAppLaunched(&claudeState, nowUtc: now))
        }
        if providerEnabled(.antigravity) {
            applyEffects(.antigravity, UsageStateMachine.onAppLaunched(&agyState, nowUtc: now))
        }

        let ui = Timer(timeInterval: 30, target: self, selector: #selector(uiTick), userInfo: nil, repeats: true)
        RunLoop.main.add(ui, forMode: .common)
        uiTimer = ui

        let hover = Timer(timeInterval: 0.12, target: self, selector: #selector(checkHover), userInfo: nil, repeats: true)
        RunLoop.main.add(hover, forMode: .common)
        hoverTimer = hover
    }

    func applicationWillTerminate(_ notification: Notification) {
        NotificationCenter.default.removeObserver(self)
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        applyEffects(.claude, UsageStateMachine.onShutdown(&claudeState))
        applyEffects(.antigravity, UsageStateMachine.onShutdown(&agyState))
    }

    // MARK: data & state machine shell

    @objc func refreshNow() {
        let now = Date()
        if providerEnabled(.claude) {
            applyEffects(.claude, UsageStateMachine.onManualRefresh(&claudeState, nowUtc: now))
        }
        if providerEnabled(.antigravity) {
            applyEffects(.antigravity, UsageStateMachine.onManualRefresh(&agyState, nowUtc: now))
        }
    }

    @objc func onWake() {
        let now = Date()
        if providerEnabled(.claude) {
            applyEffects(.claude, UsageStateMachine.onSystemWake(&claudeState, nowUtc: now, refreshSeconds: st.refreshSeconds))
        }
        if providerEnabled(.antigravity) {
            applyEffects(.antigravity, UsageStateMachine.onSystemWake(&agyState, nowUtc: now, refreshSeconds: st.refreshSeconds))
        }
    }

    @objc func uiTick() {
        applyEffects(.claude, UsageStateMachine.onUiClockTick())
    }

    private func scheduleOneShotPoll(for id: ProviderId, at targetUtc: Date) {
        if id == .claude { claudePollTimer?.invalidate(); claudePollTimer = nil }
        else { agyPollTimer?.invalidate(); agyPollTimer = nil }
        let delay = max(0.1, targetUtc.timeIntervalSinceNow)
        let t = Timer(timeInterval: delay, repeats: false) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self = self else { return }
                if id == .claude {
                    self.claudePollTimer = nil
                    if self.providerEnabled(.claude) {
                        self.applyEffects(.claude, UsageStateMachine.onPollTimerFired(&self.claudeState, nowUtc: Date()))
                    }
                } else {
                    self.agyPollTimer = nil
                    if self.providerEnabled(.antigravity) {
                        self.applyEffects(.antigravity, UsageStateMachine.onPollTimerFired(&self.agyState, nowUtc: Date()))
                    }
                }
            }
        }
        RunLoop.main.add(t, forMode: .common)
        if id == .claude { claudePollTimer = t } else { agyPollTimer = t }
    }

    private func scheduleCredDebounce() {
        guard !claudeState.shuttingDown else { return }
        credDebounceTimer?.invalidate()
        let t = Timer(timeInterval: 0.3, repeats: false) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self = self else { return }
                self.credDebounceTimer = nil
                self.ensureFileWatcher()
                if self.providerEnabled(.claude) {
                    self.applyEffects(.claude, UsageStateMachine.onCredentialsChanged(&self.claudeState, nowUtc: Date()))
                }
            }
        }
        RunLoop.main.add(t, forMode: .common)
        credDebounceTimer = t
    }

    private func ensureFileWatcher() {
        guard !claudeState.shuttingDown, fileSource == nil else { return }
        let filePath = UsageClient.configDir() + "/.credentials.json"
        let fd = open(filePath, O_EVTONLY)
        guard fd >= 0 else { return }
        let src = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .rename, .delete, .extend], queue: .main)
        src.setEventHandler { [weak self, weak src] in
            let flags = src?.data ?? []
            Task { @MainActor [weak self] in
                guard let self = self else { return }
                if flags.contains(.delete) || flags.contains(.rename) {
                    self.fileSource?.cancel()
                    self.fileSource = nil
                }
                self.scheduleCredDebounce()
            }
        }
        src.setCancelHandler {
            close(fd)
        }
        src.resume()
        fileSource = src
    }

    private func ensureCredWatcher() {
        guard !claudeState.shuttingDown else { return }
        if dirSource == nil {
            let dir = UsageClient.configDir()
            let fd = open(dir, O_EVTONLY)
            if fd >= 0 {
                let src = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .rename, .delete, .extend], queue: .main)
                src.setEventHandler { [weak self] in
                    Task { @MainActor [weak self] in
                        self?.ensureFileWatcher()
                        self?.scheduleCredDebounce()
                    }
                }
                src.setCancelHandler {
                    close(fd)
                }
                src.resume()
                dirSource = src
            }
        }
        ensureFileWatcher()
    }

    private func stopCredWatcher() {
        dirSource?.cancel()
        dirSource = nil
        fileSource?.cancel()
        fileSource = nil
    }

    private func startWorkerFetch(for id: ProviderId, generation: UInt64, localOnlyFp: String?, skipExpiryCheck: Bool) {
        if id == .claude {
            claudeTask?.cancel()
            claudeTask = Task(priority: .utility) { [weak self] in
                let outcome = await UsageClient.fetch(generation: generation, localOnlyFp: localOnlyFp, skipExpiryCheck: skipExpiryCheck)
                guard let self = self, !self.claudeState.shuttingDown else { return }
                self.applyEffects(.claude, UsageStateMachine.onFetchCompleted(&self.claudeState, nowUtc: Date(), refreshSeconds: self.st.refreshSeconds, outcome: outcome))
                if outcome.success, let snap = outcome.snapshot, self.claudeState.snapshot?.fetched == snap.fetched {
                    SnapshotCache.save(.claude, snap)
                }
            }
        } else {
            agyTask?.cancel()
            agyTask = Task(priority: .utility) { [weak self] in
                let outcome = await AgyClient.fetch(generation: generation)
                guard let self = self, !self.agyState.shuttingDown else { return }
                self.applyEffects(.antigravity, UsageStateMachine.onFetchCompleted(&self.agyState, nowUtc: Date(), refreshSeconds: self.st.refreshSeconds, outcome: outcome))
                if outcome.success, let snap = outcome.snapshot, self.agyState.snapshot?.fetched == snap.fetched {
                    SnapshotCache.save(.antigravity, snap)
                }
            }
        }
    }

    private func applyEffects(_ id: ProviderId, _ fx: StateEffects) {
        let shuttingDown = (id == .claude) ? claudeState.shuttingDown : agyState.shuttingDown
        if fx.cancelInFlight {
            if id == .claude { claudeTask?.cancel(); claudeTask = nil }
            else { agyTask?.cancel(); agyTask = nil }
        }
        if fx.stopAllTimers {
            claudePollTimer?.invalidate(); claudePollTimer = nil
            agyPollTimer?.invalidate(); agyPollTimer = nil
            uiTimer?.invalidate(); uiTimer = nil
            hoverTimer?.invalidate(); hoverTimer = nil
            credDebounceTimer?.invalidate(); credDebounceTimer = nil
            resetUiTimer?.invalidate(); resetUiTimer = nil
        } else if fx.stopPollTimer {
            if id == .claude { claudePollTimer?.invalidate(); claudePollTimer = nil }
            else { agyPollTimer?.invalidate(); agyPollTimer = nil }
        }
        if fx.stopCredWatch && id == .claude { stopCredWatcher() }
        if fx.startCredWatch && id == .claude { ensureCredWatcher() }
        if let target = fx.schedulePollAtUtc, !shuttingDown, providerEnabled(id) {
            scheduleOneShotPoll(for: id, at: target)
        }
        if fx.startFetch && !shuttingDown {
            startWorkerFetch(for: id, generation: fx.fetchGeneration, localOnlyFp: fx.localOnlyFingerprint, skipExpiryCheck: fx.skipExpiryCheck)
        }
        if fx.renderUi && !claudeState.shuttingDown && !agyState.shuttingDown {
            render()
            updateStatusItem()
        }
    }

    func visibleWindows(_ stState: UsageState) -> [UsageWindow] {
        guard let snap = stState.snapshot else { return [] }
        return snap.windows.filter { w in
            switch w.key {
            case "five_hour": return st.showSession
            case "seven_day": return st.showWeekly
            default: return stState.profile.id == .antigravity ? st.showAgyModels : st.showModels
            }
        }
    }

    // MARK: drawing

    var scale: CGFloat { CGFloat(st.sizePercent) / 100.0 }

    private func providerLimitReached(_ stState: UsageState, _ nowUtc: Date) -> (Bool, Date?) {
        guard st.hideWhenLimitReached else { return (false, nil) }
        let wins = visibleWindows(stState)
        if wins.isEmpty { return (false, nil) }
        var reached = false
        var earliestReset: Date? = nil
        for w in wins {
            if !isReset(w, nowUtc) && w.percent >= 100.0 {
                reached = true
                if let r = w.resets, (earliestReset == nil || r < earliestReset!) {
                    earliestReset = r
                }
            }
        }
        return (reached, earliestReset)
    }

    private func activeVisibleRows(_ nowUtc: Date) -> (rows: [UsageState], allHidden: Bool, nextReset: Date?) {
        var enabled: [UsageState] = []
        if st.topProvider == "Antigravity" {
            if providerEnabled(.antigravity) { enabled.append(agyState) }
            if providerEnabled(.claude) { enabled.append(claudeState) }
        } else {
            if providerEnabled(.claude) { enabled.append(claudeState) }
            if providerEnabled(.antigravity) { enabled.append(agyState) }
        }
        var visible: [UsageState] = []
        var hiddenCount = 0
        var nextReset: Date? = nil
        for s in enabled {
            let (reached, r) = providerLimitReached(s, nowUtc)
            if reached {
                hiddenCount += 1
                if let r = r, (nextReset == nil || r < nextReset!) { nextReset = r }
            } else {
                visible.append(s)
            }
        }
        let allHidden = !enabled.isEmpty && hiddenCount == enabled.count
        return (visible, allHidden, nextReset)
    }

    private func anyRowHasWindows(_ rows: [UsageState]) -> Bool {
        rows.contains { !visibleWindows($0).isEmpty }
    }

    func layout(rows: [UsageState], expanded: Bool) -> (NSSize, [RowBand], Bool, [() -> Void]) {
        let s = scale
        let island = expanded || st.style == "Island"
        let fLabel = NSFont.systemFont(ofSize: 11 * s)
        let fPct = NSFont.systemFont(ofSize: 12.5 * s, weight: .semibold)
        let fBig = NSFont.systemFont(ofSize: 13.5 * s, weight: .semibold)
        let fSmall = NSFont.systemFont(ofSize: 10 * s)

        func width(_ t: String, _ f: NSFont) -> CGFloat { (t as NSString).size(withAttributes: [.font: f]).width }
        func text(_ t: String, _ f: NSFont, _ c: NSColor, _ x: CGFloat, _ cy: CGFloat) -> () -> Void {
            return {
                let attrs: [NSAttributedString.Key: Any] = [.font: f, .foregroundColor: c]
                let sz = (t as NSString).size(withAttributes: attrs)
                (t as NSString).draw(at: NSPoint(x: x, y: cy - sz.height / 2), withAttributes: attrs)
            }
        }

        let padX: CGFloat = (island ? 12 : 10) * s
        let iconSize: CGFloat = (island ? 14 : 13) * s
        let iconGap: CGFloat = 7 * s
        let singleH: CGFloat = (island ? 30 : 26) * s
        var ops: [() -> Void] = []
        var bands: [RowBand] = []
        var maxRowWidth: CGFloat = 0
        var totalH: CGFloat = 0
        var splitRows = false

        if rows.isEmpty {
            let rh = singleH
            let msg = "Nothing selected"
            ops.append(text(msg, fLabel, textColor, padX, rh / 2))
            maxRowWidth = padX + width(msg, fLabel) + padX
            totalH = rh
        } else {
            let gap: CGFloat = (island ? 14 : 12) * s
            let bw: CGFloat = 34 * s, bh: CGFloat = 5 * s
            let nowUtc = Date()
            let rowWins = rows.map { visibleWindows($0) }
            let maxCols = rowWins.map { $0.count }.max() ?? 0

            // Pre-measure per-column widths across rows so bars, labels, and percentages align vertically.
            var colLabelW = [CGFloat](repeating: 0, count: maxCols)
            var colPctW = [CGFloat](repeating: 0, count: maxCols)
            var colSubW = [CGFloat](repeating: 0, count: maxCols)
            var colHasCd = [Bool](repeating: false, count: maxCols)

            for wins in rowWins {
                let rowExpanded = expanded && !wins.isEmpty
                for (i, w) in wins.enumerated() {
                    let wasReset = w.resets.map { $0 <= nowUtc } ?? false
                    let percent = wasReset ? 0 : w.percent
                    let pct = pctText(percent)
                    var countdownText: String? = nil
                    if st.countdownLabels, w.key == "seven_day", !wasReset, let r = w.resets {
                        countdownText = countdown(r)
                    }
                    colPctW[i] = max(colPctW[i], width(pct, island ? fPct : fBig))
                    if island {
                        let label = countdownText ?? w.short
                        colLabelW[i] = max(colLabelW[i], width(label, fLabel))
                        if rowExpanded {
                            var sub: String
                            if let r = w.resets {
                                if w.key == "five_hour" {
                                    sub = r <= nowUtc ? "resets now" : "resets at " + resetTime(r)
                                } else {
                                    sub = "resets in " + until(r)
                                }
                            } else {
                                sub = w.long
                            }
                            if w.key != "five_hour" && w.key != "seven_day" {
                                sub = w.long.replacingOccurrences(of: "Weekly ", with: "") + " - " + sub
                            }
                            colSubW[i] = max(colSubW[i], width(sub, fSmall))
                        }
                    } else if let cd = countdownText {
                        colHasCd[i] = true
                        colLabelW[i] = max(colLabelW[i], width(cd, fLabel))
                    }
                }
            }
            var colItemW = [CGFloat](repeating: 0, count: maxCols)
            for i in 0..<maxCols {
                if island {
                    colItemW[i] = max(colLabelW[i] + 6 * s + bw + 6 * s + colPctW[i], colSubW[i])
                } else {
                    colItemW[i] = (colHasCd[i] ? colLabelW[i] + 5 * s : 0) + colPctW[i]
                }
            }

            var rowWidths = [CGFloat](repeating: 0, count: rows.count)
            var minRowW = CGFloat.greatestFiniteMagnitude
            for (ri, rowState) in rows.enumerated() {
                let wins = rowWins[ri]
                var rw = padX + iconSize + iconGap
                if wins.isEmpty {
                    let msg = rowState.errorMessage ?? (rowState.snapshot == nil ? rowState.profile.loadingMessage : "Nothing selected")
                    rw += width(msg, fLabel)
                } else {
                    for i in 0..<wins.count {
                        rw += colItemW[i]
                        if i < wins.count - 1 { rw += gap }
                    }
                    let quiet = rowState.phase == .authExpired && rowState.snapshot != nil
                    let stale = rowState.snapshot != nil && rowState.errorBadge != nil && !quiet
                    if stale, let note = rowState.errorBadge {
                        rw += gap + width(note, fLabel)
                    }
                }
                rw += padX
                rowWidths[ri] = max(rw, singleH)
                minRowW = min(minRowW, rowWidths[ri])
                maxRowWidth = max(maxRowWidth, rowWidths[ri])
            }

            splitRows = rows.count > 1 && (maxRowWidth - minRowW) > 1.5
            let rowGap: CGFloat = splitRows ? 3 * s : 0
            let hAlign = splitRows ? horizontalAnchorAlign() : -1
            let alignColumns = !splitRows || hAlign < 0

            if !alignColumns {
                maxRowWidth = 0
                for (ri, rowState) in rows.enumerated() {
                    let wins = rowWins[ri]
                    let rowExpanded = expanded && !wins.isEmpty
                    var rw = padX + iconSize + iconGap
                    if wins.isEmpty {
                        let msg = rowState.errorMessage ?? (rowState.snapshot == nil ? rowState.profile.loadingMessage : "Nothing selected")
                        rw += width(msg, fLabel)
                    } else {
                        for (i, w) in wins.enumerated() {
                            let wasReset = w.resets.map { $0 <= nowUtc } ?? false
                            let percent = wasReset ? 0 : w.percent
                            let pct = pctText(percent)
                            var countdownText: String? = nil
                            if st.countdownLabels, w.key == "seven_day", !wasReset, let r = w.resets {
                                countdownText = countdown(r)
                            }
                            let pw = width(pct, island ? fPct : fBig)
                            let itemW: CGFloat
                            if island {
                                let label = countdownText ?? w.short
                                let lw = width(label, fLabel)
                                var sw: CGFloat = 0
                                if rowExpanded {
                                    var sub: String
                                    if let r = w.resets {
                                        if w.key == "five_hour" {
                                            sub = r <= nowUtc ? "resets now" : "resets at " + resetTime(r)
                                        } else {
                                            sub = "resets in " + until(r)
                                        }
                                    } else {
                                        sub = w.long
                                    }
                                    if w.key != "five_hour" && w.key != "seven_day" {
                                        sub = w.long.replacingOccurrences(of: "Weekly ", with: "") + " - " + sub
                                    }
                                    sw = width(sub, fSmall)
                                }
                                itemW = max(lw + 6 * s + bw + 6 * s + pw, sw)
                            } else {
                                let cw: CGFloat = countdownText.map { width($0, fLabel) + 5 * s } ?? 0
                                itemW = cw + pw
                            }
                            rw += itemW
                            if i < wins.count - 1 { rw += gap }
                        }
                        let quiet = rowState.phase == .authExpired && rowState.snapshot != nil
                        let stale = rowState.snapshot != nil && rowState.errorBadge != nil && !quiet
                        if stale, let note = rowState.errorBadge {
                            rw += gap + width(note, fLabel)
                        }
                    }
                    rw += padX
                    rowWidths[ri] = max(rw, singleH)
                    maxRowWidth = max(maxRowWidth, rowWidths[ri])
                }
            }

            let totalW = ceil(max(maxRowWidth, singleH))

            for (ri, rowState) in rows.enumerated() {
                if ri > 0 && splitRows { totalH += rowGap }
                let wins = rowWins[ri]
                let rowExpanded = expanded && !wins.isEmpty
                let rowTop = totalH
                let rh: CGFloat = (island ? (rowExpanded ? 44 : 30) : 26) * s
                let cy1 = rowTop + (rowExpanded ? 16 * s : rh / 2)
                let cy2 = rowTop + 31 * s

                // While login is expired, show last numbers dimmed with no badge; menu and menu bar tooltip still say why.
                let quiet = rowState.phase == .authExpired && rowState.snapshot != nil
                let stale = rowState.snapshot != nil && rowState.errorBadge != nil && !quiet
                let alpha: CGFloat = quiet ? 115 / 255 : 1
                let dim = dimColor.withAlphaComponent(alpha), track = trackColor.withAlphaComponent(alpha)

                let bandW = splitRows ? ceil(rowWidths[ri]) : totalW
                let bandX: CGFloat
                if splitRows {
                    if hAlign > 0 { bandX = totalW - bandW }
                    else if hAlign == 0 { bandX = (totalW - bandW) / 2 }
                    else { bandX = 0 }
                } else {
                    bandX = 0
                }

                let isAgy = rowState.profile.id == .antigravity
                bands.append(RowBand(rect: NSRect(x: bandX, y: rowTop, width: bandW, height: rh), tint: isAgy ? agyTint : claudeTint))

                var x = bandX + padX
                let icx = x + iconSize / 2
                let icy = cy1
                let iconAlpha = alpha
                ops.append {
                    drawProviderIcon(isAgy ? agyIconImg : claudeIconImg, cx: icx, cy: icy, size: iconSize, alpha: iconAlpha)
                }
                x += iconSize + iconGap

                if wins.isEmpty {
                    let msg = rowState.errorMessage ?? (rowState.snapshot == nil ? rowState.profile.loadingMessage : "Nothing selected")
                    ops.append(text(msg, fLabel, rowState.errorMessage != nil ? amber : textColor, x, cy1))
                    x += width(msg, fLabel)
                } else {
                    for (i, w) in wins.enumerated() {
                        // A window whose reset time has passed (e.g. overnight, shown from the cache) starts again at 0%.
                        let wasReset = w.resets.map { $0 <= nowUtc } ?? false
                        let percent = wasReset ? 0 : w.percent
                        let c = colorFor(percent).withAlphaComponent(alpha)
                        let pct = pctText(percent)
                        let startX = x
                        var countdownText: String? = nil
                        if st.countdownLabels, w.key == "seven_day", !wasReset, let r = w.resets {
                            countdownText = countdown(r)
                        }
                        if island {
                            let label = countdownText ?? w.short
                            let lw = width(label, fLabel)
                            let pw = width(pct, fPct)
                            let useLabelW = alignColumns ? colLabelW[i] : lw
                            let usePctW = alignColumns ? colPctW[i] : pw
                            let bx = x + useLabelW + 6 * s
                            let px = bx + bw + 6 * s + (usePctW - pw)
                            let frac = CGFloat(max(0, min(1, percent / 100)))
                            ops.append(text(label, fLabel, dim, x, cy1))
                            ops.append {
                                track.setFill()
                                NSBezierPath(roundedRect: NSRect(x: bx, y: cy1 - bh / 2, width: bw, height: bh), xRadius: bh / 2, yRadius: bh / 2).fill()
                                if frac > 0 {
                                    c.setFill()
                                    let fw = max(bh, bw * frac)
                                    NSBezierPath(roundedRect: NSRect(x: bx, y: cy1 - bh / 2, width: fw, height: bh), xRadius: bh / 2, yRadius: bh / 2).fill()
                                }
                            }
                            ops.append(text(pct, fPct, c, px, cy1))
                            var subW: CGFloat = 0
                            if rowExpanded {
                                var sub: String
                                if let r = w.resets {
                                    if w.key == "five_hour" {
                                        sub = r <= nowUtc ? "resets now" : "resets at " + resetTime(r)
                                    } else {
                                        sub = "resets in " + until(r)
                                    }
                                } else {
                                    sub = w.long
                                }
                                if w.key != "five_hour" && w.key != "seven_day" {
                                    sub = w.long.replacingOccurrences(of: "Weekly ", with: "") + " - " + sub
                                }
                                subW = width(sub, fSmall)
                                ops.append(text(sub, fSmall, dim, x, cy2))
                            }
                            x = startX + (alignColumns ? colItemW[i] : max(useLabelW + 6 * s + bw + 6 * s + usePctW, subW))
                        } else {
                            var cdW: CGFloat = 0
                            if let cd = countdownText {
                                cdW = width(cd, fLabel)
                                ops.append(text(cd, fLabel, dim, x, cy1))
                            }
                            let pw = width(pct, fBig)
                            let px: CGFloat
                            if alignColumns {
                                px = x + (colHasCd[i] ? colLabelW[i] + 5 * s : 0) + (colPctW[i] - pw)
                                x = startX + colItemW[i]
                            } else {
                                let prefixW: CGFloat = countdownText != nil ? cdW + 5 * s : 0
                                px = x + prefixW
                                x = startX + prefixW + pw
                            }
                            ops.append(text(pct, fBig, c, px, cy1))
                        }
                        if i < wins.count - 1 { x += gap }
                    }
                    if stale, let note = rowState.errorBadge {
                        let nx = x + gap
                        ops.append(text(note, fLabel, amber, nx, cy1))
                        x = nx + width(note, fLabel)
                    }
                }
                totalH += rh
            }
        }

        let finalSize = NSSize(width: ceil(max(maxRowWidth, singleH)), height: ceil(totalH))
        return (finalSize, bands, splitRows, ops)
    }

    private func isReset(_ w: UsageWindow, _ nowUtc: Date) -> Bool {
        w.resets.map { $0 <= nowUtc } ?? false
    }

    private func effectivePercent(_ w: UsageWindow, _ nowUtc: Date) -> Double {
        isReset(w, nowUtc) ? 0 : w.percent
    }

    private func scheduleResetUiTimer(at targetUtc: Date, nowUtc: Date) {
        resetUiTimer?.invalidate()
        let delay = max(1.0, targetUtc.timeIntervalSince(nowUtc) + 1.0)
        let t = Timer(timeInterval: delay, repeats: false) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self = self, !self.claudeState.shuttingDown else { return }
                self.resetUiTimer = nil
                self.render()
                self.updateStatusItem()
            }
        }
        RunLoop.main.add(t, forMode: .common)
        resetUiTimer = t
    }

    @objc func render() {
        guard panel != nil, !claudeState.shuttingDown else { return }
        if dragging { pendingRender = true; return }
        let nowUtc = Date()
        let (rows, allHidden, nextResetUtc) = activeVisibleRows(nowUtc)
        if let target = nextResetUtc {
            scheduleResetUiTimer(at: target, nowUtc: nowUtc)
        } else {
            resetUiTimer?.invalidate()
            resetUiTimer = nil
        }

        if allHidden {
            hovered = false
            hoverTicks = 0
            if !pillHidden {
                pillHidden = true
                panel.orderOut(nil)
            }
            return
        }

        let expanded = hovered && st.expandOnHover && anyRowHasWindows(rows)
        let (size, bands, splitRows, ops) = layout(rows: rows, expanded: expanded)
        view.bands = bands
        view.splitRows = splitRows
        view.rowScale = scale
        view.ops = ops
        view.radius = min(size.height / 2, (bands.count > 1 ? 11 : 15) * scale)
        let origin = placement(size)
        panel.setFrame(NSRect(origin: origin, size: size), display: true)
        panel.alphaValue = CGFloat(st.opacity) / 100
        view.needsDisplay = true
        if pillHidden || !panel.isVisible {
            pillHidden = false
            panel.orderFrontRegardless()
        }
    }

    // MARK: placement

    func screen(for p: NSPoint) -> NSScreen {
        if let sc = NSScreen.screens.first(where: { NSMouseInRect(p, $0.frame, false) }) { return sc }
        var best = NSScreen.main ?? NSScreen.screens[0]
        var bestDist = CGFloat.greatestFiniteMagnitude
        for sc in NSScreen.screens {
            let f = sc.frame
            let dx = max(f.minX - p.x, 0, p.x - f.maxX), dy = max(f.minY - p.y, 0, p.y - f.maxY)
            if dx * dx + dy * dy < bestDist { bestDist = dx * dx + dy * dy; best = sc }
        }
        return best
    }

    func anchorPoint() -> NSPoint {
        if let p = st.position { return p }
        let vf = (NSScreen.main ?? NSScreen.screens[0]).visibleFrame
        return NSPoint(x: vf.maxX - 12, y: vf.maxY - 12)
    }

    func anchorOf(_ r: NSRect, _ vf: NSRect) -> NSPoint {
        let x: CGFloat
        if r.midX < vf.minX + vf.width / 3 { x = r.minX }
        else if r.midX > vf.minX + vf.width * 2 / 3 { x = r.maxX }
        else { x = r.midX }
        return NSPoint(x: x, y: r.midY > vf.midY ? r.maxY : r.minY)
    }

    func rectAt(_ a: NSPoint, _ size: NSSize, _ vf: NSRect) -> NSRect {
        var x: CGFloat
        if a.x < vf.minX + vf.width / 3 { x = a.x }
        else if a.x > vf.minX + vf.width * 2 / 3 { x = a.x - size.width }
        else { x = a.x - size.width / 2 }
        var y = a.y > vf.midY ? a.y - size.height : a.y
        x = max(vf.minX, min(x, vf.maxX - size.width))
        y = max(vf.minY, min(y, vf.maxY - size.height))
        return NSRect(x: x, y: y, width: size.width, height: size.height)
    }

    func placement(_ size: NSSize) -> NSPoint {
        let a = anchorPoint()
        return rectAt(a, size, screen(for: a).visibleFrame).origin
    }

    func horizontalAnchorAlign() -> Int {
        let a = anchorPoint()
        let vf = screen(for: a).visibleFrame
        if a.x < vf.minX + vf.width / 3 { return -1 }
        if a.x > vf.minX + vf.width * 2 / 3 { return 1 }
        return 0
    }

    // MARK: input

    func mouseDown(_ e: NSEvent) {
        if e.modifierFlags.contains(.control) { showMenu(e); return }
        downMouse = NSEvent.mouseLocation
        downOrigin = panel.frame.origin
        mouseMoved = false
        pendingRender = false
    }

    func mouseDragged(_ e: NSEvent) {
        if st.locked || e.modifierFlags.contains(.control) { return }
        let p = NSEvent.mouseLocation
        let dx = p.x - downMouse.x, dy = p.y - downMouse.y
        if !mouseMoved && abs(dx) + abs(dy) < 3 { return }
        mouseMoved = true
        dragging = true
        panel.setFrameOrigin(NSPoint(x: downOrigin.x + dx, y: downOrigin.y + dy))
    }

    func mouseUp(_ e: NSEvent) {
        if e.modifierFlags.contains(.control) { return }
        if mouseMoved {
            dragging = false
            pendingRender = false
            let r = panel.frame
            st.position = anchorOf(r, screen(for: NSPoint(x: r.midX, y: r.midY)).visibleFrame)
            render()
        } else {
            if pendingRender { pendingRender = false; render() }
            refreshNow()
        }
        mouseMoved = false
    }

    func showMenu(_ e: NSEvent) {
        NSMenu.popUpContextMenu(menu, with: e, for: view)
    }

    @objc func checkHover() {
        guard panel != nil, !dragging, !pillHidden else { return }
        guard st.expandOnHover else { hoverTicks = 0; hovered = false; return }
        let over = NSMouseInRect(NSEvent.mouseLocation, panel.frame, false)
        hoverTicks = over ? hoverTicks + 1 : 0
        let want = hoverTicks >= 2
        if want != hovered { hovered = want; render() }
    }

    // MARK: menu bar

    private func formatProviderTip(_ header: String, _ stState: UsageState, _ nowUtc: Date) -> [String] {
        var lines: [String] = [header]
        for w in stState.snapshot?.windows ?? [] where w.key == "five_hour" || w.key == "seven_day" {
            let pct = effectivePercent(w, nowUtc)
            let resetDesc: String
            if let r = w.resets, !isReset(w, nowUtc) {
                resetDesc = w.key == "five_hour" ? " (resets " + resetTime(r) + ")" : " (" + until(r) + ")"
            } else {
                resetDesc = ""
            }
            lines.append(w.long + ": " + pctText(pct) + resetDesc)
        }
        if let err = stState.errorMessage {
            var errLine = err
            if stState.phase == .staleBackoff, let retryIn = formatRetryIn(stState.nextFetchUtc, nowUtc: nowUtc) {
                errLine += " (retry in \(retryIn))"
            }
            lines.append(errLine)
        }
        return lines
    }

    func updateStatusItem() {
        guard !claudeState.shuttingDown, let button = statusItem?.button else { return }
        let nowUtc = Date()
        let showC = providerEnabled(.claude)
        let showA = providerEnabled(.antigravity)

        let cSession = showC ? claudeState.snapshot?.windows.first(where: { $0.key == "five_hour" }) : nil
        let aSession = showA ? agyState.snapshot?.windows.first(where: { $0.key == "five_hour" }) : nil
        let cPct = cSession.map { effectivePercent($0, nowUtc) }
        let aPct = aSession.map { effectivePercent($0, nowUtc) }
        let showStaleDot = (showC && claudeState.snapshot != nil && claudeState.errorBadge != nil) ||
                           (showA && agyState.snapshot != nil && agyState.errorBadge != nil)

        let img = NSImage(size: NSSize(width: 16, height: 16), flipped: false) { r in
            let center = NSPoint(x: r.midX, y: r.midY)
            if showC && showA {
                let outer = NSBezierPath(ovalIn: r.insetBy(dx: 1.75, dy: 1.75))
                outer.lineWidth = 2.0
                NSColor.tertiaryLabelColor.setStroke()
                outer.stroke()

                let inner = NSBezierPath(ovalIn: r.insetBy(dx: 4.75, dy: 4.75))
                inner.lineWidth = 1.8
                NSColor.tertiaryLabelColor.setStroke()
                inner.stroke()

                if let pct = cPct {
                    if pct > 0 {
                        let sweep = CGFloat(max(8, min(100, pct) * 3.6))
                        let arc = NSBezierPath()
                        arc.appendArc(withCenter: center, radius: 6.25, startAngle: 90, endAngle: 90 - sweep, clockwise: true)
                        arc.lineWidth = 2.0
                        arc.lineCapStyle = .round
                        colorFor(pct).setStroke()
                        arc.stroke()
                    }
                } else {
                    (self.claudeState.errorMessage != nil ? amber : accentColor).setFill()
                    NSBezierPath(ovalIn: NSRect(x: 6.5, y: 12.75, width: 3, height: 3)).fill()
                }

                if let pct = aPct {
                    if pct > 0 {
                        let sweep = CGFloat(max(8, min(100, pct) * 3.6))
                        let arc = NSBezierPath()
                        arc.appendArc(withCenter: center, radius: 3.25, startAngle: 90, endAngle: 90 - sweep, clockwise: true)
                        arc.lineWidth = 1.8
                        arc.lineCapStyle = .round
                        colorFor(pct).setStroke()
                        arc.stroke()
                    }
                } else {
                    (self.agyState.errorMessage != nil ? amber : agyAccent).setFill()
                    NSBezierPath(ovalIn: NSRect(x: 6.25, y: 6.25, width: 3.5, height: 3.5)).fill()
                }

                if showStaleDot {
                    amber.setFill()
                    NSBezierPath(ovalIn: NSRect(x: 11, y: 0.5, width: 4.5, height: 4.5)).fill()
                }
            } else {
                let single = showA ? self.agyState : self.claudeState
                let singlePct = showA ? aPct : cPct
                let hasError = single.errorMessage != nil
                let ring = NSBezierPath(ovalIn: r.insetBy(dx: 2, dy: 2))
                ring.lineWidth = 2.5
                NSColor.tertiaryLabelColor.setStroke()
                ring.stroke()
                if let pct = singlePct {
                    if pct > 0 {
                        let sweep = CGFloat(max(8, min(100, pct) * 3.6))
                        let arc = NSBezierPath()
                        arc.appendArc(withCenter: center, radius: r.width / 2 - 2, startAngle: 90, endAngle: 90 - sweep, clockwise: true)
                        arc.lineWidth = 2.5
                        arc.lineCapStyle = .round
                        colorFor(pct).setStroke()
                        arc.stroke()
                    }
                    if showStaleDot {
                        amber.setFill()
                        NSBezierPath(ovalIn: NSRect(x: 10.5, y: 0.5, width: 5, height: 5)).fill()
                    }
                } else {
                    let dotColor: NSColor = (!showC && !showA) ? dimColor : (hasError ? amber : (showA ? agyAccent : accentColor))
                    dotColor.setFill()
                    NSBezierPath(ovalIn: NSRect(x: 5.5, y: 5.5, width: 5, height: 5)).fill()
                }
            }
            return true
        }
        button.image = img
        if showC && showA {
            let cStr = cPct.map { pctText($0) } ?? "—"
            let aStr = aPct.map { pctText($0) } ?? "—"
            let pair = st.topProvider == "Antigravity" ? " \(aStr) · \(cStr)" : " \(cStr) · \(aStr)"
            button.title = (cPct != nil || aPct != nil) ? pair : ""
        } else if showC {
            button.title = cPct.map { " " + pctText($0) } ?? ""
        } else if showA {
            button.title = aPct.map { " " + pctText($0) } ?? ""
        } else {
            button.title = ""
        }

        var sections: [String] = []
        let orderedProviders: [ProviderId] = st.topProvider == "Antigravity" ? [.antigravity, .claude] : [.claude, .antigravity]
        for pid in orderedProviders {
            if pid == .claude && showC {
                let lines = formatProviderTip("Claude", claudeState, nowUtc)
                sections.append(lines.count > 1 ? lines.joined(separator: "\n") : "Claude: loading")
            } else if pid == .antigravity && showA {
                let lines = formatProviderTip("Antigravity (agy)", agyState, nowUtc)
                sections.append(lines.count > 1 ? lines.joined(separator: "\n") : "Antigravity (agy): loading")
            }
        }
        button.toolTip = sections.isEmpty ? "Claude Usage Island (no providers shown)" : sections.joined(separator: "\n\n")
    }

    // MARK: menu

    private func formatProviderMenuStatus(_ stState: UsageState, _ nowUtc: Date) -> String {
        var status: String
        if let snap = stState.snapshot {
            status = "Updated " + formatAgo(snap.fetched, nowUtc: nowUtc)
            if let err = stState.errorMessage {
                status += "  -  " + err
                if stState.phase == .staleBackoff, let retryIn = formatRetryIn(stState.nextFetchUtc, nowUtc: nowUtc) {
                    status += " (retry in \(retryIn))"
                }
            } else if stState.isFetching {
                status += "  -  Refreshing..."
            }
        } else {
            status = stState.errorMessage ?? "Loading \(stState.profile.name)..."
            if stState.phase == .staleBackoff, let retryIn = formatRetryIn(stState.nextFetchUtc, nowUtc: nowUtc) {
                status += " (retry in \(retryIn))"
            }
        }
        return "\(stState.profile.name): \(status)"
    }

    private func toggleProvider(_ id: ProviderId, enable: Bool) {
        if id == .claude { st.showClaude = enable }
        else { st.showAntigravity = enable }
        let now = Date()
        if id == .claude {
            applyEffects(.claude, enable ? UsageStateMachine.onAppLaunched(&claudeState, nowUtc: now) : UsageStateMachine.onProviderDisabled(&claudeState))
        } else {
            applyEffects(.antigravity, enable ? UsageStateMachine.onAppLaunched(&agyState, nowUtc: now) : UsageStateMachine.onProviderDisabled(&agyState))
        }
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let nowUtc = Date()
        let showC = providerEnabled(.claude)
        let showA = providerEnabled(.antigravity)

        let menuProviders: [ProviderId] = st.topProvider == "Antigravity" ? [.antigravity, .claude] : [.claude, .antigravity]
        for pid in menuProviders {
            if pid == .claude && showC {
                menu.addItem(NSMenuItem(title: formatProviderMenuStatus(claudeState, nowUtc), action: nil, keyEquivalent: ""))
            } else if pid == .antigravity && showA {
                menu.addItem(NSMenuItem(title: formatProviderMenuStatus(agyState, nowUtc), action: nil, keyEquivalent: ""))
            }
        }
        if !showC && !showA {
            menu.addItem(NSMenuItem(title: "No providers shown", action: nil, keyEquivalent: ""))
        }

        let canRefresh = (showC && !claudeState.isRateLimited(nowUtc)) || (showA && !agyState.isRateLimited(nowUtc))
        if canRefresh {
            menu.addItem(ActionItem("Refresh now") { [unowned self] in self.refreshNow() })
        } else {
            menu.addItem(NSMenuItem(title: "Refresh now", action: nil, keyEquivalent: ""))
        }
        menu.addItem(.separator())

        menu.addItem(ActionItem("Lock position", checked: st.locked) { [unowned self] in self.st.locked.toggle() })

        menu.addItem(submenu("Style", [
            ActionItem("Island (labels + bars)", checked: st.style == "Island") { [unowned self] in self.st.style = "Island"; self.changed() },
            ActionItem("Number only", checked: st.style == "Number") { [unowned self] in self.st.style = "Number"; self.changed() },
            .separator(),
            ActionItem("Expand on hover (reset times)", checked: st.expandOnHover) { [unowned self] in self.st.expandOnHover.toggle(); self.changed() },
        ]))

        menu.addItem(submenu("Show", [
            ActionItem("Claude", checked: showC) { [unowned self] in self.toggleProvider(.claude, enable: !showC) },
            ActionItem("Antigravity (agy)", checked: showA) { [unowned self] in self.toggleProvider(.antigravity, enable: !showA) },
            submenu("Top row", [
                ActionItem("Claude", checked: st.topProvider != "Antigravity") { [unowned self] in self.st.topProvider = "Claude"; self.changed() },
                ActionItem("Antigravity (agy)", checked: st.topProvider == "Antigravity") { [unowned self] in self.st.topProvider = "Antigravity"; self.changed() },
            ]),
            .separator(),
            ActionItem("Session limit (5h)", checked: st.showSession) { [unowned self] in self.st.showSession.toggle(); self.changed() },
            ActionItem("Weekly limit (7d)", checked: st.showWeekly) { [unowned self] in self.st.showWeekly.toggle(); self.changed() },
            ActionItem("Model-specific weekly limits (when reported)", checked: st.showModels) { [unowned self] in self.st.showModels.toggle(); self.changed() },
            ActionItem("Antigravity extra model limits", checked: st.showAgyModels) { [unowned self] in self.st.showAgyModels.toggle(); self.changed() },
            .separator(),
            ActionItem("Countdown labels (time until reset)", checked: st.countdownLabels) { [unowned self] in self.st.countdownLabels.toggle(); self.changed() },
            ActionItem("Hide when limits reached", checked: st.hideWhenLimitReached) { [unowned self] in self.st.hideWhenLimitReached.toggle(); self.changed() },
        ]))

        let sizeParent = NSMenuItem(title: "Size (\(st.sizePercent)%)", action: nil, keyEquivalent: "")
        let sizeSub = NSMenu(title: "Size")
        let sliderItem = NSMenuItem()
        sliderItem.view = SliderMenuView(value: st.sizePercent, minVal: 50, maxVal: 200) { [weak self, weak sizeParent] v in
            guard let self = self else { return }
            self.st.sizePercent = v
            sizeParent?.title = "Size (\(v)%)"
            self.render()
        }
        sizeSub.addItem(sliderItem)
        sizeSub.addItem(.separator())
        sizeSub.addItem(ActionItem("Reset (100%)", checked: st.sizePercent == 100) { [unowned self] in
            self.st.sizePercent = 100
            self.changed()
        })
        sizeParent.submenu = sizeSub
        menu.addItem(sizeParent)

        menu.addItem(submenu("Opacity", [100, 90, 75, 60, 40].map { v in
            ActionItem("\(v)%", checked: st.opacity == v) { [unowned self] in self.st.opacity = v; self.changed() }
        }))

        menu.addItem(submenu("Refresh every", [120, 300, 600, 900].map { v in
            ActionItem("\(v / 60) min", checked: st.refreshSeconds == v) { [unowned self] in
                self.st.refreshSeconds = v
                let now = Date()
                if self.providerEnabled(.claude) {
                    self.applyEffects(.claude, UsageStateMachine.onRefreshIntervalChanged(&self.claudeState, nowUtc: now, newRefreshSeconds: v))
                }
                if self.providerEnabled(.antigravity) {
                    self.applyEffects(.antigravity, UsageStateMachine.onRefreshIntervalChanged(&self.agyState, nowUtc: now, newRefreshSeconds: v))
                }
            }
        }))

        menu.addItem(.separator())
        menu.addItem(ActionItem("Click-through (use menu bar icon for menu)", checked: st.clickThrough) { [unowned self] in
            self.st.clickThrough.toggle()
            self.panel.ignoresMouseEvents = self.st.clickThrough
        })
        if #available(macOS 13.0, *) {
            let on = st.openAtLogin ?? (SMAppService.mainApp.status == .enabled)
            menu.addItem(ActionItem("Open at Login", checked: on) { [unowned self] in
                let next = !on
                do {
                    if next { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
                    self.st.openAtLogin = next
                    self.st.autostartConfigured = true
                } catch {
                    NSSound.beep()
                }
            })
        }
        menu.addItem(.separator())
        menu.addItem(ActionItem("Quit") { NSApp.terminate(nil) })
    }

    func submenu(_ title: String, _ items: [NSMenuItem]) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        let sub = NSMenu(title: title)
        for it in items { sub.addItem(it) }
        item.submenu = sub
        return item
    }

    func changed() {
        render()
        updateStatusItem()
    }
}

@main
enum Main {
    @MainActor static func main() {
        let app = NSApplication.shared
        let controller = AppController()
        app.delegate = controller
        app.setActivationPolicy(.accessory)
        app.run()
    }
}
