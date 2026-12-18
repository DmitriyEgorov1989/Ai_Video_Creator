using System.Security.Cryptography;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.IntegrationTests.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.StyleProfiles;

public sealed class StyleProfileInfrastructureAdaptersTests
{
    private static readonly Guid SessionId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const long UserId = 123;

    [Fact]
    public async Task ReferenceSourceRejectsPathOutsideWorkspace()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            ArtifactId referenceId = ArtifactId.New();
            ArtifactRecord reference = new(
                referenceId, "StyleProfileReferenceVideo", "../reference.mp4", new string('a', 64), 1,
                null, null, "test");
            StyleProfileReferenceSource source = new(
                new IntakeStore(CreateIntake(referenceId)),
                new RecordingArtifactStore(reference),
                root,
                1m,
                0.5m);

            StyleProfileReferenceSourceResult result = await source.LoadAsync(
                SessionId, UserId, CancellationToken.None);

            StyleProfileReferenceSourceResult.Failed failed =
                Assert.IsType<StyleProfileReferenceSourceResult.Failed>(result);
            Assert.Equal("style_profile.reference_path_invalid", failed.ErrorCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReferenceSourceVerifiesReferenceAndFrameHashes()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] referenceBytes = "reference"u8.ToArray();
            string referencePath = Path.Combine(root, "style-profiles", "reference.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(referencePath)!);
            await File.WriteAllBytesAsync(referencePath, referenceBytes);
            ArtifactId referenceId = ArtifactId.New();
            ArtifactRecord reference = new(
                referenceId,
                "StyleProfileReferenceVideo",
                "style-profiles/reference.mp4",
                Hash(referenceBytes),
                referenceBytes.Length,
                null,
                null,
                "test");
            StyleProfileReferenceSource source = new(
                new IntakeStore(CreateIntake(referenceId)),
                new RecordingArtifactStore(reference),
                root,
                1m,
                0.5m);

            StyleProfileReferenceSourceResult loadedResult = await source.LoadAsync(
                SessionId, UserId, CancellationToken.None);

            StyleProfileReferenceSourceResult.Loaded loaded =
                Assert.IsType<StyleProfileReferenceSourceResult.Loaded>(loadedResult);
            Assert.Equal(referencePath, loaded.Reference.LocalAnalysisRequest.FilePath);
            Assert.Equal(root, loaded.Reference.LocalAnalysisRequest.FrameOutputRoot);
            Assert.Equal(
                $"style-profiles/intake/{SessionId:N}/frames",
                loaded.Reference.LocalAnalysisRequest.FrameRelativeDirectory);

            string frameDirectory = Path.Combine(
                root, "style-profiles", "intake", SessionId.ToString("N"), "frames");
            Directory.CreateDirectory(frameDirectory);
            byte[] frameBytes = [1, 2, 3];
            await File.WriteAllBytesAsync(Path.Combine(frameDirectory, "frame.jpg"), frameBytes);
            StyleReferenceFrame frame = new(
                "frame.jpg", 1_000, 10, 20, new string('0', 64), StyleReferenceFramePurpose.Opening);

            StyleProfileFrameSourceResult frameResult = await source.LoadFramesAsync(
                SessionId, [frame], CancellationToken.None);

            StyleProfileFrameSourceResult.Failed failed =
                Assert.IsType<StyleProfileFrameSourceResult.Failed>(frameResult);
            Assert.Equal("style_profile.frame_hash_mismatch", failed.ErrorCode);

            StyleReferenceFrame verifiedFrame = frame with { Sha256 = Hash(frameBytes) };
            StyleProfileFrameSourceResult verifiedResult = await source.LoadFramesAsync(
                SessionId, [verifiedFrame], CancellationToken.None);

            StyleProfileFrameSourceResult.Loaded verified =
                Assert.IsType<StyleProfileFrameSourceResult.Loaded>(verifiedResult);
            StyleVisionFrame visionFrame = Assert.Single(verified.Frames);
            Assert.Equal(frameBytes, visionFrame.JpegBytes.ToArray());
            Assert.Equal(verifiedFrame.Sha256, visionFrame.Sha256);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReferenceSourceRejectsArtifactOfAnotherType()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] bytes = "reference"u8.ToArray();
            string path = Path.Combine(root, "reference.mp4");
            await File.WriteAllBytesAsync(path, bytes);
            ArtifactId referenceId = ArtifactId.New();
            ArtifactRecord artifact = new(
                referenceId, "final-mp4", "reference.mp4", Hash(bytes), bytes.Length,
                null, null, "test");
            StyleProfileReferenceSource source = new(
                new IntakeStore(CreateIntake(referenceId)),
                new RecordingArtifactStore(artifact),
                root, 1m, 0.5m);

            StyleProfileReferenceSourceResult result = await source.LoadAsync(
                SessionId, UserId, CancellationToken.None);

            StyleProfileReferenceSourceResult.Failed failed =
                Assert.IsType<StyleProfileReferenceSourceResult.Failed>(result);
            Assert.Equal("style_profile.reference_type_invalid", failed.ErrorCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PublisherAtomicallyMovesProfileAndRegistersCompleteArtifactRecord()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            StyleProfile profile = CreateProfile();
            ArtifactId referenceId = ArtifactId.New();
            string relativePath =
                $"style-profiles/profiles/{profile.Id}/revisions/{profile.RevisionId}.json";
            string finalPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            RecordingArtifactStore artifacts = new()
            {
                OnRegister = record =>
                {
                    Assert.True(File.Exists(finalPath));
                    Assert.Equal("style-profile", record.ArtifactType);
                    Assert.Equal(relativePath, record.RelativePath);
                    Assert.Equal(referenceId, record.ParentArtifactId);
                    Assert.Equal("style-profile-publisher-v1", record.ToolVersion);
                    Assert.NotNull(record.Sha256);
                    Assert.NotNull(record.SizeBytes);
                    using JsonDocument metadata = JsonDocument.Parse(record.MetadataJson!);
                    Assert.Equal(profile.SchemaVersion, metadata.RootElement.GetProperty("schemaVersion").GetInt32());
                    Assert.Equal(SessionId.ToString("N"), metadata.RootElement.GetProperty("sessionId").GetString());
                    Assert.Equal(UserId, metadata.RootElement.GetProperty("telegramUserId").GetInt64());
                }
            };
            StyleProfileArtifactPublisher publisher = new(artifacts, root, "style-profile-publisher-v1");

            StyleProfileArtifactPublicationResult result = await publisher.PublishAsync(
                SessionId, UserId, profile, referenceId, CancellationToken.None);

            StyleProfileArtifactPublicationResult.Published published =
                Assert.IsType<StyleProfileArtifactPublicationResult.Published>(result);
            ArtifactRecord record = Assert.Single(artifacts.Registered);
            Assert.Equal(published.ArtifactId, record.ArtifactId);
            byte[] bytes = await File.ReadAllBytesAsync(finalPath);
            Assert.Equal(Hash(bytes), record.Sha256);
            Assert.Equal(bytes.LongLength, record.SizeBytes);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(finalPath)!, "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PublisherReusesSameContentAcrossIntakeSessions()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            StyleProfile profile = CreateProfile();
            RecordingArtifactStore artifacts = new();
            StyleProfileArtifactPublisher publisher = new(artifacts, root);
            StyleProfileArtifactPublicationResult.Published first = Assert.IsType<StyleProfileArtifactPublicationResult.Published>(
                await publisher.PublishAsync(SessionId, UserId, profile, ArtifactId.New(), CancellationToken.None));
            artifacts.Found = Assert.Single(artifacts.Registered);

            StyleProfileArtifactPublicationResult.Published repeated = Assert.IsType<StyleProfileArtifactPublicationResult.Published>(
                await publisher.PublishAsync(Guid.NewGuid(), UserId, profile, ArtifactId.New(), CancellationToken.None));

            Assert.Equal(first.ArtifactId, repeated.ArtifactId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PersistedStructureAnalyzerReusesVerifiedArtifactAfterRestart()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] referenceBytes = "reference"u8.ToArray();
            string referencePath = Path.Combine(root, "reference.mp4");
            await File.WriteAllBytesAsync(referencePath, referenceBytes);
            ArtifactId referenceId = ArtifactId.New();
            RecordingArtifactStore artifacts = new();
            CountingStructureAnalyzer firstInner = new();
            PersistedReferenceStyleStructureAnalyzer first = new(firstInner, artifacts, root);
            ReferenceStyleStructureRequest request = new(
                referencePath, SessionId, referenceId, Hash(referenceBytes));

            ReferenceStyleStructureResult firstResult = await first.AnalyzeAsync(request, CancellationToken.None);
            artifacts.Found = Assert.Single(artifacts.Registered);
            PersistedReferenceStyleStructureAnalyzer restarted = new(
                new ThrowingStructureAnalyzer(), artifacts, root);
            ReferenceStyleStructureResult recovered = await restarted.AnalyzeAsync(request, CancellationToken.None);

            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(firstResult);
            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(recovered);
            Assert.Equal(1, firstInner.CallCount);
            Assert.Equal("style-profile-mimic-analysis", artifacts.Found.ArtifactType);
            Assert.Equal(referenceId, artifacts.Found.ParentArtifactId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PersistedStructureAnalyzerReusesArtifactFromSqliteAfterRestart()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] referenceBytes = "reference"u8.ToArray();
            string referencePath = Path.Combine(root, "reference.mp4");
            await File.WriteAllBytesAsync(referencePath, referenceBytes);
            ArtifactId referenceId = ArtifactId.New();
            SqliteArtifactStore artifacts = new(database.ConnectionString);
            Assert.IsType<ArtifactRegistrationResult.Created>(await artifacts.RegisterAsync(
                new ArtifactRecord(
                    referenceId, "StyleProfileReferenceVideo", "reference.mp4", Hash(referenceBytes),
                    referenceBytes.Length, null, null, "test"),
                CancellationToken.None));
            CountingStructureAnalyzer firstInner = new();
            ReferenceStyleStructureRequest request = new(
                referencePath, SessionId, referenceId, Hash(referenceBytes));
            PersistedReferenceStyleStructureAnalyzer first = new(firstInner, artifacts, root);

            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(
                await first.AnalyzeAsync(request, CancellationToken.None));
            PersistedReferenceStyleStructureAnalyzer restarted = new(
                new ThrowingStructureAnalyzer(),
                new SqliteArtifactStore(database.ConnectionString),
                root);

            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(
                await restarted.AnalyzeAsync(request, CancellationToken.None));
            Assert.Equal(1, firstInner.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PersistedStructureAnalyzerDoesNotRepeatUnknownOperationAfterRestart()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] referenceBytes = "same-reference"u8.ToArray();
            string referencePath = Path.Combine(root, "reference.mp4");
            await File.WriteAllBytesAsync(referencePath, referenceBytes);
            string referenceSha256 = Hash(referenceBytes);
            RecordingArtifactStore artifacts = new();
            PersistedReferenceStyleStructureAnalyzer first = new(
                new UnknownStructureAnalyzer(),
                artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString),
                root);

            ReferenceStyleStructureResult interrupted = await first.AnalyzeAsync(
                new ReferenceStyleStructureRequest(
                    referencePath, SessionId, ArtifactId.New(), referenceSha256),
                CancellationToken.None);
            PersistedReferenceStyleStructureAnalyzer restarted = new(
                new ThrowingStructureAnalyzer(),
                artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString),
                root);
            ReferenceStyleStructureResult recovered = await restarted.AnalyzeAsync(
                new ReferenceStyleStructureRequest(
                    referencePath, Guid.NewGuid(), ArtifactId.New(), referenceSha256),
                CancellationToken.None);

            Assert.IsType<ReferenceStyleStructureResult.UnknownResult>(interrupted);
            ReferenceStyleStructureResult.UnknownResult unknown =
                Assert.IsType<ReferenceStyleStructureResult.UnknownResult>(recovered);
            Assert.Equal("analysis.mimic_unknown_result", unknown.ErrorCode);
            Assert.Empty(artifacts.Registered);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PersistedStructureAnalyzerAllowsRetryAfterKnownPreCallFailure()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] referenceBytes = "retryable-reference"u8.ToArray();
            string referencePath = Path.Combine(root, "reference.mp4");
            await File.WriteAllBytesAsync(referencePath, referenceBytes);
            ReferenceStyleStructureRequest request = new(
                referencePath, SessionId, ArtifactId.New(), Hash(referenceBytes));
            RecordingArtifactStore artifacts = new();
            PersistedReferenceStyleStructureAnalyzer first = new(
                new FailedStructureAnalyzer(), artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString), root);

            Assert.IsType<ReferenceStyleStructureResult.Failed>(
                await first.AnalyzeAsync(request, CancellationToken.None));
            CountingStructureAnalyzer retryInner = new();
            PersistedReferenceStyleStructureAnalyzer retry = new(
                retryInner, artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString), root);

            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(
                await retry.AnalyzeAsync(request, CancellationToken.None));
            Assert.Equal(1, retryInner.CallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PersistedStructureAnalyzerReusesSuccessfulOperationAcrossIntakeSessions()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] referenceBytes = "shared-reference"u8.ToArray();
            string referencePath = Path.Combine(root, "reference.mp4");
            await File.WriteAllBytesAsync(referencePath, referenceBytes);
            string referenceSha256 = Hash(referenceBytes);
            RecordingArtifactStore artifacts = new();
            CountingStructureAnalyzer firstInner = new();
            PersistedReferenceStyleStructureAnalyzer first = new(
                firstInner,
                artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString),
                root);

            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(await first.AnalyzeAsync(
                new ReferenceStyleStructureRequest(
                    referencePath, SessionId, ArtifactId.New(), referenceSha256),
                CancellationToken.None));
            ArtifactRecord firstArtifact = Assert.Single(artifacts.Registered);
            artifacts.Found = firstArtifact;
            PersistedReferenceStyleStructureAnalyzer restarted = new(
                new ThrowingStructureAnalyzer(),
                artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString),
                root);

            ReferenceStyleStructureResult recovered = await restarted.AnalyzeAsync(
                new ReferenceStyleStructureRequest(
                    referencePath, Guid.NewGuid(), ArtifactId.New(), referenceSha256),
                CancellationToken.None);

            Assert.IsType<ReferenceStyleStructureResult.Succeeded>(recovered);
            Assert.Equal(1, firstInner.CallCount);
            Assert.Equal(2, artifacts.Registered.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PersistedStructureAnalyzerDoesNotRepeatContextlessRenderAnalysisAfterTimeout()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        string root = CreateTemporaryDirectory();
        try
        {
            byte[] renderBytes = "render"u8.ToArray();
            string renderPath = Path.Combine(root, "render.mp4");
            await File.WriteAllBytesAsync(renderPath, renderBytes);
            ReferenceStyleStructureRequest request = new(renderPath, ReferenceSha256: Hash(renderBytes));
            RecordingArtifactStore artifacts = new();
            PersistedReferenceStyleStructureAnalyzer first = new(
                new UnknownStructureAnalyzer(),
                artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString),
                root);

            Assert.IsType<ReferenceStyleStructureResult.UnknownResult>(
                await first.AnalyzeAsync(request, CancellationToken.None));
            PersistedReferenceStyleStructureAnalyzer restarted = new(
                new ThrowingStructureAnalyzer(),
                artifacts,
                new SqliteMimicAnalysisOperationStore(database.ConnectionString),
                root);

            ReferenceStyleStructureResult recovered = await restarted.AnalyzeAsync(
                request,
                CancellationToken.None);

            ReferenceStyleStructureResult.UnknownResult unknown =
                Assert.IsType<ReferenceStyleStructureResult.UnknownResult>(recovered);
            Assert.Equal("analysis.mimic_unknown_result", unknown.ErrorCode);
            Assert.Empty(artifacts.Registered);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"style-profile-adapters-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static StyleProfileIntakeSession CreateIntake(ArtifactId referenceId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new StyleProfileIntakeSession(
            SessionId, UserId, UserId, StyleProfileIntakeStatus.Analyzing,
            "Test", "TEST", referenceId, null, null, null, null, null, now, now);
    }

    private static StyleProfile CreateProfile() => new(
        new StyleProfileId(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")),
        new StyleProfileRevisionId(Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc")),
        new PacingStyleProfile(
            StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown(),
            StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
        new SpeechStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
        new VisualStyleProfile(
            new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Unknown, 0m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
        new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m)),
        new AudioStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown()),
        [new StyleProfileProvenance("test", "1.0", new string('a', 64))]);

    private sealed class RecordingArtifactStore(ArtifactRecord? found = null) : IArtifactStore
    {
        public ArtifactRecord? Found { get; set; } = found;
        public Action<ArtifactRecord>? OnRegister { get; init; }
        public List<ArtifactRecord> Registered { get; } = [];

        public Task<ArtifactRecord?> GetAsync(ArtifactId artifactId, CancellationToken cancellationToken) =>
            Task.FromResult(Found?.ArtifactId == artifactId ? Found : null);

        public Task<ArtifactRegistrationResult> RegisterAsync(
            ArtifactRecord record,
            CancellationToken cancellationToken)
        {
            OnRegister?.Invoke(record);
            Registered.Add(record);
            if (Found?.ArtifactId == record.ArtifactId)
                return Task.FromResult<ArtifactRegistrationResult>(new ArtifactRegistrationResult.Existing(Found));
            return Task.FromResult<ArtifactRegistrationResult>(new ArtifactRegistrationResult.Created(record));
        }

        public Task<ArtifactRecord?> FindLatestAsync(JobId jobId, string artifactType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ArtifactRecord>> ListAsync(JobId jobId, string artifactType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class CountingStructureAnalyzer : IReferenceStyleStructureAnalyzer
    {
        public int CallCount { get; private set; }

        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<ReferenceStyleStructureResult>(new ReferenceStyleStructureResult.Succeeded(
                new ReferenceStyleAnalysis(
                    new ReferenceMediaMetadata(1_000, 360, 640, new(30, 1)),
                    [new ReferenceStyleShot(0m, 1m, ReferenceMotionCategory.Static)],
                    StyleMetric.Unknown(),
                    new ReferenceCaptionAvailability(
                        ReferenceCaptionAvailabilityStatus.Unavailable,
                        ReferenceCaptionUnavailableReason.WindowsOcrUnavailable)),
                new ReferenceStyleStructureProvenance(
                    MimicMcpReferenceStyleStructureAnalyzer.ExpectedServerVersion,
                    MimicMcpReferenceStyleStructureAnalyzer.ExpectedCommitSha,
                    MimicMcpReferenceStyleStructureAnalyzer.ExpectedSchemaSha256,
                    request.ReferenceSha256!)));
        }
    }

    private sealed class ThrowingStructureAnalyzer : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Mimic must not be called when a valid artifact exists.");
    }

    private sealed class UnknownStructureAnalyzer : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<ReferenceStyleStructureResult>(new ReferenceStyleStructureResult.UnknownResult(
                "analysis.mimic_unknown_result",
                "Mimic result is unknown after timeout."));
    }

    private sealed class FailedStructureAnalyzer : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<ReferenceStyleStructureResult>(new ReferenceStyleStructureResult.Failed(
                "analysis.mimic_path_invalid",
                "Mimic was not called."));
    }

    private sealed class IntakeStore(StyleProfileIntakeSession intake) : IStyleProfileStore
    {
        public Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(
            long telegramUserId,
            CancellationToken cancellationToken) =>
            Task.FromResult<StyleProfileIntakeSession?>(telegramUserId == intake.TelegramUserId ? intake : null);

        public Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StartStyleProfileIntakeResult> StartIntakeAsync(Guid sessionId, long telegramUserId, long telegramChatId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(Guid sessionId, long telegramUserId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(Guid sessionId, long telegramUserId, ArtifactId referenceArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PublishStyleProfileRevisionResult> PublishAsync(Guid sessionId, long telegramUserId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(Guid sessionId, long telegramUserId, string errorCode, string errorMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(Guid sessionId, long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredStyleProfileRevision?> GetRevisionAsync(long telegramUserId, StyleProfileRevisionId revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ActiveStyleProfileSelection?> GetActiveAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SetActiveStyleProfileResult> SetActiveAsync(long telegramUserId, StyleProfileRevisionId? revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
