using System.Text.Json;

namespace VideoFactory.VideoProduction.Domain.Validation;

/// <summary>Проверяет межполевую семантику Style Similarity V1 после JSON Schema validation.</summary>
public static class StyleSimilarityContractValidator
{
    private const decimal FractionTolerance = 0.000000000001m;
    private static readonly string[] MetricNames = ["cutTiming", "shotDuration", "transitions", "motion", "captions", "bpm"];

    /// <summary>Проверяет coverage, aggregate score и счётчики сопоставленных измерений.</summary>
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
            if (!metric.TryGetProperty("scoreFraction", out JsonElement metricScore)
                || !metricScore.TryGetDecimal(out decimal metricScoreValue))
            {
                issues.Add(new ValidationIssue("style_similarity.metric_invalid", $"metrics.{name}.scoreFraction", "A measured metric score is required."));
                continue;
            }

            measuredCount++;
            measuredScore += metricScoreValue;
        }

        decimal expectedCoverage = measuredCount / 6m;
        if (!document.TryGetProperty("coverageFraction", out JsonElement coverage)
            || !coverage.TryGetDecimal(out decimal coverageValue)
            || Math.Abs(coverageValue - expectedCoverage) > FractionTolerance)
        {
            issues.Add(new ValidationIssue("style_similarity.coverage_mismatch", "coverageFraction", "Coverage must equal the fraction of six measured metrics."));
        }

        decimal expectedScore = measuredScore / 6m * 100m;
        if (!document.TryGetProperty("score", out JsonElement score)
            || !score.TryGetDecimal(out decimal scoreValue)
            || Math.Abs(scoreValue - expectedScore) > FractionTolerance)
        {
            issues.Add(new ValidationIssue("style_similarity.score_mismatch", "score", "Score must equal the sum of six metric scores divided by six and multiplied by 100; skipped metrics contribute zero."));
        }

        ValidateMatchCounts(metrics, "transitions", issues);
        ValidateMatchCounts(metrics, "motion", issues);
        return issues;
    }

    private static void ValidateMatchCounts(JsonElement metrics, string metricName, List<ValidationIssue> issues)
    {
        if (metrics.TryGetProperty(metricName, out JsonElement metric)
            && metric.TryGetProperty("status", out JsonElement status)
            && status.ValueKind == JsonValueKind.String
            && status.GetString() == "Measured"
            && metric.TryGetProperty("measurement", out JsonElement measurement)
            && measurement.TryGetProperty("matchedCount", out JsonElement matched)
            && matched.TryGetInt32(out int matchedCount)
            && measurement.TryGetProperty("comparedCount", out JsonElement compared)
            && compared.TryGetInt32(out int comparedCount)
            && matchedCount > comparedCount)
        {
            issues.Add(new ValidationIssue($"style_similarity.{metricName}_count_invalid", $"metrics.{metricName}.measurement", "Matched shot count cannot exceed compared shot count."));
        }
    }
}
