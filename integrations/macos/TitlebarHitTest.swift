import ApplicationServices
import CoreGraphics
import Foundation

/// Optional role-only pointer metadata. All Accessibility IPC runs on a utility queue.
/// Missing permission, unknown roles, covered windows and old samples produce no classification.
final class TitlebarHitTest: @unchecked Sendable {
    private struct Request: Equatable {
        let windowID: CGWindowID
        let frame: CGRect
        let point: CGPoint
    }
    private let queue = DispatchQueue(label: "sill.titlebar-hit", qos: .utility)
    private let lock = NSLock()
    private var running = false
    private var started = -Double.infinity
    private var cached: (request: Request, at: Double, hit: String?)?

    /// Called only for clients that opt in, and only for a selected window source.
    /// An exact point and frame match prevents a delayed result being reused after a move.
    func sample(windowID: CGWindowID, frame: CGRect, point: CGPoint) -> String? {
        let request = Request(windowID: windowID, frame: frame, point: point)
        let now = ProcessInfo.processInfo.systemUptime
        lock.lock()
        let result = cached.flatMap { $0.request == request && now - $0.at < 0.15 ? $0.hit : nil }
        let schedule = !running && now - started >= 0.1
        if schedule { running = true; started = now }
        lock.unlock()
        if schedule {
            queue.async { [self] in
                let hit = Self.read(request, started: now)
                lock.lock()
                cached = (request, now, hit)
                running = false
                lock.unlock()
            }
        }
        return result
    }

    private static func read(_ request: Request, started: Double) -> String? {
        // This check never requests permission or activates another application.
        guard ProcessInfo.processInfo.systemUptime - started < 0.12,
              AXIsProcessTrusted(), request.frame.contains(request.point),
              let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID)
                as? [[String: Any]] else { return nil }
        // The first window at the point must be the selected source, including overlays and menus.
        // CGEvent, window server bounds and Accessibility all use global top-left desktop points.
        guard let top = list.first(where: { info in
            guard let bounds = bounds(info) else { return false }
            return bounds.contains(request.point) && (info[kCGWindowAlpha as String] as? Double ?? 1) > 0
        }), top[kCGWindowNumber as String] as? CGWindowID == request.windowID,
           let pid = top[kCGWindowOwnerPID as String] as? pid_t,
           let currentFrame = bounds(top), sameFrame(currentFrame, request.frame) else { return nil }

        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.02)
        var found: AXUIElement?
        guard AXUIElementCopyElementAtPosition(app, Float(request.point.x), Float(request.point.y), &found) == .success,
              let hit = found else { return nil }
        var current = hit
        var classification: String?
        var window: AXUIElement?
        // Inspect only the hit and a bounded parent chain. Never enumerate the app's contents.
        for _ in 0..<12 {
            guard ProcessInfo.processInfo.systemUptime - started < 0.12 else { return nil }
            AXUIElementSetMessagingTimeout(current, 0.02)
            var owner: pid_t = 0
            guard AXUIElementGetPid(current, &owner) == .success, owner == pid,
                  let role = attribute(current, "AXRole") as? String else { return nil }
            if role == "AXWindow" { window = current; break }
            if ["AXTextField", "AXTextArea", "AXComboBox", "AXSearchField"].contains(role) {
                classification = "text"
            } else if classification == nil && ["AXButton", "AXPopUpButton", "AXMenuButton", "AXCheckBox",
                "AXRadioButton", "AXSlider", "AXIncrementor", "AXList", "AXTable", "AXOutline",
                "AXMenu", "AXMenuItem", "AXTabGroup", "AXLink"].contains(role) {
                classification = "control"
            }
            guard let parent = element(attribute(current, "AXParent")), !CFEqual(parent, current) else { return nil }
            current = parent
        }
        guard let window, let windowFrame = frame(window), sameFrame(windowFrame, request.frame),
              ProcessInfo.processInfo.systemUptime - started < 0.12 else { return nil }
        if let classification { return classification }
        // A toolbar or window container does not establish a draggable area. Only the window's
        // own static title element, hit directly and exposing no actions, confirms background.
        guard attribute(window, "AXSubrole") as? String == "AXStandardWindow",
              let title = element(attribute(window, "AXTitleUIElement")), CFEqual(hit, title),
              attribute(hit, "AXRole") as? String == "AXStaticText",
              let titleFrame = frame(hit), titleFrame.contains(request.point) else { return nil }
        var actions: CFArray?
        var movable = DarwinBoolean(false)
        guard AXUIElementCopyActionNames(hit, &actions) == .success, let actions,
              CFArrayGetCount(actions) == 0,
              AXUIElementIsAttributeSettable(window, "AXPosition" as CFString, &movable) == .success,
              movable.boolValue,
              ProcessInfo.processInfo.systemUptime - started < 0.12 else { return nil }
        return "background"
    }

    private static func attribute(_ element: AXUIElement, _ name: String) -> CFTypeRef? {
        var value: CFTypeRef?
        return AXUIElementCopyAttributeValue(element, name as CFString, &value) == .success ? value : nil
    }
    private static func element(_ value: CFTypeRef?) -> AXUIElement? {
        guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }
    private static func frame(_ element: AXUIElement) -> CGRect? {
        guard let position = attribute(element, "AXPosition"), CFGetTypeID(position) == AXValueGetTypeID(),
              let size = attribute(element, "AXSize"), CFGetTypeID(size) == AXValueGetTypeID() else { return nil }
        var point = CGPoint.zero
        var dimensions = CGSize.zero
        guard AXValueGetValue(position as! AXValue, .cgPoint, &point),
              AXValueGetValue(size as! AXValue, .cgSize, &dimensions) else { return nil }
        return CGRect(origin: point, size: dimensions)
    }
    private static func bounds(_ info: [String: Any]) -> CGRect? {
        guard let value = info[kCGWindowBounds as String] as? NSDictionary else { return nil }
        return CGRect(dictionaryRepresentation: value as CFDictionary)
    }
    private static func sameFrame(_ a: CGRect, _ b: CGRect) -> Bool {
        abs(a.minX - b.minX) <= 0.5 && abs(a.minY - b.minY) <= 0.5 &&
            abs(a.width - b.width) <= 0.5 && abs(a.height - b.height) <= 0.5
    }
}
