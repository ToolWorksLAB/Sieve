using System;
using System.Linq;

namespace Sieve.Models
{
    public enum DocumentCompatibilityState
    {
        NoRequirements,
        Ready,
        Review,
        Missing,
        Blocked
    }

    public sealed class DocumentCompatibilitySummary
    {
        public int MatchedCount { get; private set; }
        public int ClosestCount { get; private set; }
        public int MissingCount { get; private set; }
        public int BlockedCount { get; private set; }
        public int TotalCount => MatchedCount + ClosestCount + MissingCount + BlockedCount;
        public DocumentCompatibilityState State { get; private set; }

        public string Label => State switch
        {
            DocumentCompatibilityState.Blocked => "Blocked plugins",
            DocumentCompatibilityState.Missing => "Missing plugins",
            DocumentCompatibilityState.Review => "Review versions",
            DocumentCompatibilityState.NoRequirements => "No requirements detected",
            _ => "Ready to launch"
        };

        public string Description => State switch
        {
            DocumentCompatibilityState.Blocked => "Review the blocked requirements below before opening this document.",
            DocumentCompatibilityState.Missing => "Install or resolve the missing requirements before launching.",
            DocumentCompatibilityState.Review => "Review the suggested plugin versions.",
            DocumentCompatibilityState.NoRequirements => "Sieve could not identify external plugin signatures.",
            _ => "Every detected requirement has an installed match."
        };

        public static DocumentCompatibilitySummary From(DocumentAnalysisResult result)
        {
            var matches = result?.Matches ?? Enumerable.Empty<DocumentPluginMatch>();
            var summary = new DocumentCompatibilitySummary
            {
                MatchedCount = matches.Count(match => HasStatus(match, "Matched")),
                ClosestCount = matches.Count(match => HasStatus(match, "Closest")),
                MissingCount = matches.Count(match => HasStatus(match, "Missing")),
                BlockedCount = matches.Count(match => HasStatus(match, "Blocked"))
            };

            summary.State = summary switch
            {
                { BlockedCount: > 0 } => DocumentCompatibilityState.Blocked,
                { MissingCount: > 0 } => DocumentCompatibilityState.Missing,
                { ClosestCount: > 0 } => DocumentCompatibilityState.Review,
                { TotalCount: 0 } => DocumentCompatibilityState.NoRequirements,
                _ => DocumentCompatibilityState.Ready
            };

            return summary;
        }

        private static bool HasStatus(DocumentPluginMatch match, string status)
        {
            return string.Equals(match?.Status, status, StringComparison.OrdinalIgnoreCase);
        }
    }
}
