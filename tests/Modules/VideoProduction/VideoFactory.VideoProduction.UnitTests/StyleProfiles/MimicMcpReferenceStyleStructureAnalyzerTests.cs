using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Domain.Media;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class MimicMcpReferenceStyleStructureAnalyzerTests
{
    private const string PinnedSchemaSha256 = "cba68e7557b43bff16485a1a14f326328decabaa811f55b3d6dd025e6d3eb265";
    [Fact]
    public async Task AcceptsNativeNodeExecutableForCurrentPlatform()
    {
        using var workspace = new TemporaryWorkspace();
        string node = Path.Combine(workspace.Path, OperatingSystem.IsWindows() ? "node.exe" : "node");
        File.WriteAllText(node, string.Empty);
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path) with { NodeExecutablePath = node },
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None);

        Assert.Equal(6_000, Assert.IsType<ReferenceStyleStructureResult.Succeeded>(result).Analysis.Metadata.DurationMilliseconds);
        Assert.Equal(1, session.CallCount);
    }

    [Fact]
    public async Task RejectsExcessiveDurationBeforeOpeningMcpSession()
    {
        using var workspace = new TemporaryWorkspace();
        var factory = new FakeMimicMcpSessionFactory(new FakeMimicMcpSession([]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(ValidOptions(workspace.Path), factory,
            mediaProbe: new DurationProbe());

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None);

        Assert.Equal("analysis.mimic_duration_limit", Assert.IsType<ReferenceStyleStructureResult.Failed>(result).ErrorCode);
        Assert.Equal(0, factory.CreateCount);
    }

    private sealed class DurationProbe : IMediaProbe
    {
        public Task<MediaProbeResult> ProbeAsync(ProbeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(MediaProbeResult.Succeeded(new MediaMetadata("mp4", 3_600_000_000,
                [new VideoStreamMetadata(0, "h264", 360, 640, null, false, 0)], [])));
    }
    private const string ValidResultText = """
        {
          "styleSpec": {
            "source": "C:\\untrusted\\reference.mp4",
            "durationSeconds": 6,
            "width": 360,
            "height": 640,
            "fps": 30,
            "shots": [
              { "start": 0, "end": 2, "motion": { "type": "pan", "scaleTo": 1, "panX": 0.1, "panY": 0, "easing": "linear" } },
              { "start": 2, "end": 6, "motion": null }
            ],
            "transitions": [],
            "overlayChanges": [],
            "captions": null,
            "beats": [0.5, 1],
            "bpm": 120
          }
        }
        """;

    [Fact]
    public async Task RejectsChangedToolSchemaBeforeToolCall()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", "changed")]);
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        ReferenceStyleStructureResult.Failed failure = Assert.IsType<ReferenceStyleStructureResult.Failed>(result);
        Assert.Equal("analysis.mimic_schema_drift", failure.ErrorCode);
        Assert.Equal(0, session.CallCount);
    }

    [Fact]
    public async Task PublicAdapterRejectsUnpinnedMimicPackageBytes()
    {
        using var workspace = new TemporaryWorkspace();
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(ValidOptions(workspace.Path), new DurationProbe());

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        Assert.Equal(
            "analysis.mimic_package_integrity_mismatch",
            Assert.IsType<ReferenceStyleStructureResult.Failed>(result).ErrorCode);
    }

    [Fact]
    public async Task MapsStrictValidTextResultToOwnedAnalysis()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        ReferenceStyleStructureResult.Succeeded success = Assert.IsType<ReferenceStyleStructureResult.Succeeded>(result);
        Assert.Equal(6_000, success.Analysis.Metadata.DurationMilliseconds);
        Assert.Equal(2, success.Analysis.Shots.Length);
        Assert.Equal(ReferenceMotionCategory.Pan, success.Analysis.Shots[0].Motion);
        Assert.Equal(ReferenceMotionCategory.Unknown, success.Analysis.Shots[1].Motion);
        Assert.Equal(120m, success.Analysis.BeatsPerMinute.Value);
        Assert.Equal(1, session.CallCount);
        Assert.Equal("analyze_reference", session.LastToolName);
        Assert.Equal(workspace.VideoPath, session.LastArguments!["video"]);
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([])),
            success.Provenance.ReferenceSha256);
    }

    [Fact]
    public async Task AcceptsCommonFractionalFrameRatePrecision()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"fps\": 30", "\"fps\": 29.97002997")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        ReferenceStyleStructureResult.Succeeded success = Assert.IsType<ReferenceStyleStructureResult.Succeeded>(result);
        Assert.InRange(
            success.Analysis.Metadata.FrameRate.Numerator / (decimal)success.Analysis.Metadata.FrameRate.Denominator,
            29.970028m,
            29.970031m);
    }

    [Fact]
    public async Task AcceptsBoundedAudioContainerPaddingWithoutStretchingShotFractions()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"durationSeconds\": 6", "\"durationSeconds\": 6.046")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session), mediaProbe: new PaddingProbe(6_046_000, true));

        var result = Assert.IsType<ReferenceStyleStructureResult.Succeeded>(
            await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None));

        Assert.Equal(6046, result.Analysis.Metadata.DurationMilliseconds);
        Assert.Equal(2m / 6m, result.Analysis.Shots[0].EndFraction);
        Assert.Equal(1m, result.Analysis.Shots[^1].EndFraction);
    }

    private sealed class PaddingProbe(long duration, bool audio) : IMediaProbe
    {
        public Task<MediaProbeResult> ProbeAsync(ProbeRequest request, CancellationToken token) =>
            Task.FromResult(MediaProbeResult.Succeeded(new MediaMetadata("mp4", duration,
                [new VideoStreamMetadata(0, "h264", 360, 640, null, false, 0)],
                audio ? [new AudioStreamMetadata(1, "aac", 48_000, 2)] : [])));
    }

    [Theory]
    [InlineData("6.046", 6_046_000, false)]
    [InlineData("6.101", 6_101_000, true)]
    [InlineData("5.990", 5_990_000, true)]
    [InlineData("6.046", 7_000_000, true)]
    [InlineData("6.046", 0, true)]
    public async Task RejectsUnverifiedOrExcessiveTimelineDifference(string duration, long probeDuration, bool audio)
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"durationSeconds\": 6", $"\"durationSeconds\": {duration}")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session), mediaProbe: probeDuration == 0 ? null : new PaddingProbe(probeDuration, audio));

        var result = Assert.IsType<ReferenceStyleStructureResult.Failed>(
            await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None));

        Assert.Equal("analysis.mimic_output_invalid", result.ErrorCode);
    }

    [Theory]
    [InlineData("5.996")]
    [InlineData("6.004")]
    public async Task AcceptsCentisecondEndpointRoundingWithoutInventingShotTime(string duration)
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"durationSeconds\": 6", $"\"durationSeconds\": {duration}")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(ValidOptions(workspace.Path), new FakeMimicMcpSessionFactory(session));

        var result = Assert.IsType<ReferenceStyleStructureResult.Succeeded>(
            await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None));

        Assert.Equal(2m / 6m, result.Analysis.Shots[0].EndFraction);
        Assert.Equal(1m, result.Analysis.Shots[^1].EndFraction);
    }

    [Theory]
    [InlineData("cut", "")]
    [InlineData("dissolve", "")]
    [InlineData("dip-to-black", "")]
    [InlineData("dip-to-white", "")]
    [InlineData("wipe", ",\"direction\":\"left\"")]
    public async Task ValidTransitionMeasurementsDoNotDiscardSupportedAnalysis(string kind, string direction)
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"transitions\": []",
                $"\"transitions\": [{{\"time\":2,\"kind\":\"{kind}\",\"durationSeconds\":0.033{direction}}}]")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path), new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None);

        var success = Assert.IsType<ReferenceStyleStructureResult.Succeeded>(result);
        Assert.Equal(6_000, success.Analysis.Metadata.DurationMilliseconds);
        Assert.Equal(2, success.Analysis.Shots.Length);
        Assert.Equal(ReferenceMotionCategory.Pan, success.Analysis.Shots[0].Motion);
        Assert.Equal(120m, success.Analysis.BeatsPerMinute.Value);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[1]")]
    [InlineData("[{\"time\":2,\"kind\":\"cut\"}]")]
    [InlineData("[{\"time\":-1,\"kind\":\"cut\",\"durationSeconds\":0.1}]")]
    [InlineData("[{\"time\":7,\"kind\":\"cut\",\"durationSeconds\":0.1}]")]
    [InlineData("[{\"time\":2,\"kind\":\"cut\",\"durationSeconds\":7}]")]
    [InlineData("[{\"time\":2,\"kind\":\"cut\",\"durationSeconds\":0}]")]
    [InlineData("[{\"time\":2,\"kind\":\"invented\",\"durationSeconds\":0.1}]")]
    [InlineData("[{\"time\":2,\"kind\":\"cut\",\"durationSeconds\":0.1,\"direction\":\"left\"}]")]
    [InlineData("[{\"time\":2,\"kind\":\"wipe\",\"durationSeconds\":0.1,\"direction\":\"diagonal\"}]")]
    [InlineData("[{\"time\":2,\"kind\":\"cut\",\"durationSeconds\":0.1,\"time\":3}]")]
    public async Task MalformedTransitionMeasurementsRemainRejected(string transitions)
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"transitions\": []", $"\"transitions\": {transitions}")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path), new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None);

        Assert.Equal("analysis.mimic_output_invalid", Assert.IsType<ReferenceStyleStructureResult.Failed>(result).ErrorCode);
    }

    [Fact]
    public async Task ValidOverlayMeasurementsDoNotDiscardSupportedAnalysis()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"overlayChanges\": []", "\"overlayChanges\": [1,3.5]")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path), new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None);

        var success = Assert.IsType<ReferenceStyleStructureResult.Succeeded>(result);
        Assert.Equal(6_000, success.Analysis.Metadata.DurationMilliseconds);
        Assert.Equal(2, success.Analysis.Shots.Length);
        Assert.Equal(120m, success.Analysis.BeatsPerMinute.Value);
    }

    [Theory]
    [InlineData("\"transitions\": []", "\"transitions\": [{ \"kind\": \"dissolve\" }]")]
    [InlineData("\"overlayChanges\": []", "\"overlayChanges\": [-1]")]
    [InlineData("\"overlayChanges\": []", "\"overlayChanges\": [7]")]
    [InlineData("\"overlayChanges\": []", "\"overlayChanges\": [\"1\"]")]
    [InlineData("\"overlayChanges\": []", "\"overlayChanges\": [{}]")]
    [InlineData("\"overlayChanges\": []", "\"overlayChanges\": null")]
    [InlineData("\"durationSeconds\": 6", "\"durationSeconds\": 7")]
    public async Task RejectsUnsupportedOrInconsistentMeasuredStructure(string current, string replacement)
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace(current, replacement)]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        Assert.Equal(
            "analysis.mimic_output_invalid",
            Assert.IsType<ReferenceStyleStructureResult.Failed>(result).ErrorCode);
    }

    [Fact]
    public async Task RejectsUnsafePathsBeforeOpeningSession()
    {
        using var workspace = new TemporaryWorkspace();
        MimicMcpAdapterOptions valid = ValidOptions(workspace.Path);
        (string NodePath, string VideoPath)[] unsafePaths =
        [
            ("https://example.test/node.exe", workspace.VideoPath),
            (@"\\localhost\share\node.exe", workspace.VideoPath),
            (@"\\?\C:\tools\node.exe", workspace.VideoPath),
            (Path.Combine(workspace.Path, "dist", "..", "node.exe"), workspace.VideoPath),
            (valid.NodeExecutablePath, "https://example.test/reference.mp4")
        ];
        foreach ((string nodePath, string videoPath) in unsafePaths)
        {
            var factory = new FakeMimicMcpSessionFactory(new FakeMimicMcpSession([]));
            using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
                valid with { NodeExecutablePath = nodePath },
                factory);

            ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
                new ReferenceStyleStructureRequest(videoPath),
                CancellationToken.None);

            ReferenceStyleStructureResult.Failed failure = Assert.IsType<ReferenceStyleStructureResult.Failed>(result);
            Assert.Equal("analysis.mimic_path_invalid", failure.ErrorCode);
            Assert.Equal(0, factory.CreateCount);
        }
    }

    [Fact]
    public async Task RejectsPathThroughReparsePointWhenSupported()
    {
        using var workspace = new TemporaryWorkspace();
        string linkPath = Path.Combine(Path.GetTempPath(), $"mimic-link-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateSymbolicLink(linkPath, workspace.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        try
        {
            var factory = new FakeMimicMcpSessionFactory(new FakeMimicMcpSession([]));
            using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
                ValidOptions(workspace.Path) with { NodeExecutablePath = Path.Combine(linkPath,
                    OperatingSystem.IsWindows() ? "node.exe" : "node") },
                factory);

            ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
                new ReferenceStyleStructureRequest(workspace.VideoPath),
                CancellationToken.None);

            Assert.Equal(
                "analysis.mimic_path_invalid",
                Assert.IsType<ReferenceStyleStructureResult.Failed>(result).ErrorCode);
            Assert.Equal(0, factory.CreateCount);
        }
        finally
        {
            Directory.Delete(linkPath);
        }
    }

    [Fact]
    public async Task CreatesUniqueWorkingDirectoryInsideWorkspace()
    {
        using var workspace = new TemporaryWorkspace();
        var factory = new FakeMimicMcpSessionFactory(new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", "changed")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(ValidOptions(workspace.Path), factory);

        await sut.AnalyzeAsync(new ReferenceStyleStructureRequest(workspace.VideoPath), CancellationToken.None);
        await sut.AnalyzeAsync(new ReferenceStyleStructureRequest(workspace.VideoPath), CancellationToken.None);

        Assert.Equal(2, factory.WorkingDirectories.Count);
        Assert.Equal(2, factory.WorkingDirectories.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(factory.WorkingDirectories, directory =>
        {
            Assert.StartsWith(workspace.Path + Path.DirectorySeparatorChar, directory, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(directory));
        });
    }

    [Fact]
    public async Task RemovesOnlyStaleMimicWorkingDirectories()
    {
        using var workspace = new TemporaryWorkspace();
        string stale = Path.Combine(workspace.Path, "mimic-stale");
        string recent = Path.Combine(workspace.Path, "mimic-recent");
        Directory.CreateDirectory(stale);
        Directory.CreateDirectory(recent);
        File.WriteAllText(Path.Combine(stale, "partial.bin"), "partial");
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        var factory = new FakeMimicMcpSessionFactory(new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", "changed")]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path) with { StaleWorkingDirectoryAge = TimeSpan.FromHours(1) },
            factory);

        await sut.AnalyzeAsync(new ReferenceStyleStructureRequest(workspace.VideoPath), CancellationToken.None);

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public async Task RejectsWorkspaceOverByteBudgetBeforeOpeningSession()
    {
        using var workspace = new TemporaryWorkspace();
        string active = Path.Combine(workspace.Path, "mimic-active");
        Directory.CreateDirectory(active);
        await File.WriteAllBytesAsync(Path.Combine(active, "partial.bin"), new byte[16]);
        var factory = new FakeMimicMcpSessionFactory(new FakeMimicMcpSession([]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path) with { MaxWorkspaceBytes = 8 },
            factory);

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        ReferenceStyleStructureResult.Failed failure =
            Assert.IsType<ReferenceStyleStructureResult.Failed>(result);
        Assert.Equal("analysis.mimic_workspace_budget_exceeded", failure.ErrorCode);
        Assert.Equal(0, factory.CreateCount);
    }

    [Fact]
    public void CanonicalSchemaHashMatchesPinnedAlgorithm()
    {
        const string schema = """
            {"type":"object","properties":{"video":{"type":"string"}},"required":["video"],"additionalProperties":false}
            """;

        Assert.Equal(
            "0b46af1a27846026c92ff9ed35570cedcd67cb6d0c14aa5176ecbb99ea526dd6",
            MimicSchemaHash.Compute(schema));
    }

    [Fact]
    public void OperationKeyUsesEveryPinnedIdentityComponent()
    {
        string reference = new('a', 64);
        string baseline = MimicAnalysisOperationKey.Create(reference, "0.4.0", "contract-v1", new string('b', 64));

        Assert.Equal(baseline, MimicAnalysisOperationKey.Create(reference, "0.4.0", "contract-v1", new string('b', 64)));
        Assert.NotEqual(baseline, MimicAnalysisOperationKey.Create(new string('c', 64), "0.4.0", "contract-v1", new string('b', 64)));
        Assert.NotEqual(baseline, MimicAnalysisOperationKey.Create(reference, "0.4.1", "contract-v1", new string('b', 64)));
        Assert.NotEqual(baseline, MimicAnalysisOperationKey.Create(reference, "0.4.0", "contract-v2", new string('b', 64)));
        Assert.NotEqual(baseline, MimicAnalysisOperationKey.Create(reference, "0.4.0", "contract-v1", new string('d', 64)));
    }

    [Theory]
    [InlineData(true, "Mimic failed", "analysis.mimic_tool_error")]
    [InlineData(false, "not-json", "analysis.mimic_output_invalid")]
    public async Task ReturnsTypedFailureForInvalidToolResult(bool isError, string text, string expectedCode)
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(isError, [text]));
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path),
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        ReferenceStyleStructureResult.Failed failure = Assert.IsType<ReferenceStyleStructureResult.Failed>(result);
        Assert.Equal(expectedCode, failure.ErrorCode);
        Assert.Equal(1, session.CallCount);
    }

    [Fact]
    public async Task EnforcesOutputAndReferenceDurationLimits()
    {
        using var workspace = new TemporaryWorkspace();
        MimicMcpAdapterOptions valid = ValidOptions(workspace.Path);
        var oversizedSession = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText]));
        using var outputLimited = new MimicMcpReferenceStyleStructureAnalyzer(
            valid with { MaxOutputBytes = 10 },
            new FakeMimicMcpSessionFactory(oversizedSession));

        ReferenceStyleStructureResult outputResult = await outputLimited.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        Assert.Equal(
            "analysis.mimic_output_limit",
            Assert.IsType<ReferenceStyleStructureResult.Failed>(outputResult).ErrorCode);

        var longSession = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            new MimicMcpCallResult(false, [ValidResultText.Replace("\"durationSeconds\": 6", "\"durationSeconds\": 600")]));
        using var durationLimited = new MimicMcpReferenceStyleStructureAnalyzer(
            valid with { MaxReferenceDuration = TimeSpan.FromMinutes(5) },
            new FakeMimicMcpSessionFactory(longSession));

        ReferenceStyleStructureResult durationResult = await durationLimited.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        Assert.Equal(
            "analysis.mimic_duration_limit",
            Assert.IsType<ReferenceStyleStructureResult.Failed>(durationResult).ErrorCode);
    }

    [Fact]
    public async Task TimesOutOnceAndDisposesSessionWithoutRetry()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            call: async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable.");
            });
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path) with
            {
                Deadline = TimeSpan.FromMilliseconds(75),
                ShutdownTimeout = TimeSpan.FromMilliseconds(10)
            },
            new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        ReferenceStyleStructureResult.UnknownResult timeout = Assert.IsType<ReferenceStyleStructureResult.UnknownResult>(result);
        Assert.Equal("analysis.mimic_unknown_result", timeout.ErrorCode);
        Assert.Equal(1, session.CallCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task RuntimeWorkspaceLimitAfterToolStartIsUnknownAndCleansPartialFilesWithoutRetry()
    {
        using var workspace = new TemporaryWorkspace();
        var session = new FakeMimicMcpSession(
            [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)],
            call: async cancellationToken =>
            {
                string directory = Assert.Single(Directory.GetDirectories(workspace.Path, "mimic-*"));
                await File.WriteAllBytesAsync(Path.Combine(directory, "partial.bin"), new byte[16], cancellationToken);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable.");
            });
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path) with { MaxWorkspaceBytes = 8 }, new FakeMimicMcpSessionFactory(session));

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(new(workspace.VideoPath), CancellationToken.None);

        Assert.Equal("analysis.mimic_workspace_budget_exceeded", Assert.IsType<ReferenceStyleStructureResult.UnknownResult>(result).ErrorCode);
        Assert.Equal(1, session.CallCount);
        Assert.Equal(1, session.DisposeCount);
        Assert.Empty(Directory.GetDirectories(workspace.Path, "mimic-*"));
    }

    [Fact]
    public async Task ConvertsUnexpectedSessionExitToTypedFailure()
    {
        using var workspace = new TemporaryWorkspace();
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path),
            new ThrowingMimicMcpSessionFactory());

        ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        Assert.Equal(
            "analysis.mimic_failed",
            Assert.IsType<ReferenceStyleStructureResult.Failed>(result).ErrorCode);
    }

    [Fact]
    public async Task LimitsConcurrentSessions()
    {
        using var workspace = new TemporaryWorkspace();
        var factory = new GatedMimicMcpSessionFactory();
        using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
            ValidOptions(workspace.Path) with { MaxConcurrentSessions = 1 },
            factory);

        Task<ReferenceStyleStructureResult> first = sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);
        await factory.FirstSessionCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<ReferenceStyleStructureResult> second = sut.AnalyzeAsync(
            new ReferenceStyleStructureRequest(workspace.VideoPath),
            CancellationToken.None);

        Task completed = await Task.WhenAny(factory.SecondSessionCreated.Task, Task.Delay(100));
        Assert.NotSame(factory.SecondSessionCreated.Task, completed);
        factory.Release.TrySetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, factory.MaximumActiveSessions);
        Assert.Equal(2, factory.CreateCount);
    }

    private static MimicMcpAdapterOptions ValidOptions(string workspaceRoot) => new(
        Path.Combine(workspaceRoot, OperatingSystem.IsWindows() ? "node.exe" : "node"),
        Path.Combine(workspaceRoot, "dist", "index.js"),
        workspaceRoot,
        TimeSpan.FromSeconds(5),
        TimeSpan.FromMilliseconds(100),
        64 * 1024,
        1,
        TimeSpan.FromMinutes(10));

    private sealed class FakeMimicMcpSessionFactory(IMimicMcpSession session) : IMimicMcpSessionFactory
    {
        public int CreateCount { get; private set; }

        public List<string> WorkingDirectories { get; } = [];

        public Task<IMimicMcpSession> CreateAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            CreateCount++;
            WorkingDirectories.Add(workingDirectory);
            return Task.FromResult(session);
        }
    }

    private sealed class ThrowingMimicMcpSessionFactory : IMimicMcpSessionFactory
    {
        public Task<IMimicMcpSession> CreateAsync(string workingDirectory, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Mimic process exited with code 7.");
    }

    private sealed class FakeMimicMcpSession(
        IReadOnlyList<MimicMcpTool> tools,
        MimicMcpCallResult? callResult = null,
        Func<CancellationToken, Task<MimicMcpCallResult>>? call = null) : IMimicMcpSession
    {
        public int CallCount { get; private set; }

        public int DisposeCount { get; private set; }

        public string? LastToolName { get; private set; }

        public IReadOnlyDictionary<string, object?>? LastArguments { get; private set; }

        public string? ServerVersion => "0.4.0";

        public Task<IReadOnlyList<MimicMcpTool>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(tools);

        public Task<MimicMcpCallResult> CallToolAsync(
            string toolName,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastToolName = toolName;
            LastArguments = arguments;
            return call is null
                ? Task.FromResult(callResult ?? new MimicMcpCallResult(false, []))
                : call(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GatedMimicMcpSessionFactory : IMimicMcpSessionFactory
    {
        private int activeSessions;

        public TaskCompletionSource FirstSessionCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondSessionCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CreateCount { get; private set; }

        public int MaximumActiveSessions { get; private set; }

        public Task<IMimicMcpSession> CreateAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            CreateCount++;
            int active = Interlocked.Increment(ref activeSessions);
            MaximumActiveSessions = Math.Max(MaximumActiveSessions, active);
            if (CreateCount == 1) FirstSessionCreated.TrySetResult();
            if (CreateCount == 2) SecondSessionCreated.TrySetResult();
            return Task.FromResult<IMimicMcpSession>(new GatedSession(this));
        }

        private sealed class GatedSession(GatedMimicMcpSessionFactory owner) : IMimicMcpSession
        {
            public string? ServerVersion => "0.4.0";

            public async Task<IReadOnlyList<MimicMcpTool>> ListToolsAsync(CancellationToken cancellationToken)
            {
                await owner.Release.Task.WaitAsync(cancellationToken);
                return [new MimicMcpTool("analyze_reference", PinnedSchemaSha256)];
            }

            public Task<MimicMcpCallResult> CallToolAsync(
                string toolName,
                IReadOnlyDictionary<string, object?> arguments,
                CancellationToken cancellationToken) =>
                Task.FromResult(new MimicMcpCallResult(false, ["not-json"]));

            public ValueTask DisposeAsync()
            {
                Interlocked.Decrement(ref owner.activeSessions);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class TemporaryWorkspace : IDisposable
    {
        public TemporaryWorkspace()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mimic-unit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(System.IO.Path.Combine(Path, "dist"));
            File.WriteAllText(System.IO.Path.Combine(Path, OperatingSystem.IsWindows() ? "node.exe" : "node"), string.Empty);
            File.WriteAllText(System.IO.Path.Combine(Path, "dist", "index.js"), string.Empty);
            VideoPath = System.IO.Path.Combine(Path, "reference.mp4");
            File.WriteAllText(VideoPath, string.Empty);
        }

        public string Path { get; }

        public string VideoPath { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
