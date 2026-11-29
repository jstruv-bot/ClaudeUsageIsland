// Claude Usage Island for macOS - a tiny always-on-top overlay showing your Claude usage limits.
// Reads the Claude Code login (read-only) from the "Claude Code-credentials" Keychain item, falling back to
// ~/.claude/.credentials.json, and polls https://api.anthropic.com/api/oauth/usage.

import AppKit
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

enum UsageClient {
    static func readToken() -> String? {
        if let data = keychainItem(), let t = accessToken(data) { return t }
        let dir = ProcessInfo.processInfo.environment["CLAUDE_CONFIG_DIR"] ?? (NSHomeDirectory() + "/.claude")
        if let data = FileManager.default.contents(atPath: dir + "/.credentials.json"), let t = accessToken(data) { return t }
        return nil
    }

    // Claude Code creates this item with /usr/bin/security, which is on the item's access list, so reading it
    // through the same tool doesn't prompt.
    private static func keychainItem() -> Data? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/security")
        p.arguments = ["find-generic-password", "-s", "Claude Code-credentials", "-w"]
        let out = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        do { try p.run() } catch { return nil }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return p.terminationStatus == 0 ? data : nil
    }

    private static func accessToken(_ data: Data) -> String? {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let oauth = root["claudeAiOauth"] as? [String: Any],
              let token = oauth["accessToken"] as? String, !token.isEmpty else { return nil }
        return token
    }

    // For testing against a local mock server; only localhost URLs are accepted so the token can't be sent elsewhere.
    static func apiURL() -> URL {
        if let o = ProcessInfo.processInfo.environment["CLAUDE_USAGE_ISLAND_API_URL"],
           o.hasPrefix("http://127.0.0.1:") || o.hasPrefix("http://localhost:"), let u = URL(string: o) { return u }
        return URL(string: "https://api.anthropic.com/api/oauth/usage")!
    }

    static func parseRetryAfter(_ v: String?) -> Int {
        guard let v = v?.trimmingCharacters(in: .whitespaces), !v.isEmpty else { return 0 }
        if let secs = Int(v) { return max(0, secs) }
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
        if let d = f.date(from: v) { return max(0, Int(d.timeIntervalSinceNow)) }
        return 0
    }

    // retryAfter: -1 unless the server rate-limited us (then the Retry-After value, or 0 if it sent none).
    static func fetch() async -> (Snapshot?, String?, Int) {
        guard let token = readToken() else { return (nil, "Sign in to Claude Code first", -1) }
        var req = URLRequest(url: apiURL(), timeoutInterval: 15)
        req.setValue("Bearer " + token, forHTTPHeaderField: "Authorization")
        req.setValue("oauth-2025-04-20", forHTTPHeaderField: "anthropic-beta")
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        req.setValue("claude-usage-island-mac/1.0", forHTTPHeaderField: "User-Agent")
        let data: Data
        let http: HTTPURLResponse?
        do {
            let (d, resp) = try await URLSession.shared.data(for: req)
            data = d
            http = resp as? HTTPURLResponse
        } catch {
            return (nil, "Offline", -1)
        }
        let code = http?.statusCode ?? 0
        if code == 401 || code == 403 { return (nil, "Login expired - open Claude Code", -1) }
        if code == 429 { return (nil, "Rate limited", parseRetryAfter(http?.value(forHTTPHeaderField: "Retry-After"))) }
        if code != 200 { return (nil, "Usage API error \(code)", -1) }
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return (nil, "Unexpected response", -1) }
        var snap = Snapshot(windows: [], fetched: Date())
        add(&snap, root, "five_hour", "5h", "Session (5h)")
        add(&snap, root, "seven_day", "7d", "Weekly")
        add(&snap, root, "seven_day_opus", "Opus", "Weekly Opus")
        add(&snap, root, "seven_day_sonnet", "Sonnet", "Weekly Sonnet")
        if snap.windows.isEmpty { return (nil, "No limits reported", -1) }
        return (snap, nil, -1)
    }

    private static func add(_ snap: inout Snapshot, _ root: [String: Any], _ key: String, _ short: String, _ long: String) {
        guard let w = root[key] as? [String: Any], let pct = (w["utilization"] as? NSNumber)?.doubleValue else { return }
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

    var snapshot: Snapshot?
    var lastError: String?
    var fetching = false
    var hovered = false
    var hoverTicks = 0
    var dragging = false
    var mouseMoved = false
    var downMouse = NSPoint.zero
    var downOrigin = NSPoint.zero

    var blockedUntil = Date.distantPast
    var lastRequest = Date.distantPast
    var rateLimitStreak = 0

    var refreshTimer: Timer?
    var retryTimer: Timer?
    var uiTimer: Timer?
    var hoverTimer: Timer?

    func applicationDidFinishLaunching(_ notification: Notification) {
        let others = NSRunningApplication.runningApplications(withBundleIdentifier: Bundle.main.bundleIdentifier ?? "")
            .filter { $0.processIdentifier != ProcessInfo.processInfo.processIdentifier }
        if !others.isEmpty { NSApp.terminate(nil); return }

        // Open at Login is on by default; after the first run, respect whatever the user chose.
        if !st.autostartConfigured {
            if #available(macOS 13.0, *) { try? SMAppService.mainApp.register() }
            st.autostartConfigured = true
        }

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

        render()
        panel.orderFrontRegardless()
        updateStatusItem()
        refreshNow(manual: false)
        scheduleRefresh()
        uiTimer = Timer.scheduledTimer(timeInterval: 30, target: self, selector: #selector(uiTick), userInfo: nil, repeats: true)
        hoverTimer = Timer.scheduledTimer(timeInterval: 0.12, target: self, selector: #selector(checkHover), userInfo: nil, repeats: true)
    }

    func scheduleRefresh() {
        refreshTimer?.invalidate()
        refreshTimer = Timer.scheduledTimer(timeInterval: TimeInterval(st.refreshSeconds), target: self,
                                            selector: #selector(scheduledRefresh), userInfo: nil, repeats: true)
    }

    // MARK: data

    // The usage endpoint is rate-limited per Claude login (shared with Claude Code and other tools), and retrying
    // while limited keeps it limited. So after a 429 we send nothing until the wait is over, not even on a click.
    var rateLimited: Bool { Date() < blockedUntil }

    @objc func scheduledRefresh() { refreshNow(manual: false) }

    func refreshNow(manual: Bool) {
        if fetching || rateLimited { return }
        if manual && Date().timeIntervalSince(lastRequest) < 30 { return }
        fetching = true
        lastRequest = Date()
        Task {
            let (snap, err, retryAfter) = await UsageClient.fetch()
            self.fetching = false
            if let snap = snap {
                self.snapshot = snap
                self.lastError = nil
                self.rateLimitStreak = 0
            } else if retryAfter >= 0 {
                self.onRateLimited(retryAfter)
            } else {
                self.lastError = err
            }
            self.render()
            self.updateStatusItem()
        }
    }

    func onRateLimited(_ retryAfter: Int) {
        rateLimitStreak += 1
        // Without a usable Retry-After, back off 5, 10, 20, 40 min, then hourly.
        var wait = retryAfter > 0 ? retryAfter : 300 << min(rateLimitStreak - 1, 4)
        wait = max(60, min(3600, wait))
        blockedUntil = Date().addingTimeInterval(TimeInterval(wait))
        let f = DateFormatter()
        f.timeStyle = .short
        lastError = "Rate limited, retrying at " + f.string(from: blockedUntil)
        retryTimer?.invalidate()
        retryTimer = Timer.scheduledTimer(timeInterval: TimeInterval(wait + 1), target: self,
                                          selector: #selector(scheduledRefresh), userInfo: nil, repeats: false)
    }

    @objc func uiTick() {
        render()
        updateStatusItem()
    }

    func visibleWindows() -> [UsageWindow] {
        guard let snap = snapshot else { return [] }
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
        let stale = snapshot != nil && lastError != nil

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
            let msg = lastError ?? (snapshot == nil ? "Claude usage..." : "Nothing selected")
            ops.append(text(msg, fLabel, lastError != nil ? amber : textColor, x, h / 2))
            x += width(msg, fLabel)
        } else {
            let gap: CGFloat = (island ? 14 : 12) * s
            for (i, w) in wins.enumerated() {
                let c = colorFor(w.percent)
                let pct = pctText(w.percent)
                let startX = x
                var countdownText: String? = nil
                if (w.key == "five_hour" || w.key == "seven_day") && st.countdownLabels, let r = w.resets { countdownText = countdown(r) }
                if island {
                    let label = countdownText ?? w.short
                    let lw = width(label, fLabel), pw = width(pct, fPct)
                    let bw = 34 * s, bh = 5 * s
                    let bx = x + lw + 6 * s, px = bx + bw + 6 * s
                    let frac = CGFloat(max(0, min(1, w.percent / 100)))
                    ops.append(text(label, fLabel, dimColor, x, cy1))
                    ops.append {
                        trackColor.setFill()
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
                        var sub = w.resets != nil ? "resets in " + until(w.resets) : w.long
                        if w.key != "five_hour" && w.key != "seven_day" { sub = w.long.replacingOccurrences(of: "Weekly ", with: "") + " - " + sub }
                        ops.append(text(sub, fSmall, dimColor, x, cy2))
                        itemW = max(itemW, width(sub, fSmall))
                    }
                    x = startX + itemW
                } else {
                    if let cd = countdownText {
                        ops.append(text(cd, fLabel, dimColor, x, h / 2))
                        x += width(cd, fLabel) + 5 * s
                    }
                    ops.append(text(pct, fBig, c, x, h / 2))
                    x += width(pct, fBig)
                }
                if i < wins.count - 1 { x += gap }
            }
            if stale, let err = lastError {
                let note = err.components(separatedBy: " - ")[0].components(separatedBy: ",")[0]
                let nx = x + gap
                ops.append(text(note, fLabel, amber, nx, island ? cy1 : h / 2))
                x = nx + width(note, fLabel)
            }
        }

        x += padX
        return (NSSize(width: ceil(max(x, h)), height: ceil(h)), ops)
    }

    @objc func render() {
        guard panel != nil else { return }
        let expanded = hovered && st.expandOnHover && !visibleWindows().isEmpty
        let (size, ops) = layout(expanded: expanded)
        view.ops = ops
        view.radius = min(size.height / 2, 15 * scale)
        let origin = dragging ? panel.frame.origin : placement(size)
        panel.setFrame(NSRect(origin: origin, size: size), display: true)
        panel.alphaValue = CGFloat(st.opacity) / 100
        view.needsDisplay = true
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
            let r = panel.frame
            st.position = anchorOf(r, screen(for: NSPoint(x: r.midX, y: r.midY)).visibleFrame)
            render()
        } else {
            refreshNow(manual: true)
        }
        mouseMoved = false
    }

    func showMenu(_ e: NSEvent) {
        NSMenu.popUpContextMenu(menu, with: e, for: view)
    }

    @objc func checkHover() {
        guard panel != nil else { return }
        let over = NSMouseInRect(NSEvent.mouseLocation, panel.frame, false)
        hoverTicks = over ? hoverTicks + 1 : 0
        let want = hoverTicks >= 2
        if want != hovered { hovered = want; render() }
    }

    // MARK: menu bar

    func updateStatusItem() {
        guard let button = statusItem?.button else { return }
        let session = snapshot?.windows.first { $0.key == "five_hour" }
        let img = NSImage(size: NSSize(width: 16, height: 16), flipped: false) { r in
            let center = NSPoint(x: r.midX, y: r.midY)
            let ring = NSBezierPath(ovalIn: r.insetBy(dx: 2, dy: 2))
            ring.lineWidth = 2.5
            NSColor.tertiaryLabelColor.setStroke()
            ring.stroke()
            if let sw = session, sw.percent > 0 {
                let sweep = CGFloat(max(8, min(100, sw.percent) * 3.6))
                let arc = NSBezierPath()
                arc.appendArc(withCenter: center, radius: r.width / 2 - 2, startAngle: 90, endAngle: 90 - sweep, clockwise: true)
                arc.lineWidth = 2.5
                arc.lineCapStyle = .round
                colorFor(sw.percent).setStroke()
                arc.stroke()
            }
            return true
        }
        button.image = img
        button.title = session.map { " " + pctText($0.percent) } ?? ""

        var tip: [String] = []
        for w in snapshot?.windows ?? [] where w.key == "five_hour" || w.key == "seven_day" {
            tip.append(w.long + ": " + pctText(w.percent) + (w.resets != nil ? " (" + until(w.resets) + ")" : ""))
        }
        if let err = lastError { tip.append(err) }
        button.toolTip = tip.isEmpty ? "Claude usage" : tip.joined(separator: "\n")
    }

    // MARK: menu

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()

        let status: String
        if let snap = snapshot {
            let ago = Int(Date().timeIntervalSince(snap.fetched) / 60)
            status = "Updated " + (ago < 1 ? "just now" : "\(ago) min ago") + (lastError != nil ? "  -  " + lastError! : "")
        } else {
            status = lastError ?? "Loading usage..."
        }
        menu.addItem(NSMenuItem(title: status, action: nil, keyEquivalent: ""))
        if rateLimited {
            menu.addItem(NSMenuItem(title: "Refresh now", action: nil, keyEquivalent: ""))
        } else {
            menu.addItem(ActionItem("Refresh now") { [unowned self] in self.refreshNow(manual: true) })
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
                self.scheduleRefresh()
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
