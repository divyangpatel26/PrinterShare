import Foundation

/// Mirrors windows/src/PrinterShare.Agent.Core/Printing/PageRange.cs so the Mac reports the same errors
/// before uploading. The agent re-validates against the actual page count.
public enum PageRange {
    public struct ParseError: Error, Equatable, LocalizedError {
        public let message: String
        public var errorDescription: String? { message }
    }

    public static let maxPages = 100_000

    /// Returns 1-based page numbers in print order.
    public static func parse(_ text: String?, pageCount: Int) throws(ParseError) -> [Int] {
        guard pageCount > 0 else { throw ParseError(message: "The document has no pages.") }
        guard let text, !text.trimmingCharacters(in: .whitespaces).isEmpty else { return Array(1...pageCount) }

        var result: [Int] = []
        var seen = Set<Int>()
        for raw in text.split(separator: ",", omittingEmptySubsequences: false) {
            let part = raw.trimmingCharacters(in: .whitespaces)
            if part.isEmpty { throw ParseError(message: "Page range has an empty item (check for extra commas).") }
            let start: Int, end: Int
            if let dash = part.firstIndex(of: "-") {
                let left = part[..<dash].trimmingCharacters(in: .whitespaces)
                let right = part[part.index(after: dash)...].trimmingCharacters(in: .whitespaces)
                if left.isEmpty || right.isEmpty || right.contains("-") {
                    throw ParseError(message: "\"\(part)\" is not a valid range. Use a form like 2-5.")
                }
                start = try number(left, part)
                end = try number(right, part)
                if end < start { throw ParseError(message: "\"\(part)\" goes backwards. Write it as \(end)-\(start).") }
            } else {
                start = try number(part, part)
                end = start
            }
            if start < 1 { throw ParseError(message: "Page numbers start at 1.") }
            if end > pageCount {
                throw ParseError(message: pageCount == 1
                    ? "Page \(end) doesn't exist. This document has 1 page."
                    : "Page \(end) doesn't exist. This document has \(pageCount) pages.")
            }
            for p in start...end {
                if !seen.insert(p).inserted { throw ParseError(message: "Page \(p) is listed more than once.") }
                result.append(p)
            }
        }
        return result
    }

    private static func number(_ s: String, _ part: String) throws(ParseError) -> Int {
        guard !s.isEmpty, s.allSatisfy({ $0.isASCII && $0.isNumber }) else {
            throw ParseError(message: "\"\(part)\" is not a valid page or range. Use numbers like 1-3, 5.")
        }
        guard s.count <= 6, let n = Int(s), n <= maxPages else { throw ParseError(message: "\"\(part)\" is too large.") }
        return n
    }
}
