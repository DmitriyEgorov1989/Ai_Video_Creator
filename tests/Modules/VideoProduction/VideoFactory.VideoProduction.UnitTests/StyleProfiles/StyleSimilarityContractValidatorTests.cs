using System.Text.Json;
using System.Text.Json.Nodes;
using VideoFactory.VideoProduction.Domain.Validation;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleSimilarityContractValidatorTests
{
    [Theory]
    [InlineData(false, "Passed", null)]
    [InlineData(true, "Inconclusive", null)]
    [InlineData(true, "Passed", "style_similarity.verdict_mismatch")]
    public void V2RequiresStructuralAndMotionCoverageBeforeVerdict(bool missingMotion, string verdict, string? expectedCode)
    {
        JsonObject document = JsonNode.Parse(ReadFixtureText("style-similarity.v1.positive.json"))!.AsObject();
        JsonObject metrics = document["metrics"]!.AsObject();
        metrics["hardCutBoundaries"] = metrics["transitions"]!.DeepClone();
        metrics["transitions"] = new JsonObject { ["status"] = "Skipped", ["reason"] = "TransitionEffectsUnavailable" };
        metrics["captions"] = new JsonObject { ["status"] = "Skipped", ["reason"] = "ReferenceMetricUnavailable" };
        metrics["bpm"] = new JsonObject { ["status"] = "Skipped", ["reason"] = "ReferenceMetricUnavailable" };
        foreach (string name in new[] { "cutTiming", "shotDuration", "hardCutBoundaries", "motion" })
            metrics[name]!["scoreFraction"] = 1;
        if (missingMotion) metrics["motion"] = new JsonObject { ["status"] = "Skipped", ["reason"] = "InsufficientComparableData" };
        document["schemaVersion"] = 2;
        document["score"] = 100;
        document["coverageFraction"] = missingMotion ? 0.428571428571m : 0.571428571429m;
        document["visualQuality"]!["verdict"] = verdict;
        using JsonDocument parsed = JsonDocument.Parse(document.ToJsonString());

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(parsed.RootElement);

        if (expectedCode is null) Assert.Empty(issues);
        else Assert.Contains(issues, issue => issue.Code == expectedCode);
    }

    [Theory]
    [InlineData("style-similarity.v1.positive.json", 76.666666666667, 1)]
    [InlineData("style-similarity.v1.degraded.json", 35, 1)]
    [InlineData("style-similarity.v1.missing-ocr.json", 58.333333333333, 0.833333333333)]
    public void ReportFixturesHaveIndependentExpectedValues(string fixture, decimal expectedScore, decimal expectedCoverage)
    {
        using JsonDocument document = ReadFixture(fixture);

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(document.RootElement);

        Assert.Empty(issues);
        Assert.Equal(expectedScore, document.RootElement.GetProperty("score").GetDecimal());
        Assert.Equal(expectedCoverage, document.RootElement.GetProperty("coverageFraction").GetDecimal());
    }

    [Theory]
    [InlineData("style-similarity.v1.invalid-coverage.json", "style_similarity.coverage_mismatch")]
    [InlineData("style-similarity.v1.invalid-score.json", "style_similarity.score_mismatch")]
    public void RejectsInconsistentAggregateValues(string fixture, string expectedCode)
    {
        using JsonDocument document = ReadFixture(fixture);

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(document.RootElement);

        Assert.Contains(issues, issue => issue.Code == expectedCode);
    }

    [Theory]
    [InlineData("transitions", "style_similarity.transitions_count_invalid")]
    [InlineData("motion", "style_similarity.motion_count_invalid")]
    public void RejectsMoreMatchedShotsThanComparedShots(string metricName, string expectedCode)
    {
        JsonObject document = JsonNode.Parse(ReadFixtureText("style-similarity.v1.positive.json"))!.AsObject();
        document["metrics"]![metricName] = new JsonObject
        {
            ["status"] = "Measured",
            ["scoreFraction"] = 1,
            ["measurement"] = new JsonObject { ["matchFraction"] = 1, ["matchedCount"] = 2, ["comparedCount"] = 1 }
        };
        using JsonDocument parsed = JsonDocument.Parse(document.ToJsonString());

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(parsed.RootElement);

        Assert.Contains(issues, issue => issue.Code == expectedCode);
    }

    [Fact]
    public void AcceptsTwelveDecimalRoundingForRepeatingAverage()
    {
        JsonObject document = JsonNode.Parse(ReadFixtureText("style-similarity.v1.positive.json"))!.AsObject();
        foreach (string metricName in new[] { "cutTiming", "shotDuration", "transitions", "motion", "captions" })
            document["metrics"]![metricName]!["scoreFraction"] = 0;
        document["metrics"]!["bpm"]!["scoreFraction"] = 1;
        document["score"] = 16.666666666667m;
        using JsonDocument parsed = JsonDocument.Parse(document.ToJsonString());

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(parsed.RootElement);

        Assert.Empty(issues);
    }

    private static JsonDocument ReadFixture(string fileName) => JsonDocument.Parse(ReadFixtureText(fileName));

    private static string ReadFixtureText(string fileName) => File.ReadAllText(Path.Combine(
        FindRepositoryRoot(), "contracts", "fixtures", fileName));

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "contracts")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
