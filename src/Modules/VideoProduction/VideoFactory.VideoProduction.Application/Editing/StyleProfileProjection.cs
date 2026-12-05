using System.Globalization;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.Editing;

internal static class StyleProfileProjection
{
    internal const decimal MinimumConfidenceFraction = 0.5m;

    internal static decimal? TrustedValue(StyleMetric metric) =>
        metric.Status == StyleMetricStatus.Known
        && metric.ConfidenceFraction >= MinimumConfidenceFraction
            ? metric.Value
            : null;

    internal static bool IsTrusted<TCategory>(StyleCategory<TCategory> category, TCategory unknown)
        where TCategory : struct, Enum =>
        !EqualityComparer<TCategory>.Default.Equals(category.Value, unknown)
        && category.ConfidenceFraction >= MinimumConfidenceFraction;

    internal static EditingDecisionReason MetricReason(
        StyleProfile profile,
        string feature,
        StyleMetric metric,
        bool applied)
    {
        string disposition = applied ? "applied" : "skipped";
        return new(
            $"style.{feature}.{disposition}",
            FormattableString.Invariant(
                $"Style feature '{feature}' was {disposition}; status={metric.Status}, value={metric.Value?.ToString(CultureInfo.InvariantCulture) ?? "null"}, confidence={metric.ConfidenceFraction:0.###}, provenance={Provenance(profile)}."));
    }

    internal static EditingDecisionReason CategoryReason<TCategory>(
        StyleProfile profile,
        string feature,
        StyleCategory<TCategory> category,
        bool applied)
        where TCategory : struct, Enum
    {
        string disposition = applied ? "applied" : "skipped";
        return new(
            $"style.{feature}.{disposition}",
            FormattableString.Invariant(
                $"Style feature '{feature}' was {disposition}; value={category.Value}, confidence={category.ConfidenceFraction:0.###}, provenance={Provenance(profile)}."));
    }

    private static string Provenance(StyleProfile profile) =>
        string.Join(
            ",",
            profile.Provenance.Select(item =>
                string.Create(CultureInfo.InvariantCulture, $"{item.AnalyzerId}@{item.AnalyzerVersion}")));
}
