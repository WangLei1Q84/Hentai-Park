import ImageIO
import ParkCore
import SwiftUI
#if os(iOS)
import UIKit
#else
import AppKit
#endif

// MARK: - Color & Tokens

extension Color {
    init(parkRGB value: UInt32) {
        self.init(
            .sRGB,
            red: Double((value >> 16) & 255) / 255,
            green: Double((value >> 8) & 255) / 255,
            blue: Double(value & 255) / 255
        )
    }

    init?(parkHex raw: String?) {
        guard let raw else { return nil }
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        let hex = trimmed.hasPrefix("#") ? String(trimmed.dropFirst()) : trimmed
        guard hex.count == 6 || hex.count == 8, let value = UInt32(hex, radix: 16) else { return nil }
        self.init(parkRGB: value)
    }
}

enum ParkGap {
    static let xs: CGFloat = 4
    static let s: CGFloat = 8
    static let m: CGFloat = 12
    static let l: CGFloat = 16
    static let xl: CGFloat = 24
    static let xxl: CGFloat = 32
    static let page: CGFloat = 16
}

enum ParkRadii {
    static let tiny: CGFloat = 6
    static let small: CGFloat = 10
    static let medium: CGFloat = 16
    static let large: CGFloat = 24
}

enum ParkPalette {
    static func surface(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x11100F : 0xF5F3EF)
    }

    static func surfaceLow(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x181715 : 0xEFEDE8)
    }

    static func surfaceContainer(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x1E1D1A : 0xEAE7E1)
    }

    static func card(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x1E1D1A : 0xFFFFFF)
    }

    static func surfaceHigh(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x272522 : 0xE4E1DA)
    }

    static func surfaceHighest(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x312F2B : 0xDCD8D0)
    }

    static func onSurface(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0xECE9E3 : 0x1F1E1C)
    }

    static func onSurfaceVariant(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0xA39E94 : 0x625E57)
    }

    static func outlineVariant(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0x34322E : 0xE0DCD4)
    }

    static func defaultAccent(_ scheme: ColorScheme) -> Color {
        Color(parkRGB: scheme == .dark ? 0xD97757 : 0xC96442)
    }

    static func brandColor(_ hex: String?, fallback: Color = .accentColor) -> Color {
        Color(parkHex: hex) ?? fallback
    }

    static func contrastingForeground(for hex: String?) -> Color {
        guard let raw = hex?.trimmingCharacters(in: .whitespacesAndNewlines) else { return .white }
        let cleaned = raw.hasPrefix("#") ? String(raw.dropFirst()) : raw
        guard cleaned.count == 6 || cleaned.count == 8, let value = UInt32(cleaned, radix: 16) else { return .white }
        let r = Double((value >> 16) & 255) / 255
        let g = Double((value >> 8) & 255) / 255
        let b = Double(value & 255) / 255
        let luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b
        return luminance > 0.62 ? Color(parkRGB: 0x1F1E1C) : .white
    }

    static let scrim = Color.black.opacity(0.64)
    static let controlScrim = Color.black.opacity(0.45)
}

// MARK: - Haptics

@MainActor enum ParkHaptics {
    static func selection() {
        #if os(iOS)
        let generator = UISelectionFeedbackGenerator()
        generator.selectionChanged()
        #endif
    }

    static func light() {
        #if os(iOS)
        let generator = UIImpactFeedbackGenerator(style: .light)
        generator.impactOccurred()
        #endif
    }

    static func medium() {
        #if os(iOS)
        let generator = UIImpactFeedbackGenerator(style: .medium)
        generator.impactOccurred()
        #endif
    }
}

// MARK: - Toast System

@MainActor final class ParkToastCenter: ObservableObject {
    static let shared = ParkToastCenter()

    struct ToastItem: Identifiable {
        let id = UUID()
        let message: String
        let actionTitle: String?
        let action: (() -> Void)?
    }

    @Published private(set) var current: ToastItem?
    private var dismissTask: Task<Void, Never>?

    func show(_ message: String, actionTitle: String? = nil, action: (() -> Void)? = nil) {
        dismissTask?.cancel()
        let item = ToastItem(message: message, actionTitle: actionTitle, action: action)
        current = item
        let duration: UInt64 = actionTitle == nil ? 2_800_000_000 : 4_200_000_000
        dismissTask = Task { [weak self] in
            do { try await Task.sleep(nanoseconds: duration) } catch { return }
            guard let self, self.current?.id == item.id else { return }
            self.current = nil
        }
    }

    func dismiss() {
        dismissTask?.cancel()
        dismissTask = nil
        current = nil
    }
}

@MainActor struct ParkToastHost: ViewModifier {
    @ObservedObject private var center = ParkToastCenter.shared
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func body(content: Content) -> some View {
        content.overlay(alignment: .bottom) {
            if let item = center.current {
                ParkToastBanner(item: item, scheme: scheme) {
                    center.dismiss()
                }
                .padding(.horizontal, ParkGap.page)
                .padding(.bottom, ParkGap.l)
                .transition(reduceMotion ? .opacity : .move(edge: .bottom).combined(with: .opacity))
            }
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: center.current?.id)
    }
}

@MainActor private struct ParkToastBanner: View {
    let item: ParkToastCenter.ToastItem
    let scheme: ColorScheme
    let dismiss: () -> Void

    var body: some View {
        HStack(spacing: ParkGap.m) {
            Text(item.message)
                .font(.subheadline)
                .foregroundColor(ParkPalette.onSurface(scheme))
                .lineLimit(2)
            if let title = item.actionTitle, let action = item.action {
                Spacer(minLength: 4)
                Button {
                    dismiss()
                    action()
                } label: {
                    Text(title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundColor(.accentColor)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, ParkGap.l)
        .padding(.vertical, 11)
        .background(
            RoundedRectangle(cornerRadius: ParkRadii.medium, style: .continuous)
                .fill(scheme == .dark ? ParkPalette.surfaceHigh(.dark) : Color.white)
                .shadow(color: Color.black.opacity(scheme == .dark ? 0.45 : 0.14), radius: 12, x: 0, y: 4)
        )
        .overlay(
            RoundedRectangle(cornerRadius: ParkRadii.medium, style: .continuous)
                .stroke(ParkPalette.outlineVariant(scheme), lineWidth: 0.5)
        )
        .frame(maxWidth: 460)
    }
}

extension View {
    func parkToastHost() -> some View {
        modifier(ParkToastHost())
    }
}

// MARK: - Aspect Ratio, Formatting & Layout Helpers

enum ParkAspect {
    static let portrait: CGFloat = 0.7
    static let landscape: CGFloat = 16.0 / 9.0
    static let verticalVideo: CGFloat = 9.0 / 16.0

    static func clamped(_ value: Double) -> CGFloat {
        CGFloat(min(1.9, max(0.5, value)))
    }

    static func defaultAspect(mediaType: String?, category: String?) -> CGFloat {
        if mediaType == "novel" || category == "novel" { return portrait }
        if category == "shortvideo" || category == "aiDrama" { return verticalVideo }
        if mediaType == "video" || mediaType == "article"
            || ["live", "feed", "jav", "adult", "anime", "recording"].contains(category ?? "") {
            return landscape
        }
        return portrait
    }

    static func batchAspect(for works: [SiteWork], mediaType: String?, category: String?) -> CGFloat {
        if mediaType == "novel" || category == "novel" { return portrait }
        let samples = works.compactMap(\.coverAspect).filter { $0.isFinite && $0 > 0 }.map { min(1.9, max(0.5, $0)) }.sorted()
        guard !samples.isEmpty else { return defaultAspect(mediaType: mediaType, category: category) }
        return CGFloat(samples[samples.count / 2])
    }

    static func itemAspect(for work: SiteWork, mediaType: String?, category: String?) -> CGFloat {
        if mediaType == "novel" || work.mediaKind == "novel" || category == "novel" { return portrait }
        if let raw = work.coverAspect, raw.isFinite, raw > 0 { return clamped(raw) }
        return defaultAspect(mediaType: work.mediaKind ?? mediaType, category: category)
    }

    static func placeholderSymbol(mediaType: String?, category: String?) -> String {
        if mediaType == "voice" || category == "asmr" { return "headphones" }
        if mediaType == "video" || ["anime", "jav", "adult", "shortvideo", "aiDrama", "recording", "live"].contains(category ?? "") {
            return "film"
        }
        if mediaType == "game" || category == "game" || category == "onlineGame" { return "gamecontroller" }
        if mediaType == "article" || mediaType == "post" || category == "feed" { return "doc.text" }
        if mediaType == "tavern" || category == "tavern" { return "person.text.rectangle" }
        return "book"
    }

    static func gridColumns(for width: CGFloat, aspect: CGFloat, accessibility: Bool, fixed: Int = 0) -> [GridItem] {
        let count: Int
        if fixed > 0 {
            count = max(1, accessibility ? fixed - 1 : fixed)
        } else if aspect >= 1.15 {
            let target: CGFloat = accessibility ? 240 : (width >= 900 ? 220 : 172)
            let computed = Int((max(width, 320) - ParkGap.page * 2 + ParkGap.m) / (target + ParkGap.m))
            count = max(accessibility ? 1 : 2, min(5, computed))
        } else {
            if width < 520 {
                count = accessibility ? 2 : 3
            } else {
                let target: CGFloat = accessibility ? 186 : 144
                let computed = Int((width - ParkGap.page * 2 + ParkGap.m) / (target + ParkGap.m))
                count = max(3, min(7, computed))
            }
        }
        return Array(repeating: GridItem(.flexible(minimum: 60), spacing: ParkGap.m, alignment: .top), count: count)
    }

    static func shelfCardWidth(viewportWidth: CGFloat, aspect: CGFloat, accessibility: Bool) -> CGFloat {
        let isLandscape = aspect >= 1.15
        let visibleCount: CGFloat
        if viewportWidth >= 1040 {
            visibleCount = isLandscape ? 4.2 : 6.2
        } else if viewportWidth >= 680 {
            visibleCount = isLandscape ? 3.15 : 4.4
        } else {
            visibleCount = accessibility ? (isLandscape ? 1.55 : 2.15) : (isLandscape ? 2.15 : 3.1)
        }
        let usable = max(260, viewportWidth - ParkGap.page * 2)
        let raw = (usable - (visibleCount - 1) * ParkGap.m) / visibleCount
        return max(96, min(isLandscape ? 280 : 190, raw.rounded(.down)))
    }

    static func formatDuration(_ raw: String?) -> String? {
        guard let trimmed = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !trimmed.isEmpty else { return nil }
        if trimmed.allSatisfy({ $0.isASCII && $0.isNumber }), let seconds = Int64(trimmed), seconds > 0 {
            return formatSeconds(seconds)
        }
        return trimmed
    }

    static func formatSeconds(_ seconds: Int64) -> String {
        let total = max(0, seconds)
        let hours = total / 3600
        let mins = (total % 3600) / 60
        let secs = total % 60
        if hours > 0 { return String(format: "%lld:%02lld:%02lld", hours, mins, secs) }
        return String(format: "%lld:%02lld", mins, secs)
    }

    static func formatCount(_ count: Int) -> String {
        if count >= 1_000_000 {
            return String(format: "%.1fM", Double(count) / 1_000_000)
        }
        if count >= 10_000 {
            return String(format: "%.1fK", Double(count) / 1_000)
        }
        if count >= 1_000 {
            return String(format: "%.1fK", Double(count) / 1_000)
        }
        return String(count)
    }

    static func formatBytes(_ bytes: UInt64) -> String {
        ByteCountFormatter.string(fromByteCount: Int64(min(bytes, UInt64(Int64.max))), countStyle: .file)
    }
}

// MARK: - In-Memory Cover Cache

@MainActor final class ParkCoverCache {
    static let shared = ParkCoverCache()
    private final class Box {
        let image: CGImage
        init(_ image: CGImage) { self.image = image }
    }
    private let cache: NSCache<NSString, Box> = {
        let store = NSCache<NSString, Box>()
        store.countLimit = 180
        return store
    }()

    func image(source: String, address: String) -> CGImage? {
        cache.object(forKey: (source + "|" + address) as NSString)?.image
    }

    func store(_ image: CGImage, source: String, address: String) {
        cache.setObject(Box(image), forKey: (source + "|" + address) as NSString)
    }
}

// MARK: - Unified Cover Component & Skeletons

@MainActor struct ParkCoverImage: View {
    let session: ProgressSession
    let source: String
    let address: String
    var aspect: CGFloat = ParkAspect.portrait
    var placeholder: String = "book"
    var coverBlurred: Bool = false
    var duration: String? = nil
    var badge: String? = nil
    var badgeColor: String? = nil
    var rank: Int? = nil
    var isFavorite: Bool = false
    var progress: Double? = nil
    var liveMode: Bool = false
    var maxDecodeSize: Int = 440
    var cornerRadius: CGFloat = ParkRadii.small

    @Environment(\.blurCovers) private var globalBlur
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var pixels: CGImage?
    @State private var fromCache = false
    @State private var appeared = false

    private var shouldBlur: Bool { globalBlur || coverBlurred }

    var body: some View {
        Color.clear
            .aspectRatio(aspect, contentMode: .fit)
            .overlay {
                ZStack {
                    ParkPalette.surfaceHigh(scheme)
                    if let pixels {
                        Image(decorative: pixels, scale: 1)
                            .resizable()
                            .aspectRatio(contentMode: .fit)
                            .blur(radius: shouldBlur ? 16 : 0)
                            .opacity(fromCache || appeared || reduceMotion ? 1 : 0)
                            .onAppear {
                                if !fromCache && !appeared {
                                    withAnimation(reduceMotion ? nil : .easeOut(duration: 0.15)) {
                                        appeared = true
                                    }
                                }
                            }
                    } else {
                        Image(systemName: placeholder)
                            .font(.system(size: 22, weight: .regular))
                            .foregroundColor(ParkPalette.onSurfaceVariant(scheme).opacity(0.65))
                    }
                }
            }
            .overlay(alignment: .topLeading) {
                if !liveMode {
                    if let rank {
                        Text("#\(rank)")
                            .font(.caption2.weight(.semibold).monospacedDigit())
                            .foregroundColor(.white)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 3)
                            .background(
                                RoundedRectangle(cornerRadius: ParkRadii.tiny, style: .continuous)
                                    .fill(rank <= 3 ? Color.accentColor : ParkPalette.scrim)
                            )
                            .padding(6)
                    } else if let badge, !badge.isEmpty {
                        Text(badge)
                            .font(.caption2.weight(.medium))
                            .foregroundColor(badgeColor != nil ? ParkPalette.contrastingForeground(for: badgeColor) : .white)
                            .lineLimit(1)
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(
                                RoundedRectangle(cornerRadius: ParkRadii.tiny, style: .continuous)
                                    .fill(Color(parkHex: badgeColor) ?? ParkPalette.scrim)
                            )
                            .padding(6)
                    }
                }
            }
            .overlay(alignment: .topTrailing) {
                if !liveMode && isFavorite {
                    Image(systemName: "heart.fill")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundColor(.accentColor)
                        .padding(5)
                        .background(Circle().fill(ParkPalette.scrim))
                        .padding(6)
                }
            }
            .overlay(alignment: .bottomTrailing) {
                if !liveMode, let duration = ParkAspect.formatDuration(duration) {
                    Text(duration)
                        .font(.caption2.weight(.medium).monospacedDigit())
                        .foregroundColor(.white)
                        .padding(.horizontal, 6)
                        .padding(.vertical, 2)
                        .background(
                            RoundedRectangle(cornerRadius: ParkRadii.tiny, style: .continuous)
                                .fill(ParkPalette.scrim)
                        )
                        .padding(6)
                }
            }
            .overlay(alignment: .bottom) {
                if !liveMode, let progress, progress > 0.005 {
                    GeometryReader { geo in
                        ZStack(alignment: .leading) {
                            Rectangle().fill(Color.black.opacity(0.35))
                            Rectangle()
                                .fill(Color.accentColor)
                                .frame(width: geo.size.width * CGFloat(min(1, max(0, progress))))
                        }
                    }
                    .frame(height: 3)
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
            .overlay(
                RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
                    .stroke(ParkPalette.outlineVariant(scheme), lineWidth: 0.5)
            )
            .accessibilityHidden(true)
            .task(id: source + "|" + address) {
                appeared = false
                guard !address.isEmpty else { pixels = nil; return }
                if let cached = ParkCoverCache.shared.image(source: source, address: address) {
                    fromCache = true
                    pixels = cached
                    return
                }
                fromCache = false
                pixels = nil
                guard let library = InstalledSources.library else { return }
                do {
                    let asset = try await session.siteImage(library, site: source, address: address)
                    let decoded = try await decodedPage(asset, maxSize: maxDecodeSize)
                    try Task.checkCancellation()
                    ParkCoverCache.shared.store(decoded, source: source, address: address)
                    pixels = decoded
                } catch { }
            }
    }
}

@MainActor struct ParkSkeletonPulse: ViewModifier {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var dim = false

    func body(content: Content) -> some View {
        content
            .opacity(reduceMotion ? 0.65 : (dim ? 0.42 : 0.88))
            .onAppear {
                guard !reduceMotion else { return }
                withAnimation(.easeInOut(duration: 0.9).repeatForever(autoreverses: true)) {
                    dim = true
                }
            }
    }
}

@MainActor struct ParkShelfSkeleton: View {
    let aspect: CGFloat
    let cardWidth: CGFloat
    var count: Int = 5
    var liveMode: Bool = false
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(alignment: .top, spacing: ParkGap.m) {
                ForEach(0..<count, id: \.self) { _ in
                    VStack(alignment: .leading, spacing: 6) {
                        Color.clear
                            .aspectRatio(aspect, contentMode: .fit)
                            .background(ParkPalette.surfaceHigh(scheme))
                            .clipShape(RoundedRectangle(cornerRadius: ParkRadii.small, style: .continuous))
                        if !liveMode {
                            RoundedRectangle(cornerRadius: 4)
                                .fill(ParkPalette.surfaceHigh(scheme))
                                .frame(height: 12)
                            RoundedRectangle(cornerRadius: 4)
                                .fill(ParkPalette.surfaceHigh(scheme))
                                .frame(width: cardWidth * 0.65, height: 10)
                        }
                    }
                    .frame(width: cardWidth)
                }
            }
            .padding(.horizontal, ParkGap.page)
        }
        .modifier(ParkSkeletonPulse())
        .accessibilityHidden(true)
    }
}

@MainActor struct ParkGridSkeleton: View {
    let columns: [GridItem]
    let aspect: CGFloat
    var count: Int = 9
    var liveMode: Bool = false
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        LazyVGrid(columns: columns, alignment: .leading, spacing: ParkGap.l) {
            ForEach(0..<count, id: \.self) { _ in
                VStack(alignment: .leading, spacing: 6) {
                    Color.clear
                        .aspectRatio(aspect, contentMode: .fit)
                        .background(ParkPalette.surfaceHigh(scheme))
                        .clipShape(RoundedRectangle(cornerRadius: ParkRadii.small, style: .continuous))
                    if !liveMode {
                        RoundedRectangle(cornerRadius: 4)
                            .fill(ParkPalette.surfaceHigh(scheme))
                            .frame(height: 12)
                        RoundedRectangle(cornerRadius: 4)
                            .fill(ParkPalette.surfaceHigh(scheme))
                            .frame(maxWidth: 80)
                            .frame(height: 10)
                    }
                }
            }
        }
        .modifier(ParkSkeletonPulse())
        .accessibilityHidden(true)
    }
}

// MARK: - Site Brand Avatar & Section Header & Filter Pill & Empty State

@MainActor struct ParkSiteAvatar: View {
    let name: String
    let brandColor: String?
    var size: CGFloat = 26

    private var glyph: String {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.first.map { String($0).uppercased() } ?? "?"
    }

    var body: some View {
        Text(glyph)
            .font(.system(size: size * 0.48, weight: .semibold))
            .foregroundColor(ParkPalette.contrastingForeground(for: brandColor))
            .frame(width: size, height: size)
            .background(
                RoundedRectangle(cornerRadius: size * 0.28, style: .continuous)
                    .fill(ParkPalette.brandColor(brandColor))
            )
            .accessibilityHidden(true)
    }
}

@MainActor struct ParkFilterPill: View {
    let label: String
    let selected: Bool
    var icon: String? = nil
    let action: () -> Void
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        Button {
            ParkHaptics.selection()
            action()
        } label: {
            HStack(spacing: 5) {
                if let icon {
                    Image(systemName: icon)
                        .font(.caption.weight(.medium))
                }
                Text(label)
                    .font(.subheadline.weight(selected ? .semibold : .regular))
                    .lineLimit(1)
            }
            .foregroundColor(selected ? .accentColor : ParkPalette.onSurface(scheme))
            .padding(.horizontal, 12)
            .frame(minHeight: 34)
            .background(
                Capsule()
                    .fill(selected ? Color.accentColor.opacity(scheme == .dark ? 0.24 : 0.14) : ParkPalette.surfaceHigh(scheme))
            )
            .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? [.isSelected] : [])
    }
}

@MainActor struct ParkEmptyState: View {
    let icon: String
    let title: String
    var detail: String? = nil
    var actionTitle: String? = nil
    var action: (() -> Void)? = nil
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        VStack(spacing: ParkGap.m) {
            Image(systemName: icon)
                .font(.system(size: 28, weight: .regular))
                .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                .frame(width: 60, height: 60)
                .background(Circle().fill(ParkPalette.surfaceHigh(scheme)))
                .accessibilityHidden(true)
            Text(title)
                .font(.system(.headline, design: .serif).weight(.semibold))
                .foregroundColor(ParkPalette.onSurface(scheme))
                .multilineTextAlignment(.center)
            if let detail, !detail.isEmpty {
                Text(detail)
                    .font(.subheadline)
                    .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                    .multilineTextAlignment(.center)
                    .frame(maxWidth: 320)
            }
            if let actionTitle, let action {
                Button(action: action) {
                    Text(actionTitle)
                        .font(.subheadline.weight(.semibold))
                        .padding(.horizontal, 18)
                        .padding(.vertical, 9)
                        .background(Capsule().fill(ParkPalette.surfaceHighest(scheme)))
                        .foregroundColor(ParkPalette.onSurface(scheme))
                }
                .buttonStyle(.plain)
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, ParkGap.xl)
        .padding(.horizontal, ParkGap.page)
    }
}

@MainActor struct ParkAutoLoadFooter: View {
    let hasNext: Bool
    let loading: Bool
    let paused: Bool
    let error: String?
    let totalLoaded: Int
    var hiddenCount: Int = 0
    let tr: (String) -> String
    let loadMore: () -> Void
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        VStack(spacing: ParkGap.s) {
            if let error {
                Text(tr(error))
                    .font(.footnote)
                    .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                    .multilineTextAlignment(.center)
                Button(action: loadMore) {
                    Text(tr("重试"))
                        .font(.subheadline.weight(.medium))
                        .padding(.horizontal, 16)
                        .padding(.vertical, 8)
                        .background(Capsule().fill(ParkPalette.surfaceHigh(scheme)))
                        .foregroundColor(.accentColor)
                }
                .buttonStyle(.plain)
            } else if loading {
                ProgressView()
                    .padding(.vertical, ParkGap.s)
            } else if hasNext {
                if paused {
                    Button(action: loadMore) {
                        Text(tr("继续加载"))
                            .font(.subheadline.weight(.medium))
                            .padding(.horizontal, 16)
                            .padding(.vertical, 8)
                            .background(Capsule().fill(ParkPalette.surfaceHigh(scheme)))
                            .foregroundColor(.accentColor)
                    }
                    .buttonStyle(.plain)
                } else {
                    ProgressView()
                        .padding(.vertical, ParkGap.s)
                        .onAppear { loadMore() }
                }
            } else if totalLoaded > 0 {
                let base = tr("{value0} 部作品").replacingOccurrences(of: "{value0}", with: String(totalLoaded))
                let extra = hiddenCount > 0
                    ? " " + tr("（已隐藏 {value0} 部）").replacingOccurrences(of: "{value0}", with: String(hiddenCount))
                    : ""
                Text(base + extra)
                    .font(.caption)
                    .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, ParkGap.m)
    }
}

// MARK: - Wrapping Flow Layout (iOS 16+ Layout with iOS 15 / macOS 12 fallback)

@available(iOS 16.0, macOS 13.0, *)
struct ParkNativeFlowLayout: Layout {
    var spacing: CGFloat = 8
    var lineSpacing: CGFloat = 8

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let maxWidth = proposal.width ?? .infinity
        var x: CGFloat = 0
        var y: CGFloat = 0
        var rowHeight: CGFloat = 0
        var totalWidth: CGFloat = 0

        for subview in subviews {
            let size = subview.sizeThatFits(.unspecified)
            if x > 0 && x + size.width > maxWidth {
                x = 0
                y += rowHeight + lineSpacing
                rowHeight = 0
            }
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
            totalWidth = max(totalWidth, x - spacing)
        }
        return CGSize(width: min(maxWidth, totalWidth), height: y + rowHeight)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var x = bounds.minX
        var y = bounds.minY
        var rowHeight: CGFloat = 0

        for subview in subviews {
            let size = subview.sizeThatFits(.unspecified)
            if x > bounds.minX && x + size.width > bounds.maxX {
                x = bounds.minX
                y += rowHeight + lineSpacing
                rowHeight = 0
            }
            subview.place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(size))
            x += size.width + spacing
            rowHeight = max(rowHeight, size.height)
        }
    }
}

struct ParkFlowLayout<Content: View>: View {
    var spacing: CGFloat = 8
    var lineSpacing: CGFloat = 8
    @ViewBuilder let content: () -> Content

    var body: some View {
        if #available(iOS 16.0, macOS 13.0, *) {
            ParkNativeFlowLayout(spacing: spacing, lineSpacing: lineSpacing) {
                content()
            }
        } else {
            LazyVGrid(
                columns: [GridItem(.adaptive(minimum: 84), spacing: spacing, alignment: .leading)],
                alignment: .leading,
                spacing: lineSpacing,
                content: content
            )
        }
    }
}

// MARK: - Work Card & Work Row

enum ParkWorkMetadata {
    static func items(for work: SiteWork, mediaType: String?, tr: (String) -> String) -> [String] {
        var parts: [String] = []
        if let author = work.authors?.first(where: { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }) {
            parts.append(author)
        }
        if let pages = work.pageCount, pages > 0 {
            parts.append(tr("{count} 页").replacingOccurrences(of: "{count}", with: String(pages)))
        } else if let rating = work.rating, rating > 0 {
            parts.append(String(format: "★ %.1f", rating))
        } else if let views = work.views, views > 0 {
            parts.append(ParkAspect.formatCount(views))
        } else if let uploaded = work.uploaded, !uploaded.isEmpty {
            parts.append(String(uploaded.prefix(10)))
        } else if let lang = work.language, !lang.isEmpty {
            parts.append(lang.uppercased())
        }
        if parts.count < 2, let uploaded = work.uploaded, !uploaded.isEmpty {
            let short = String(uploaded.prefix(10))
            if !parts.contains(short) { parts.append(short) }
        }
        return Array(parts.prefix(2))
    }
}

@MainActor struct ParkWorkContextMenu: ViewModifier {
    let session: ProgressSession
    let library: SourceLibrary
    let site: InstalledSite
    let work: SiteWork
    let isFavorite: Bool
    let tr: (String) -> String
    let openDetail: () -> Void
    var onFavoriteChanged: ((Bool) -> Void)? = nil
    var onBlocked: (() -> Void)? = nil
    var extraShortVideo: (() -> Void)? = nil

    @State private var choosingAuthor = false
    @State private var choosingCategory = false

    private var authors: [String] {
        var seen = Set<String>()
        return (work.authors ?? [])
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty && seen.insert($0).inserted }
    }

    func body(content: Content) -> some View {
        content
            .contextMenu {
                if site.detail {
                    Button {
                        openDetail()
                    } label: {
                        Label(tr("详情"), systemImage: "info.circle")
                    }
                }
                if let extraShortVideo {
                    Button {
                        extraShortVideo()
                    } label: {
                        Label(tr("短视频模式"), systemImage: "play.rectangle")
                    }
                }
                Button {
                    toggleFavorite()
                } label: {
                    Label(
                        tr(isFavorite ? "取消应用内收藏" : "应用内收藏"),
                        systemImage: isFavorite ? "heart.slash" : "heart"
                    )
                }
                if isFavorite {
                    Button {
                        choosingCategory = true
                    } label: {
                        Label(tr("设置分类"), systemImage: "folder")
                    }
                }
                Divider()
                Button(role: .destructive) {
                    blockWork(author: nil)
                } label: {
                    Label(tr("屏蔽作品"), systemImage: "eye.slash")
                }
                if !authors.isEmpty {
                    Button(role: .destructive) {
                        if authors.count == 1, let single = authors.first {
                            blockWork(author: single)
                        } else {
                            choosingAuthor = true
                        }
                    } label: {
                        Label(tr("屏蔽作者"), systemImage: "person.slash")
                    }
                }
            }
            .sheet(isPresented: $choosingCategory) {
                let placeholder = LibraryWork(
                    downloaded: false, invalidDownload: false, pendingDeletion: nil,
                    downloadStatus: nil, readerMode: nil, media: work.mediaKind ?? site.mediaType ?? "comic",
                    source: site.key, workId: work.id, title: work.title, categoryNames: [],
                    favorite: true, historyMs: nil, historyChapter: nil, historyPage: 0,
                    chapters: [], contentDomain: site.category, itemKind: work.mediaKind ?? site.mediaType
                )
                DownloadCategorySheet(work: placeholder, session: session, tr: tr, favoriteOnly: true)
            }
            .confirmationDialog(tr("屏蔽作者"), isPresented: $choosingAuthor, titleVisibility: .visible) {
                ForEach(authors, id: \.self) { author in
                    Button(author, role: .destructive) { blockWork(author: author) }
                }
                Button(tr("取消"), role: .cancel) {}
            }
    }

    private func toggleFavorite() {
        let next = !isFavorite
        Task {
            do {
                let undo = try await session.changeSiteWorkFavorite(library, site: site, item: work, favorite: next)
                ParkHaptics.light()
                onFavoriteChanged?(next)
                ParkToastCenter.shared.show(
                    tr(next ? "已收藏" : "已取消收藏"),
                    actionTitle: tr("撤销")
                ) {
                    Task {
                        if (try? await session.undoFavoriteChange(undo)) == true {
                            ParkHaptics.selection()
                            onFavoriteChanged?(!next)
                        }
                    }
                }
            } catch {
                ParkToastCenter.shared.show(tr("保存失败，请重试"))
            }
        }
    }

    private func blockWork(author: String?) {
        Task {
            do {
                try await session.blockSiteWork(source: site.key, workId: work.id, title: work.title, author: author)
                ParkHaptics.light()
                onBlocked?()
                ParkToastCenter.shared.show(tr("内容已屏蔽"))
            } catch {
                ParkToastCenter.shared.show(tr("保存失败，请重试"))
            }
        }
    }
}

@MainActor struct ParkWorkCard: View {
    let session: ProgressSession
    let library: SourceLibrary
    let site: InstalledSite
    let work: SiteWork
    let aspect: CGFloat
    let locale: String
    let tr: (String) -> String
    var translationPage: TranslationPage? = nil
    var status: WorkCardStatus? = nil
    var rank: Int? = nil
    var isLive: Bool = false
    var onOpen: () -> Void
    var onFavoriteChanged: ((Bool) -> Void)? = nil
    var onBlocked: (() -> Void)? = nil
    var extraShortVideo: (() -> Void)? = nil

    @Environment(\.colorScheme) private var scheme
    @State private var localFavorite: Bool?

    private var favoriteActive: Bool { localFavorite ?? status?.favorite ?? false }
    private var progressFraction: Double? {
        guard !isLive, let value = status?.progress?.fraction, value > 0 else { return nil }
        return Double(value)
    }

    var body: some View {
        Button(action: onOpen) {
            VStack(alignment: .leading, spacing: 6) {
                ParkCoverImage(
                    session: session,
                    source: site.key,
                    address: work.cover ?? "",
                    aspect: aspect,
                    placeholder: ParkAspect.placeholderSymbol(mediaType: work.mediaKind ?? site.mediaType, category: site.category),
                    coverBlurred: work.coverBlurred == true,
                    duration: work.duration,
                    badge: work.badge,
                    badgeColor: work.badgeColor,
                    rank: rank,
                    isFavorite: favoriteActive,
                    progress: progressFraction,
                    liveMode: isLive
                )
                if !isLive {
                    VStack(alignment: .leading, spacing: 3) {
                        Group {
                            if let translationPage {
                                RemoteText(
                                    original: work.title, dictionary: nil, session: session,
                                    library: library, locale: locale, page: translationPage
                                )
                            } else {
                                Text(work.title)
                            }
                        }
                        .font(.system(.subheadline, design: .serif).weight(.medium))
                        .foregroundColor(ParkPalette.onSurface(scheme))
                        .lineLimit(2)
                        .multilineTextAlignment(.leading)
                        .frame(maxWidth: .infinity, minHeight: 36, alignment: .topLeading)

                        let meta = ParkWorkMetadata.items(for: work, mediaType: work.mediaKind ?? site.mediaType, tr: tr)
                        if !meta.isEmpty {
                            Text(meta.joined(separator: " · "))
                                .font(.caption)
                                .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                                .lineLimit(1)
                        }
                    }
                }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .modifier(ParkWorkContextMenu(
            session: session, library: library, site: site, work: work,
            isFavorite: favoriteActive, tr: tr, openDetail: onOpen,
            onFavoriteChanged: { value in localFavorite = value; onFavoriteChanged?(value) },
            onBlocked: onBlocked, extraShortVideo: extraShortVideo
        ))
    }
}

@MainActor struct ParkWorkRow: View {
    let session: ProgressSession
    let library: SourceLibrary
    let site: InstalledSite
    let work: SiteWork
    let locale: String
    let tr: (String) -> String
    var translationPage: TranslationPage? = nil
    var status: WorkCardStatus? = nil
    var rank: Int? = nil
    var forceTextOnly: Bool = false
    var onOpen: () -> Void
    var onFavoriteChanged: ((Bool) -> Void)? = nil
    var onBlocked: (() -> Void)? = nil
    var extraShortVideo: (() -> Void)? = nil

    @Environment(\.colorScheme) private var scheme
    @State private var localFavorite: Bool?

    private var favoriteActive: Bool { localFavorite ?? status?.favorite ?? false }
    private var showCover: Bool {
        if forceTextOnly { return false }
        if (work.mediaKind ?? site.mediaType) == "novel" && (work.cover ?? "").isEmpty { return false }
        return !(work.cover ?? "").isEmpty
    }

    var body: some View {
        Button(action: onOpen) {
            HStack(alignment: .top, spacing: ParkGap.m) {
                if let rank, !showCover {
                    Text("#\(rank)")
                        .font(.subheadline.weight(.semibold).monospacedDigit())
                        .foregroundColor(rank <= 3 ? .accentColor : ParkPalette.onSurfaceVariant(scheme))
                        .frame(minWidth: 28, alignment: .leading)
                }
                if showCover {
                    let aspect = ParkAspect.itemAspect(for: work, mediaType: site.mediaType, category: site.category)
                    let thumbWidth: CGFloat = aspect >= 1.15 ? 112 : 68
                    ParkCoverImage(
                        session: session,
                        source: site.key,
                        address: work.cover ?? "",
                        aspect: aspect,
                        placeholder: ParkAspect.placeholderSymbol(mediaType: work.mediaKind ?? site.mediaType, category: site.category),
                        coverBlurred: work.coverBlurred == true,
                        duration: work.duration,
                        badge: nil,
                        rank: rank,
                        isFavorite: favoriteActive,
                        progress: status?.progress.map { Double($0.fraction) },
                        maxDecodeSize: 320,
                        cornerRadius: 8
                    )
                    .frame(width: thumbWidth)
                }
                VStack(alignment: .leading, spacing: 4) {
                    HStack(alignment: .top, spacing: 6) {
                        Group {
                            if let translationPage {
                                RemoteText(
                                    original: work.title, dictionary: nil, session: session,
                                    library: library, locale: locale, page: translationPage
                                )
                            } else {
                                Text(work.title)
                            }
                        }
                        .font(.system(.body, design: .serif).weight(.medium))
                        .foregroundColor(ParkPalette.onSurface(scheme))
                        .lineLimit(2)
                        .multilineTextAlignment(.leading)
                        Spacer(minLength: 0)
                        if favoriteActive && !showCover {
                            Image(systemName: "heart.fill")
                                .font(.caption)
                                .foregroundColor(.accentColor)
                        }
                    }

                    if let subtitle = work.subtitle, !subtitle.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                        Text(subtitle)
                            .font(.footnote)
                            .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                            .lineLimit(2)
                    } else if let description = work.description, !description.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, !showCover {
                        Text(description)
                            .font(.footnote)
                            .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                            .lineLimit(2)
                    }

                    let meta = ParkWorkMetadata.items(for: work, mediaType: work.mediaKind ?? site.mediaType, tr: tr)
                    HStack(spacing: 8) {
                        if !meta.isEmpty {
                            Text(meta.joined(separator: " · "))
                                .font(.caption)
                                .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                                .lineLimit(1)
                        }
                        if let badge = work.badge, !badge.isEmpty {
                            Text(badge)
                                .font(.caption2.weight(.medium))
                                .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(RoundedRectangle(cornerRadius: ParkRadii.tiny).fill(ParkPalette.surfaceHigh(scheme)))
                        }
                        if !showCover, let duration = ParkAspect.formatDuration(work.duration) {
                            Text(duration)
                                .font(.caption.monospacedDigit())
                                .foregroundColor(ParkPalette.onSurfaceVariant(scheme))
                        }
                    }

                    if !showCover, let tags = work.tags, !tags.isEmpty {
                        Text(tags.prefix(4).joined(separator: " · "))
                            .font(.caption2)
                            .foregroundColor(ParkPalette.onSurfaceVariant(scheme).opacity(0.85))
                            .lineLimit(1)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.vertical, 6)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .modifier(ParkWorkContextMenu(
            session: session, library: library, site: site, work: work,
            isFavorite: favoriteActive, tr: tr, openDetail: onOpen,
            onFavoriteChanged: { value in localFavorite = value; onFavoriteChanged?(value) },
            onBlocked: onBlocked, extraShortVideo: extraShortVideo
        ))
    }
}
