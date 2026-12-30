using System;
using System.Linq;

namespace Sieve.Models
{
    public enum DocumentCompatibilityState
    {
        NoRequirements,
        Ready,
        Review,
        Missing
    }

    public sealed class DocumentCompatibilitySummary
    {
        public int MatchedCount { get; private set; }
        public int ClosestCount { get; private set; }
        public int MissingCount { get; private set; }
        public int TotalCount => MatchedCount + ClosestCount + MissingCount;
        public DocumentCompatibilityState State { get; private set; }

        public string Label => State == DocumentCompatibilityState.Missing
            ? "Missing plugins"
            : State == DocumentCompatibilityState.Review
                ? "Review versions"
                : State == DocumentCompatibilityState.NoRequirements
                    ? "No requirements detected"
                : "Ready to launch";

        public string Description => State == DocumentCompatibilityState.Missing
            ? "Install or resolve the missing requirements before launching."
            : State == DocumentCompatibilityState.Review
                ? "Every requirement is available; review the selected version alternatives."
                : State == DocumentCompatibilityState.NoRequirements
                    ? "Sieve could not identify external plugin signatures; no load set will be generated."
                    : "Every detected requirement has an installed match.";

        public static DocumentCompatibilitySummary From(DocumentAnalysisResult result)
        {
            var matches = result?.Matches ?? Enumerable.Empty<DocumentPluginMatch>();
            var summary = new DocumentCompatibilitySummary
            {
                MatchedCount = matches.Count(match => HasStatus(match, "Matched")),
                ClosestCount = matches.Count(match => HasStatus(match, "Closest")),
                MissingCount = matches.Count(match => HasStatus(match, "Missing"))
            };

            summary.State = summary.TotalCount == 0
                ? DocumentCompatibilityState.NoRequirements
                : summary.MissingCount > 0
                ? DocumentCompatibilityState.Missing
                : summary.ClosestCount > 0
                    ? DocumentCompatibilityState.Review
                    : DocumentCompatibilityState.Ready;

            return summary;
        }

        private static bool HasStatus(DocumentPluginMatch match, string status)
        {
            return string.Equals(match?.Status, status, StringComparison.OrdinalIgnoreCase);
        }
    }
}
