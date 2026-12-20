using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Immutable;
using VideoFactory.VideoProduction.Application.Critique;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.QualityAssurance;
using VideoFactory.VideoProduction.UnitTests.Fixtures;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleSimilarityCritiqueTests
{
    [Theory]
    [InlineData("music", "Passed", 100)]
    [InlineData("speech", "Passed", 100)]
    [InlineData("insufficient", "Inconclusive", 100)]
    [InlineData("degraded", "Failed", 60)]
    public async Task PublishesCompleteArtifactAndReusesItWithoutRepeatedAnalysis(string scenario, string verdict, decimal score)
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"style-similarity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workspace, "data", "jobs", "render"));
        try
        {
            StyleProfile profile = StyleProfileFixture.CreateV3();
            ReferenceStyleAnalysis original = profile.ReferenceAnalysis!;
            ReferenceStyleAnalysis reference = scenario == "insufficient"
                ? new(original.Metadata, [new ReferenceStyleShot(0m, 1m, ReferenceMotionCategory.Unknown)], StyleMetric.Unknown(), original.Captions)
                : scenario == "speech"
                    ? new(original.Metadata, original.Shots, StyleMetric.Unknown(), original.Captions)
                    : original;
            ReferenceStyleAnalysis rendered = scenario == "degraded"
                ? new(original.Metadata, original.Shots.Select(shot => new ReferenceStyleShot(shot.StartFraction, shot.EndFraction,
                    shot.Motion == ReferenceMotionCategory.Static ? ReferenceMotionCategory.Pan : ReferenceMotionCategory.Static)).ToImmutableArray(),
                    StyleMetric.Known(original.BeatsPerMinute.Value!.Value * 2, 1m), original.Captions)
                : reference;
            if (scenario is "speech" or "insufficient")
                profile = StyleProfileFixture.CreateV3(referenceAnalysis: reference);
            ArtifactId referenceId = ArtifactId.New();
            ArtifactId profileArtifactId = CreateProfileArtifactId(profile);
            ArtifactId renderId = ArtifactId.New();
            string renderPath = Path.Combine(workspace, "data", "jobs", "render", "output.mp4");
            await File.WriteAllBytesAsync(renderPath, [1, 2, 3]);
            string renderHash = Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]));
            var store = new FakeArtifactStore(
                new ArtifactRecord(referenceId, "style-profile-reference", "reference.mp4", new string('a', 64), 1, null, null, "test"),
                new ArtifactRecord(profileArtifactId, "style-profile", "profile.json", new string('b', 64), 1, null, referenceId, "test"));
            var analyzer = new FakeAnalyzer(rendered, renderHash);
            var critique = new StyleSimilarityCritique(analyzer, store, workspace);
            var request = new StyleSimilarityCritiqueRequest(
                JobId.New(),
                VariantId.New(),
                profile,
                new ArtifactRecord(
                    renderId,
                    "render-output",
                    "data/jobs/render/output.mp4",
                    renderHash,
                    3,
                    null,
                    null,
                    "test"),
                renderPath);

            StyleSimilarityCritiqueResult first = await critique.EvaluateAndPublishAsync(request, CancellationToken.None);
            StyleSimilarityCritiqueResult second = await critique.EvaluateAndPublishAsync(request, CancellationToken.None);

            StyleSimilarityCritiqueResult.Published published = Assert.IsType<StyleSimilarityCritiqueResult.Published>(first);
            Assert.IsType<StyleSimilarityCritiqueResult.Published>(second);
            Assert.Equal(1, analyzer.CallCount);
            ArtifactRecord report = Assert.Single(store.Records, record => record.ArtifactType == "style-similarity");
            Assert.Equal(renderId, report.ParentArtifactId);
            Assert.Equal(published.Sha256, report.Sha256);
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(workspace, report.RelativePath)));
            Assert.Equal(referenceId.ToString(), document.RootElement.GetProperty("referenceArtifact").GetProperty("id").GetString());
            Assert.Equal(renderId.ToString(), document.RootElement.GetProperty("renderedArtifact").GetProperty("id").GetString());
            Assert.Equal("style-similarity-thresholds.v2", document.RootElement.GetProperty("thresholdsVersion").GetString());
            Assert.Equal(verdict, document.RootElement.GetProperty("visualQuality").GetProperty("verdict").GetString());
            Assert.Equal(score, published.Score);
            Assert.Equal(2, document.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(scenario == "insufficient" ? 0.142857142857m : scenario == "speech" ? 0.571428571429m : 0.714285714286m,
                document.RootElement.GetProperty("coverageFraction").GetDecimal());
            Assert.Equal("TransitionEffectsUnavailable", document.RootElement.GetProperty("metrics").GetProperty("transitions").GetProperty("reason").GetString());
            Assert.Equal("Skipped", document.RootElement.GetProperty("metrics").GetProperty("captions").GetProperty("status").GetString());
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task UnknownAnalysisResultStopsWithoutPublishingReport()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"style-similarity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        try
        {
            StyleProfile profile = StyleProfileFixture.CreateV3();
            ArtifactId referenceId = ArtifactId.New();
            var store = new FakeArtifactStore(
                new ArtifactRecord(referenceId, "style-profile-reference", "reference.mp4", new string('a', 64), 1, null, null, "test"),
                new ArtifactRecord(CreateProfileArtifactId(profile), "style-profile", "profile.json", new string('b', 64), 1, null, referenceId, "test"));
            string renderPath = Path.Combine(workspace, "render.mp4");
            await File.WriteAllBytesAsync(renderPath, [1, 2, 3]);
            string renderHash = Convert.ToHexStringLower(SHA256.HashData([1, 2, 3]));
            var critique = new StyleSimilarityCritique(
                new FakeAnalyzer(new ReferenceStyleStructureResult.UnknownResult(
                    "analysis.mimic_unknown_result", "unknown")),
                store,
                workspace);

            StyleSimilarityCritiqueResult result = await critique.EvaluateAndPublishAsync(
                new StyleSimilarityCritiqueRequest(
                    JobId.New(),
                    VariantId.New(),
                    profile,
                    new ArtifactRecord(
                        ArtifactId.New(), "render-output", "render.mp4", renderHash, 3, null, null, "test"),
                    renderPath),
                CancellationToken.None);

            StyleSimilarityCritiqueResult.Failed failed = Assert.IsType<StyleSimilarityCritiqueResult.Failed>(result);
            Assert.Equal("style_similarity.unknown_result", failed.ErrorCode);
            Assert.DoesNotContain(store.Records, record => record.ArtifactType == "style-similarity");
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static ArtifactId CreateProfileArtifactId(StyleProfile profile)
    {
        byte[] identity = Encoding.UTF8.GetBytes($"style-profile:{profile.Id}:{profile.RevisionId}");
        return new ArtifactId(new Guid(SHA256.HashData(identity).AsSpan(0, 16)));
    }

    private sealed class FakeAnalyzer : IReferenceStyleStructureAnalyzer
    {
        private readonly ReferenceStyleStructureResult result;

        public FakeAnalyzer(ReferenceStyleAnalysis analysis, string renderHash)
            : this(new ReferenceStyleStructureResult.Succeeded(
                analysis,
                new ReferenceStyleStructureProvenance(
                    "0.4.0",
                    new string('c', 40),
                    new string('d', 64),
                    renderHash)))
        {
        }

        public FakeAnalyzer(ReferenceStyleStructureResult result)
        {
            this.result = result;
        }

        public int CallCount { get; private set; }

        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeArtifactStore(params ArtifactRecord[] initial) : IArtifactStore
    {
        private readonly Dictionary<ArtifactId, ArtifactRecord> records = initial.ToDictionary(record => record.ArtifactId);

        public IReadOnlyCollection<ArtifactRecord> Records => records.Values;

        public Task<ArtifactRecord?> GetAsync(ArtifactId artifactId, CancellationToken cancellationToken) =>
            Task.FromResult(records.GetValueOrDefault(artifactId));

        public Task<ArtifactRecord?> FindLatestAsync(JobId jobId, string artifactType, CancellationToken cancellationToken) =>
            Task.FromResult(records.Values.LastOrDefault(record => record.JobId == jobId && record.ArtifactType == artifactType));

        public Task<IReadOnlyList<ArtifactRecord>> ListAsync(JobId jobId, string artifactType, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ArtifactRecord>>(records.Values
                .Where(record => record.JobId == jobId && record.ArtifactType == artifactType)
                .ToArray());

        public Task<ArtifactRegistrationResult> RegisterAsync(ArtifactRecord record, CancellationToken cancellationToken)
        {
            if (records.TryGetValue(record.ArtifactId, out ArtifactRecord? existing))
                return Task.FromResult<ArtifactRegistrationResult>(new ArtifactRegistrationResult.Existing(existing));
            records.Add(record.ArtifactId, record);
            return Task.FromResult<ArtifactRegistrationResult>(new ArtifactRegistrationResult.Created(record));
        }
    }
}
