using System.Text.Json;

namespace VideoFactory.VideoProduction.Domain.Validation;

/// <summary>Проверяет межполевую семантику Style Similarity V1 после JSON Schema validation.</summary>
public static class StyleSimilarityContractValidator
{
    private const decimal FractionTolerance = 0.000000000001m;
    private static readonly string[] MetricNames = ["duration", "hardCuts", "motion", "bpm"];

    /// <summary>Проверяет coverage, aggregate score и счётчики сопоставленных планов.</summary>
    /// <param name="document">Документ, уже прошедший структурную JSON Schema validation.</param>
    /// <returns>Список нарушений; пустой список означает семантически согласованный документ.</returns>
    public static IReadOnlyList<ValidationIssue> ValidateSemantics(JsonElement document)
    {
        List<ValidationIssue> issues = [];
        if (document.ValueKind != JsonValueKind.Object
            || !document.TryGetProperty("metrics", out JsonElement metrics)
            || metrics.ValueKind != JsonValueKind.Object)
        {
            return [new ValidationIssue("style_similarity.metrics_required", "metrics", "Similarity metrics must be an object.")];
        }

        int measuredCount = 0;
        decimal measuredScore = 0m;
        foreach (string name in MetricNames)
        {
            if (!metrics.TryGetProperty(name, out JsonElement metric)
                || metric.ValueKind != JsonValueKind.Object
                || !metric.TryGetProperty("status", out JsonElement status)
                || status.ValueKind != JsonValueKind.String)
            {
                issues.Add(new ValidationIssue("style_similarity.metric_invalid", $"metrics.{name}", "A metric status is required."));
                continue;
            }

            if (status.GetString() != "Measured")
                continue;
            if (!metric.TryGetProperty("scoreFraction", out JsonElement score)
                || !score.TryGetDecimal(out decimal scoreValue))
            {
                issues.Add(new ValidationIssue("style_similarity.metric_invalid", $"metrics.{name}.scoreFraction", "A measured metric score is required."));
                continue;
            }

            measuredCount++;
            measuredScore += scoreValue;
        }

        decimal expectedCoverage = measuredCount / 4m;
        if (!document.TryGetProperty("coverageFraction", out JsonElement coverage)
            || !coverage.TryGetDecimal(out decimal coverageValue)
            || Math.Abs(coverageValue - expectedCoverage) > FractionTolerance)
        {
            issues.Add(new ValidationIssue("style_similarity.coverage_mismatch", "coverageFraction", "Coverage must equal the fraction of four measured metrics."));
        }

        decimal expectedScore = measuredCount == 0 ? 0m : measuredScore / measuredCount;
        if (!document.TryGetProperty("scoreFraction", out JsonElement scoreFraction)
            || !scoreFraction.TryGetDecimal(out decimal scoreFractionValue)
            || Math.Abs(scoreFractionValue - expectedScore) > FractionTolerance)
        {
            issues.Add(new ValidationIssue("style_similarity.score_mismatch", "scoreFraction", "Score must equal the arithmetic mean of measured metric scores."));
        }

        if (metrics.TryGetProperty("motion", out JsonElement motion)
            && motion.TryGetProperty("status", out JsonElement motionStatus)
            && motionStatus.ValueKind == JsonValueKind.String
            && motionStatus.GetString() == "Measured"
            && motion.TryGetProperty("measurement", out JsonElement measurement)
            && measurement.TryGetProperty("matchedShotCount", out JsonElement matched)
            && matched.TryGetInt32(out int matchedCount)
            && measurement.TryGetProperty("comparedShotCount", out JsonElement compared)
            && compared.TryGetInt32(out int comparedCount)
            && matchedCount > comparedCount)
        {
            issues.Add(new ValidationIssue("style_similarity.motion_count_invalid", "metrics.motion.measurement", "Matched shot count cannot exceed compared shot count."));
        }

        return issues;
    }
}
