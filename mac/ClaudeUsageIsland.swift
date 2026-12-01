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
            "Style": "Island", "Size": "Medium",
            "ShowSession": true, "ShowWeekly": true, "ShowModels": true,
            "Opacity": 95, "RefreshSeconds": 300,
            "ClickThrough": false, "ExpandOnHover": true, "Locked": false, "CountdownLabels": false,
            "HideWhenLimitReached": false,
        ])
    }

    var style: String { get { d.string(forKey: "Style") ?? "Island" } set { d.set(newValue, forKey: "Style") } }
    var size: String { get { d.string(forKey: "Size") ?? "Medium" } set { d.set(newValue, forKey: "Size") } }
    var showSession: Bool { get { d.bool(forKey: "ShowSession") } set { d.set(newValue, forKey: "ShowSession") } }
    var showWeekly: Bool { get { d.bool(forKey: "ShowWeekly") } set { d.set(newValue, forKey: "ShowWeekly") } }
    var showModels: Bool { get { d.bool(forKey: "ShowModels") } set { d.set(newValue, forKey: "ShowModels") } }
    var opacity: Int { get { max(20, min(100, d.integer(forKey: "Opacity"))) } set { d.set(newValue, forKey: "Opacity") } }
    var refreshSeconds: Int { get { max(120, d.integer(forKey: "RefreshSeconds")) } set { d.set(newValue, forKey: "RefreshSeconds") } }
    var clickThrough: Bool { get { d.bool(forKey: "ClickThrough") } set { d.set(newValue, forKey: "ClickThrough") } }
    var expandOnHover: Bool { get { d.bool(forKey: "ExpandOnHover") } set { d.set(newValue, forKey: "ExpandOnHover") } }
    var locked: Bool { get { d.bool(forKey: "Locked") } set { d.set(newValue, forKey: "Locked") } }
    var countdownLabels: Bool { get { d.bool(forKey: "CountdownLabels") } set { d.set(newValue, forKey: "CountdownLabels") } }
    var hideWhenLimitReached: Bool { get { d.bool(forKey: "HideWhenLimitReached") } set { d.set(newValue, forKey: "HideWhenLimitReached") } }
    var autostartConfigured: Bool { get { d.bool(forKey: "AutostartConfigured") } set { d.set(newValue, forKey: "AutostartConfigured") } }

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
    private static let key = "LastUsage"

    static func save(_ snap: Snapshot) {
        let wins: [[String: Any]] = snap.windows.map { w in
            var d: [String: Any] = ["key": w.key, "short": w.short, "long": w.long, "percent": w.percent]
            if let r = w.resets { d["resets"] = r.timeIntervalSince1970 }
            return d
        }
        UserDefaults.standard.set(["fetched": snap.fetched.timeIntervalSince1970, "windows": wins], forKey: key)
    }

    static func load() -> Snapshot? {
        guard let d = UserDefaults.standard.dictionary(forKey: key),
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
}

struct FetchOutcome {
    var generation: UInt64
    var cancelled: Bool = false
    var success: Bool = false
    var snapshot: Snapshot? = nil
    var errorKind: UsageErrorKind = .none
    var statusCode: Int = 0
    var retryAfterUtc: Date? = nil
    var credFingerprint: String? = nil
    var credMtimeUtc: Date? = nil
}

struct UsageState {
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
        s.phase = .loading
        fx.startCredWatch = true
        beginFetch(&s, &fx, nowUtc: nowUtc, localOnlyFp: nil, skipExpiryCheck: false, countAsRequest: true)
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
        let localOnlyFp = authPaused ? s.lastCredFingerprint : nil
        if authPaused { fx.startCredWatch = true }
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
            fx.startCredWatch = true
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
            s.errorMessage = "Sign in to Claude Code first"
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

        case .authExpired:
            s.phase = .authExpired
            // Preserve last good snapshot per HANDOFF.md so the pill keeps showing numbers + "Login expired".
            s.errorKind = .authExpired
            s.errorMessage = "Login expired - open Claude Code"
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
        fx.stopCredWatch = true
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

    private static func parseDate(_ s: String) -> Date? {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let d = f.date(from: s) { return d }
        f.formatOptions = [.withInternetDateTime]
        if let d = f.date(from: s) { return d }
        let trimmed = s.replacingOccurrences(of: "\\.\\d+", with: "", options: .regularExpression)
        return f.date(from: trimmed)
    }
}

// MARK: - Helpers

let bgColor = NSColor(srgbRed: 18 / 255, green: 18 / 255, blue: 20 / 255, alpha: 236 / 255)
let borderColor = NSColor(white: 1, alpha: 46 / 255)
let dimColor = NSColor(srgbRed: 161 / 255, green: 161 / 255, blue: 170 / 255, alpha: 1)
let trackColor = NSColor(srgbRed: 60 / 255, green: 60 / 255, blue: 66 / 255, alpha: 1)
let accentColor = NSColor(srgbRed: 217 / 255, green: 119 / 255, blue: 87 / 255, alpha: 1)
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

// MARK: - Island view

final class IslandView: NSView {
    weak var controller: AppController?
    var ops: [() -> Void] = []
    var radius: CGFloat = 15

    override var isFlipped: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.clear.set()
        bounds.fill(using: .copy)
        let r = bounds.insetBy(dx: 0.5, dy: 0.5)
        let p = NSBezierPath(roundedRect: r, xRadius: radius, yRadius: radius)
        bgColor.setFill()
        p.fill()
        borderColor.setStroke()
        p.lineWidth = 1
        p.stroke()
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

    var state = UsageState()
    var hovered = false
    var hoverTicks = 0
    var dragging = false
    var pendingRender = false
    var pillHidden = false
    var mouseMoved = false
    var downMouse = NSPoint.zero
    var downOrigin = NSPoint.zero

    var inFlightTask: Task<Void, Never>?
    var pollTimer: Timer?
    var uiTimer: Timer?
    var hoverTimer: Timer?
    var credDebounceTimer: Timer?
    var resetUiTimer: Timer?
    var dirSource: DispatchSourceFileSystemObject?
    var fileSource: DispatchSourceFileSystemObject?

    func applicationDidFinishLaunching(_ notification: Notification) {
        let others = NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")
            .filter { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }
        if !others.isEmpty { NSApp.terminate(nil); return }

        // Open at Login is on by default; after the first run, respect whatever the user chose.
        if !st.autostartConfigured {
            if #available(macOS 13.0, *) { try? SMAppService.mainApp.register() }
            st.autostartConfigured = true
        }

        state.snapshot = SnapshotCache.load()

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
        applyEffects(UsageStateMachine.onAppLaunched(&state, nowUtc: Date()))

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
        applyEffects(UsageStateMachine.onShutdown(&state))
    }

    // MARK: data & state machine shell

    @objc func refreshNow() {
        applyEffects(UsageStateMachine.onManualRefresh(&state, nowUtc: Date()))
    }

    @objc func onWake() {
        applyEffects(UsageStateMachine.onSystemWake(&state, nowUtc: Date(), refreshSeconds: st.refreshSeconds))
    }

    @objc func uiTick() {
        applyEffects(UsageStateMachine.onUiClockTick())
    }

    private func scheduleOneShotPoll(at targetUtc: Date) {
        pollTimer?.invalidate()
        let delay = max(0.1, targetUtc.timeIntervalSinceNow)
        let t = Timer(timeInterval: delay, repeats: false) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self = self else { return }
                self.pollTimer = nil
                self.applyEffects(UsageStateMachine.onPollTimerFired(&self.state, nowUtc: Date()))
            }
        }
        RunLoop.main.add(t, forMode: .common)
        pollTimer = t
    }

    private func scheduleCredDebounce() {
        guard !state.shuttingDown else { return }
        credDebounceTimer?.invalidate()
        let t = Timer(timeInterval: 0.3, repeats: false) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self = self else { return }
                self.credDebounceTimer = nil
                self.ensureFileWatcher()
                self.applyEffects(UsageStateMachine.onCredentialsChanged(&self.state, nowUtc: Date()))
            }
        }
        RunLoop.main.add(t, forMode: .common)
        credDebounceTimer = t
    }

    private func ensureFileWatcher() {
        guard !state.shuttingDown, fileSource == nil else { return }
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
        guard !state.shuttingDown else { return }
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

    private func startWorkerFetch(generation: UInt64, localOnlyFp: String?, skipExpiryCheck: Bool) {
        inFlightTask?.cancel()
        inFlightTask = Task(priority: .utility) { [weak self] in
            let outcome = await UsageClient.fetch(generation: generation, localOnlyFp: localOnlyFp, skipExpiryCheck: skipExpiryCheck)
            guard let self = self, !self.state.shuttingDown else { return }
            self.applyEffects(UsageStateMachine.onFetchCompleted(&self.state, nowUtc: Date(), refreshSeconds: self.st.refreshSeconds, outcome: outcome))
            if outcome.success, let snap = outcome.snapshot, self.state.snapshot?.fetched == snap.fetched { SnapshotCache.save(snap) }
        }
    }

    private func applyEffects(_ fx: StateEffects) {
        if fx.cancelInFlight {
            inFlightTask?.cancel()
            inFlightTask = nil
        }
        if fx.stopAllTimers {
            pollTimer?.invalidate(); pollTimer = nil
            uiTimer?.invalidate(); uiTimer = nil
            hoverTimer?.invalidate(); hoverTimer = nil
            credDebounceTimer?.invalidate(); credDebounceTimer = nil
            resetUiTimer?.invalidate(); resetUiTimer = nil
        } else if fx.stopPollTimer {
            pollTimer?.invalidate(); pollTimer = nil
        }
        if fx.stopCredWatch { stopCredWatcher() }
        if fx.startCredWatch { ensureCredWatcher() }
        if let target = fx.schedulePollAtUtc, !state.shuttingDown {
            scheduleOneShotPoll(at: target)
        }
        if fx.startFetch && !state.shuttingDown {
            startWorkerFetch(generation: fx.fetchGeneration, localOnlyFp: fx.localOnlyFingerprint, skipExpiryCheck: fx.skipExpiryCheck)
        }
        if fx.renderUi && !state.shuttingDown {
            render()
            updateStatusItem()
        }
    }

    func visibleWindows() -> [UsageWindow] {
        guard let snap = state.snapshot else { return [] }
        return snap.windows.filter { w in
            switch w.key {
            case "five_hour": return st.showSession
            case "seven_day": return st.showWeekly
            default: return st.showModels
            }
        }
    }

    // MARK: drawing

    var scale: CGFloat { st.size == "Small" ? 0.85 : st.size == "Large" ? 1.3 : 1 }

    func layout(expanded: Bool) -> (NSSize, [() -> Void]) {
        let s = scale
        let wins = visibleWindows()
        let island = expanded || st.style == "Island"
        // While the login is expired (e.g. after a restart, until Claude Code/OpenCode renews it), show the last
        // numbers dimmed with no badge; the menu and menu bar tooltip still say why.
        let quiet = state.phase == .authExpired && state.snapshot != nil
        let stale = state.snapshot != nil && state.errorBadge != nil && !quiet
        let alpha: CGFloat = quiet ? 115 / 255 : 1
        let dim = dimColor.withAlphaComponent(alpha), track = trackColor.withAlphaComponent(alpha)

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
        var h: CGFloat = (island ? (expanded ? 44 : 30) : 26) * s
        var x = padX
        let cy1 = expanded ? 16 * s : h / 2
        let cy2 = 31 * s
        var ops: [() -> Void] = []

        if wins.isEmpty {
            h = (island ? 30 : 26) * s
            let msg = state.errorMessage ?? (state.snapshot == nil ? "Claude usage..." : "Nothing selected")
            ops.append(text(msg, fLabel, state.errorMessage != nil ? amber : textColor, x, h / 2))
            x += width(msg, fLabel)
        } else {
            let gap: CGFloat = (island ? 14 : 12) * s
            for (i, w) in wins.enumerated() {
                // A window whose reset time has passed (e.g. overnight, shown from the cache) starts again at 0%.
                let wasReset = w.resets.map { $0.timeIntervalSinceNow <= 0 } ?? false
                let percent = wasReset ? 0 : w.percent
                let c = colorFor(percent).withAlphaComponent(alpha)
                let pct = pctText(percent)
                let startX = x
                var countdownText: String? = nil
                if st.countdownLabels, !wasReset, let r = w.resets {
                    if w.key == "five_hour" { countdownText = resetTime(r) }
                    else if w.key == "seven_day" { countdownText = countdown(r) }
                }
                if island {
                    let label = countdownText ?? w.short
                    let lw = width(label, fLabel), pw = width(pct, fPct)
                    let bw = 34 * s, bh = 5 * s
                    let bx = x + lw + 6 * s, px = bx + bw + 6 * s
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
                    var itemW = px + pw - x
                    if expanded {
                        var sub: String
                        if let r = w.resets {
                            if w.key == "five_hour" {
                                sub = r.timeIntervalSinceNow <= 0 ? "resets now" : "resets at " + resetTime(r)
                            } else {
                                sub = "resets in " + until(r)
                            }
                        } else {
                            sub = w.long
                        }
                        if w.key != "five_hour" && w.key != "seven_day" { sub = w.long.replacingOccurrences(of: "Weekly ", with: "") + " - " + sub }
                        ops.append(text(sub, fSmall, dim, x, cy2))
                        itemW = max(itemW, width(sub, fSmall))
                    }
                    x = startX + itemW
                } else {
                    if let cd = countdownText {
                        ops.append(text(cd, fLabel, dim, x, h / 2))
                        x += width(cd, fLabel) + 5 * s
                    }
                    ops.append(text(pct, fBig, c, x, h / 2))
                    x += width(pct, fBig)
                }
                if i < wins.count - 1 { x += gap }
            }
            if stale, let note = state.errorBadge {
                let nx = x + gap
                ops.append(text(note, fLabel, amber, nx, island ? cy1 : h / 2))
                x = nx + width(note, fLabel)
            }
        }

        x += padX
        return (NSSize(width: ceil(max(x, h)), height: ceil(h)), ops)
    }

    private func isReset(_ w: UsageWindow, _ nowUtc: Date) -> Bool {
        w.resets.map { $0 <= nowUtc } ?? false
    }

    private func effectivePercent(_ w: UsageWindow, _ nowUtc: Date) -> Double {
        isReset(w, nowUtc) ? 0 : w.percent
    }

    private func limitsReached(_ nowUtc: Date) -> (Bool, Date?) {
        guard st.hideWhenLimitReached else { return (false, nil) }
        let wins = visibleWindows()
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

    private func scheduleResetUiTimer(at targetUtc: Date, nowUtc: Date) {
        resetUiTimer?.invalidate()
        let delay = max(1.0, targetUtc.timeIntervalSince(nowUtc) + 1.0)
        let t = Timer(timeInterval: delay, repeats: false) { [weak self] _ in
            Task { @MainActor [weak self] in
                guard let self = self, !self.state.shuttingDown else { return }
                self.resetUiTimer = nil
                self.render()
                self.updateStatusItem()
            }
        }
        RunLoop.main.add(t, forMode: .common)
        resetUiTimer = t
    }

    @objc func render() {
        guard panel != nil, !state.shuttingDown else { return }
        if dragging { pendingRender = true; return }
        let nowUtc = Date()
        let (reached, nextResetUtc) = limitsReached(nowUtc)
        if reached {
            hovered = false
            hoverTicks = 0
            if !pillHidden {
                pillHidden = true
                panel.orderOut(nil)
            }
            if let target = nextResetUtc {
                scheduleResetUiTimer(at: target, nowUtc: nowUtc)
            } else {
                resetUiTimer?.invalidate()
                resetUiTimer = nil
            }
            return
        }

        resetUiTimer?.invalidate()
        resetUiTimer = nil
        let expanded = hovered && st.expandOnHover && !visibleWindows().isEmpty
        let (size, ops) = layout(expanded: expanded)
        view.ops = ops
        view.radius = min(size.height / 2, 15 * scale)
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
        let over = NSMouseInRect(NSEvent.mouseLocation, panel.frame, false)
        hoverTicks = over ? hoverTicks + 1 : 0
        let want = hoverTicks >= 2
        if want != hovered { hovered = want; render() }
    }

    // MARK: menu bar

    func updateStatusItem() {
        guard !state.shuttingDown, let button = statusItem?.button else { return }
        let nowUtc = Date()
        let session = state.snapshot?.windows.first { $0.key == "five_hour" }
        let sessionPct = session.map { effectivePercent($0, nowUtc) }
        let hasError = state.errorMessage != nil
        let showStaleDot = session != nil && state.errorBadge != nil
        let img = NSImage(size: NSSize(width: 16, height: 16), flipped: false) { r in
            let center = NSPoint(x: r.midX, y: r.midY)
            let ring = NSBezierPath(ovalIn: r.insetBy(dx: 2, dy: 2))
            ring.lineWidth = 2.5
            NSColor.tertiaryLabelColor.setStroke()
            ring.stroke()
            if let pct = sessionPct {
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
                (hasError ? amber : accentColor).setFill()
                NSBezierPath(ovalIn: NSRect(x: 5.5, y: 5.5, width: 5, height: 5)).fill()
            }
            return true
        }
        button.image = img
        button.title = sessionPct.map { " " + pctText($0) } ?? ""

        var tip: [String] = []
        for w in state.snapshot?.windows ?? [] where w.key == "five_hour" || w.key == "seven_day" {
            let pct = effectivePercent(w, nowUtc)
            let resetDesc: String
            if let r = w.resets, !isReset(w, nowUtc) {
                resetDesc = w.key == "five_hour" ? " (resets " + resetTime(r) + ")" : " (" + until(r) + ")"
            } else {
                resetDesc = ""
            }
            tip.append(w.long + ": " + pctText(pct) + resetDesc)
        }
        if let err = state.errorMessage {
            var errLine = err
            if state.phase == .staleBackoff, let retryIn = formatRetryIn(state.nextFetchUtc, nowUtc: nowUtc) {
                errLine += " (retry in \(retryIn))"
            }
            tip.append(errLine)
        }
        button.toolTip = tip.isEmpty ? "Claude usage" : tip.joined(separator: "\n")
    }

    // MARK: menu

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        let nowUtc = Date()

        var status: String
        if let snap = state.snapshot {
            status = "Updated " + formatAgo(snap.fetched, nowUtc: nowUtc)
            if let err = state.errorMessage {
                status += "  -  " + err
                if state.phase == .staleBackoff, let retryIn = formatRetryIn(state.nextFetchUtc, nowUtc: nowUtc) {
                    status += " (retry in \(retryIn))"
                }
            } else if state.isFetching {
                status += "  -  Refreshing..."
            }
        } else {
            status = state.errorMessage ?? "Loading usage..."
            if state.phase == .staleBackoff, let retryIn = formatRetryIn(state.nextFetchUtc, nowUtc: nowUtc) {
                status += " (retry in \(retryIn))"
            }
        }
        menu.addItem(NSMenuItem(title: status, action: nil, keyEquivalent: ""))
        if state.isRateLimited(nowUtc) {
            menu.addItem(NSMenuItem(title: "Refresh now", action: nil, keyEquivalent: ""))
        } else {
            menu.addItem(ActionItem("Refresh now") { [unowned self] in self.refreshNow() })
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
            ActionItem("Session limit (5h)", checked: st.showSession) { [unowned self] in self.st.showSession.toggle(); self.changed() },
            ActionItem("Weekly limit (7d)", checked: st.showWeekly) { [unowned self] in self.st.showWeekly.toggle(); self.changed() },
            ActionItem("Model-specific weekly limits (when reported)", checked: st.showModels) { [unowned self] in self.st.showModels.toggle(); self.changed() },
            .separator(),
            ActionItem("Countdown labels (time until reset)", checked: st.countdownLabels) { [unowned self] in self.st.countdownLabels.toggle(); self.changed() },
            ActionItem("Hide when limits reached", checked: st.hideWhenLimitReached) { [unowned self] in self.st.hideWhenLimitReached.toggle(); self.changed() },
        ]))

        menu.addItem(submenu("Size", ["Small", "Medium", "Large"].map { v in
            ActionItem(v, checked: st.size == v) { [unowned self] in self.st.size = v; self.changed() }
        }))

        menu.addItem(submenu("Opacity", [100, 90, 75, 60, 40].map { v in
            ActionItem("\(v)%", checked: st.opacity == v) { [unowned self] in self.st.opacity = v; self.changed() }
        }))

        menu.addItem(submenu("Refresh every", [120, 300, 600, 900].map { v in
            ActionItem("\(v / 60) min", checked: st.refreshSeconds == v) { [unowned self] in
                self.st.refreshSeconds = v
                self.applyEffects(UsageStateMachine.onRefreshIntervalChanged(&self.state, nowUtc: Date(), newRefreshSeconds: v))
            }
        }))

        menu.addItem(.separator())
        menu.addItem(ActionItem("Click-through (use menu bar icon for menu)", checked: st.clickThrough) { [unowned self] in
            self.st.clickThrough.toggle()
            self.panel.ignoresMouseEvents = self.st.clickThrough
        })
        if #available(macOS 13.0, *) {
            let on = SMAppService.mainApp.status == .enabled
            menu.addItem(ActionItem("Open at Login", checked: on) {
                do {
                    if on { try SMAppService.mainApp.unregister() } else { try SMAppService.mainApp.register() }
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
