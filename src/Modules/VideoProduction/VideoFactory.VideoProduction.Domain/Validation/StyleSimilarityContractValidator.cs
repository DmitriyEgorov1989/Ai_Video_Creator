using System.Text.Json;

namespace VideoFactory.VideoProduction.Domain.Validation;

/// <summary>Проверяет межполевую семантику Style Similarity V1/V2 после JSON Schema validation.</summary>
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

        bool v2 = document.TryGetProperty("schemaVersion", out JsonElement version) && version.GetInt32() == 2;
        string[] names = v2 ? [.. MetricNames, "hardCutBoundaries"] : MetricNames;
        int measuredCount = 0;
        decimal measuredScore = 0m;
        foreach (string name in names)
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

        decimal expectedCoverage = measuredCount / (decimal)names.Length;
        if (!document.TryGetProperty("coverageFraction", out JsonElement coverage)
            || !coverage.TryGetDecimal(out decimal coverageValue)
            || Math.Abs(coverageValue - expectedCoverage) > FractionTolerance)
        {
            issues.Add(new ValidationIssue("style_similarity.coverage_mismatch", "coverageFraction", "Coverage must equal the measured metric count divided by the contract metric count."));
        }

        decimal expectedScore = v2
            ? measuredCount == 0 ? 0m : measuredScore / measuredCount * 100m
            : measuredScore / 6m * 100m;
        if (!document.TryGetProperty("score", out JsonElement score)
            || !score.TryGetDecimal(out decimal scoreValue)
            || Math.Abs(scoreValue - expectedScore) > FractionTolerance)
        {
            issues.Add(new ValidationIssue("style_similarity.score_mismatch", "score", v2
                ? "Score must equal the average measured score multiplied by 100; skipped metrics contribute no points."
                : "Score must equal the sum of six metric scores divided by six and multiplied by 100; skipped metrics contribute zero."));
        }

        ValidateMatchCounts(metrics, "transitions", issues);
        ValidateMatchCounts(metrics, "motion", issues);
        if (v2)
        {
            ValidateMatchCounts(metrics, "hardCutBoundaries", issues);
            bool sufficient = new[] { "cutTiming", "shotDuration", "hardCutBoundaries", "motion" }
                .All(name => metrics.TryGetProperty(name, out JsonElement metric)
                    && metric.GetProperty("status").GetString() == "Measured");
            string expectedVerdict = !sufficient ? "Inconclusive" : expectedScore >= 70m ? "Passed" : "Failed";
            if (!document.TryGetProperty("visualQuality", out JsonElement quality)
                || quality.GetProperty("verdict").GetString() != expectedVerdict)
                issues.Add(new("style_similarity.verdict_mismatch", "visualQuality.verdict", "Verdict must respect score and required structural and motion coverage."));
        }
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
