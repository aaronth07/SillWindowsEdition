import ApplicationServices
import AppKit
import CoreGraphics
import Foundation
import StreamProtocol

/// Optional file actions use Finder Accessibility data and never request a path from a viewer.
/// All methods run on the file queue. Unsupported Finder views retain the saved-file fallback.
enum FinderFileDrag {
    struct Source: Equatable {
        var windowID: UInt32
        var frame: CGRect
        var generation: UInt64
    }
    struct Target {
        var source: Source
        var point: FileTransfer.Point
        var folder: URL
    }
    private struct Hit {
        var window: AXUIElement
        var chain: [AXUIElement]
    }

    static func target(source: Source, point: FileTransfer.Point) -> Target? {
        guard let hit = hit(source: source, point: point),
              let first = hit.chain.first,
              let role = attribute(first, "AXRole") as? String,
              ["AXScrollArea", "AXList", "AXOutline", "AXBrowser"].contains(role),
              !hit.chain.contains(where: {
                  attribute($0, "AXSubrole") as? String == "AXSourceList"
                    || (attribute($0, "AXIdentifier") as? String ?? "").lowercased().contains("sidebar")
              }),
              let folder = fileURL(attribute(hit.window, "AXDocument")), safeFolder(folder) else { return nil }
        return Target(source: source, point: point, folder: folder)
    }

    /// Only the actual selected item under the explicit drag point can become an outgoing offer.
    /// Finder versions without a selected item AXURL refuse rather than exporting another selection.
    static func selectedFile(source: Source, point: FileTransfer.Point) -> URL? {
        guard let hit = hit(source: source, point: point) else { return nil }
        for item in hit.chain {
            if let url = selectedItemURL(item) { return url }
        }
        return nil
    }

    static func selectedItemURL(_ item: AXUIElement) -> URL? {
        guard attribute(item, "AXSelected") as? Bool == true,
              let url = fileURL(attribute(item, "AXURL")),
              let values = try? url.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .isAliasFileKey]),
              values.isRegularFile == true, values.isSymbolicLink != true, values.isAliasFile != true else { return nil }
        return url
    }

    /// Copy through FileStore so hashes, quarantine, partial cleanup and exclusive naming remain enforced.
    /// The verified originals stay in the configured receiving folder, including after a partial copy.
    static func copy(_ names: [String], hashes: [String: String], from folder: URL, to target: Target,
                     allowed: @escaping () -> Bool) -> (place: String?, refused: String?) {
        let deadline = ProcessInfo.processInfo.systemUptime + 2
        let destination = FileStore(destination: target.folder)
        var kept = 0
        let valid = { allowed() && ProcessInfo.processInfo.systemUptime < deadline && self.target(source: target.source, point: target.point)?.folder == target.folder }
        guard valid() else { return (nil, "The Finder target changed. Files were saved in the receiving folder.") }
        do {
            try destination.prepare()
            for name in names {
                guard valid(), let digest = hashes[name], name == URL(fileURLWithPath: name).lastPathComponent else {
                    throw FileStore.Failure.damaged
                }
                let url = folder.appendingPathComponent(name)
                let fd = open(url.path, O_RDONLY | O_NOFOLLOW)
                guard fd >= 0 else { throw FileStore.Failure.cantSave("cannot read saved file") }
                let handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
                defer { try? handle.close() }
                var info = stat()
                guard fstat(fd, &info) == 0, (info.st_mode & S_IFMT) == S_IFREG, info.st_size >= 0 else {
                    throw FileStore.Failure.damaged
                }
                let entry = FileTransfer.File(id: UInt32.random(in: 1 ... .max), name: name, size: UInt64(info.st_size))
                let staging = try destination.open(transfer: UInt32.random(in: 1 ... .max), file: entry.id)
                var finished = false
                defer { if !finished { destination.discard(staging) } }
                var checked = ProcessInfo.processInfo.systemUptime
                while let bytes = try handle.read(upToCount: FileFlow.chunkBytes), !bytes.isEmpty {
                    guard allowed(), ProcessInfo.processInfo.systemUptime < deadline else { throw FileStore.Failure.damaged }
                    if ProcessInfo.processInfo.systemUptime - checked >= 0.1 {
                        guard valid() else { throw FileStore.Failure.damaged }
                        checked = ProcessInfo.processInfo.systemUptime
                    }
                    try destination.write(bytes, to: staging)
                }
                guard valid() else { throw FileStore.Failure.damaged }
                _ = try destination.finish(staging, size: entry.size, sha256: digest, name: name, device: "a paired device")
                finished = true
                kept += 1
            }
            return ("Finder folder", nil)
        } catch {
            let text = kept == 0 ? "Files were saved in the receiving folder; Finder could not accept the copy."
                : "Some files were copied to Finder. All originals remain in the receiving folder."
            return (nil, text)
        }
    }

    private static func hit(source: Source, point: FileTransfer.Point) -> Hit? {
        guard point.x.isFinite, point.y.isFinite, (0...1).contains(point.x), (0...1).contains(point.y),
              source.frame.width > 0, source.frame.height > 0, AXIsProcessTrusted(),
              let list = CGWindowListCopyWindowInfo([.optionOnScreenOnly, .excludeDesktopElements], kCGNullWindowID)
                as? [[String: Any]] else { return nil }
        let location = CGPoint(x: source.frame.minX + point.x * source.frame.width,
                               y: source.frame.minY + point.y * source.frame.height)
        guard let top = list.first(where: { bounds($0)?.contains(location) == true && ($0[kCGWindowAlpha as String] as? Double ?? 1) > 0 }),
              top[kCGWindowNumber as String] as? UInt32 == source.windowID,
              let pid = top[kCGWindowOwnerPID as String] as? pid_t,
              NSRunningApplication(processIdentifier: pid)?.bundleIdentifier == "com.apple.finder",
              let live = bounds(top), sameFrame(live, source.frame) else { return nil }
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.02)
        var found: AXUIElement?
        guard AXUIElementCopyElementAtPosition(app, Float(location.x), Float(location.y), &found) == .success,
              var item = found else { return nil }
        let started = ProcessInfo.processInfo.systemUptime
        var chain: [AXUIElement] = []
        for _ in 0..<12 {
            guard ProcessInfo.processInfo.systemUptime - started < 0.15 else { return nil }
            AXUIElementSetMessagingTimeout(item, 0.02)
            var owner: pid_t = 0
            guard AXUIElementGetPid(item, &owner) == .success, owner == pid else { return nil }
            if attribute(item, "AXRole") as? String == "AXWindow" {
                guard let frame = frame(item), sameFrame(frame, source.frame) else { return nil }
                return Hit(window: item, chain: chain)
            }
            chain.append(item)
            guard let parent = element(attribute(item, "AXParent")), !CFEqual(parent, item) else { return nil }
            item = parent
        }
        return nil
    }
    private static func safeFolder(_ url: URL) -> Bool {
        guard url.standardizedFileURL == url.resolvingSymlinksInPath().standardizedFileURL,
              let values = try? url.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey, .isAliasFileKey]),
              values.isDirectory == true, values.isSymbolicLink != true, values.isAliasFile != true else { return false }
        return true
    }
    private static func fileURL(_ value: CFTypeRef?) -> URL? {
        let url = (value as? URL) ?? (value as? String).flatMap(URL.init(string:))
        guard let url, url.isFileURL, url.host == nil || url.host == "" || url.host == "localhost" else { return nil }
        return url.standardizedFileURL
    }
    private static func attribute(_ item: AXUIElement, _ name: String) -> CFTypeRef? {
        var value: CFTypeRef?
        return AXUIElementCopyAttributeValue(item, name as CFString, &value) == .success ? value : nil
    }
    private static func element(_ value: CFTypeRef?) -> AXUIElement? {
        guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }
    private static func frame(_ item: AXUIElement) -> CGRect? {
        guard let position = attribute(item, "AXPosition"), CFGetTypeID(position) == AXValueGetTypeID(),
              let size = attribute(item, "AXSize"), CFGetTypeID(size) == AXValueGetTypeID() else { return nil }
        var point = CGPoint.zero, dimensions = CGSize.zero
        guard AXValueGetValue(position as! AXValue, .cgPoint, &point), AXValueGetValue(size as! AXValue, .cgSize, &dimensions) else { return nil }
        return CGRect(origin: point, size: dimensions)
    }
    private static func bounds(_ info: [String: Any]) -> CGRect? {
        guard let value = info[kCGWindowBounds as String] as? NSDictionary else { return nil }
        return CGRect(dictionaryRepresentation: value as CFDictionary)
    }
    private static func sameFrame(_ a: CGRect, _ b: CGRect) -> Bool {
        abs(a.minX - b.minX) <= 0.5 && abs(a.minY - b.minY) <= 0.5 && abs(a.width - b.width) <= 0.5 && abs(a.height - b.height) <= 0.5
    }
}
