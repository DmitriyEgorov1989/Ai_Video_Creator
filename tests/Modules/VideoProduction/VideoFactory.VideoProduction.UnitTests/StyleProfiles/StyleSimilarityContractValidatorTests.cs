using System.Text.Json;
using System.Text.Json.Nodes;
using VideoFactory.VideoProduction.Domain.Validation;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleSimilarityContractValidatorTests
{
    [Fact]
    public void ValidFixtureHasConsistentScoreAndCoverage()
    {
        using JsonDocument document = ReadFixture("style-similarity.v1.valid.json");

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(document.RootElement);

        Assert.Empty(issues);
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

    [Fact]
    public void RejectsMoreMatchedShotsThanComparedShots()
    {
        JsonObject document = JsonNode.Parse(ReadFixtureText("style-similarity.v1.valid.json"))!.AsObject();
        document["metrics"]!["motion"] = new JsonObject
        {
            ["status"] = "Measured",
            ["scoreFraction"] = 1,
            ["measurement"] = new JsonObject { ["matchedShotCount"] = 2, ["comparedShotCount"] = 1 }
        };
        using JsonDocument parsed = JsonDocument.Parse(document.ToJsonString());

        IReadOnlyList<ValidationIssue> issues = StyleSimilarityContractValidator.ValidateSemantics(parsed.RootElement);

        Assert.Contains(issues, issue => issue.Code == "style_similarity.motion_count_invalid");
    }

    [Fact]
    public void AcceptsTwelveDecimalRoundingForRepeatingAverage()
    {
        JsonObject document = JsonNode.Parse(ReadFixtureText("style-similarity.v1.valid.json"))!.AsObject();
        document["metrics"]!["duration"]!["scoreFraction"] = 0;
        document["metrics"]!["hardCuts"]!["scoreFraction"] = 0;
        document["metrics"]!["bpm"]!["scoreFraction"] = 1;
        document["scoreFraction"] = 0.333333333333m;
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
