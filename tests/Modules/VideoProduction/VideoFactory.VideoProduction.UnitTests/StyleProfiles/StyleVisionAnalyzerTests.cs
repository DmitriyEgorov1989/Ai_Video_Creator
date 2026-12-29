using System.Collections.Immutable;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.UnitTests.Fixtures;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleVisionAnalyzerTests
{
    [Theory]
    [InlineData(0.9, true)]
    [InlineData(0.4, false)]
    public async Task CaptionAppearanceUsesConfidenceGateAndSurvivesCachedResult(double confidence, bool accepted)
    {
        CaptionAppearance appearance = new(StyleProfileFixture.CreateRecipe([0m, 1m]).Captions,
            CaptionFontPreset.Inter, CaptionHighlightKind.None, "#FFFF00", 0m, (decimal)confidence, true);
        var response = (StyleVisionResult.Succeeded)CreateProviderSuccess();
        response = response with { Analysis = response.Analysis with { CaptionAppearance = appearance } };
        StubProvider provider = new(0m, response);
        StyleVisionAnalyzer analyzer = new(provider, new InMemoryAttemptStore(), new InMemoryApprovalStore());
        var request = CreateAnalyzerRequest(1m);

        var first = Assert.IsType<StyleVisionAnalyzerResult.Succeeded>(await analyzer.ExecuteAsync(request, CancellationToken.None));
        var repeated = Assert.IsType<StyleVisionAnalyzerResult.Succeeded>(await analyzer.ExecuteAsync(request, CancellationToken.None));

        Assert.Equal(accepted ? appearance : null, first.Analysis.CaptionAppearance);
        Assert.Equal(first.Analysis.CaptionAppearance, repeated.Analysis.CaptionAppearance);
        Assert.Equal(1, provider.AnalyzeCallCount);
    }
    [Fact]
    public async Task EstimateAboveLimitRequiresApprovalWithoutCallingProvider()
    {
        StubProvider provider = new(0.02m, CreateProviderSuccess());
        InMemoryAttemptStore attempts = new();
        InMemoryApprovalStore approvals = new();
        StyleVisionAnalyzer analyzer = new(provider, attempts, approvals);

        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(
            CreateAnalyzerRequest(costLimitUsd: 0.01m),
            CancellationToken.None);

        StyleVisionAnalyzerResult.CostApprovalRequired required =
            Assert.IsType<StyleVisionAnalyzerResult.CostApprovalRequired>(result);
        Assert.Equal(0.02m, required.Estimate.EstimatedCostUsd);
        Assert.Equal(0m, required.AccumulatedActualCostUsd);
        Assert.Equal(0.01m, required.CostLimitUsd);
        Assert.Equal(1, required.ApprovalVersion);
        Assert.Equal(0, provider.AnalyzeCallCount);
    }

    [Fact]
    public async Task ApprovedRetryCallsProviderOnceAndSavesUsageAndActualCost()
    {
        StubProvider provider = new(0.02m, CreateProviderSuccess());
        InMemoryAttemptStore attempts = new();
        InMemoryApprovalStore approvals = new();
        StyleVisionAnalyzer analyzer = new(provider, attempts, approvals);
        StyleVisionAnalyzerRequest request = CreateAnalyzerRequest(costLimitUsd: 0.01m);
        await analyzer.ExecuteAsync(request, CancellationToken.None);
        approvals.Approve();

        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(request, CancellationToken.None);

        StyleVisionAnalyzerResult.Succeeded succeeded =
            Assert.IsType<StyleVisionAnalyzerResult.Succeeded>(result);
        Assert.Equal(1, provider.AnalyzeCallCount);
        Assert.Equal(0.003m, succeeded.Usage.ActualCostUsd);
        StyleVisionAttemptRecord saved = Assert.Single(attempts.Records, record => record.Status == "succeeded");
        Assert.Equal(10, saved.PromptTokens);
        Assert.Equal(2, saved.PromptCacheHitTokens);
        Assert.Equal(8, saved.PromptCacheMissTokens);
        Assert.Equal(2, saved.CompletionTokens);
        Assert.Equal(0.003m, saved.ActualCostUsd);
    }

    [Fact]
    public async Task MapsLowConfidenceToUnknownUsingRequestThreshold()
    {
        StubProvider provider = new(0m, CreateProviderSuccess());
        StyleVisionAnalyzer analyzer = new(provider, new InMemoryAttemptStore(), new InMemoryApprovalStore());
        StyleVisionAnalyzerRequest request = CreateAnalyzerRequest(costLimitUsd: 1m) with
        {
            ConfidenceThresholdFraction = 0.8m
        };

        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(request, CancellationToken.None);

        StyleVisionAnalyzerResult.Succeeded succeeded =
            Assert.IsType<StyleVisionAnalyzerResult.Succeeded>(result);
        Assert.Equal(CaptionLayout.LowerThird, succeeded.Analysis.Captions.Value);
        Assert.Equal(VisualHookKind.Unknown, succeeded.Analysis.VisualHook.Value);
        Assert.Equal(0.75m, succeeded.Analysis.VisualHook.ConfidenceFraction);
    }

    [Fact]
    public async Task RejectedApprovalDoesNotCreateAnotherPendingVersionOrCallProvider()
    {
        StubProvider provider = new(0.02m, CreateProviderSuccess());
        InMemoryApprovalStore approvals = new();
        StyleVisionAnalyzer analyzer = new(provider, new InMemoryAttemptStore(), approvals);
        StyleVisionAnalyzerRequest request = CreateAnalyzerRequest(costLimitUsd: 0.01m);
        StyleVisionAnalyzerResult.CostApprovalRequired pending =
            Assert.IsType<StyleVisionAnalyzerResult.CostApprovalRequired>(
                await analyzer.ExecuteAsync(request, CancellationToken.None));
        await approvals.ResolveAsync(
            request.IntakeSessionId, request.TelegramUserId, pending.ApprovalVersion,
            StyleVisionApprovalDecision.Reject, CancellationToken.None);

        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(request, CancellationToken.None);

        StyleVisionAnalyzerResult.Failed failed = Assert.IsType<StyleVisionAnalyzerResult.Failed>(result);
        Assert.Equal("style_vision.cost_rejected", failed.ErrorCode);
        Assert.Equal(0, provider.AnalyzeCallCount);
        Assert.Equal(pending.ApprovalVersion, (await approvals.FindAsync(
            request.IntakeSessionId, CancellationToken.None))!.Version);
    }

    [Fact]
    public async Task CompletedSuccessIsReturnedWithoutSecondProviderCall()
    {
        StubProvider provider = new(0m, CreateProviderSuccess());
        InMemoryAttemptStore attempts = new();
        StyleVisionAnalyzer analyzer = new(provider, attempts, new InMemoryApprovalStore());
        StyleVisionAnalyzerRequest request = CreateAnalyzerRequest(1m);

        await analyzer.ExecuteAsync(request, CancellationToken.None);
        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(request, CancellationToken.None);

        StyleVisionAnalyzerResult.Succeeded succeeded =
            Assert.IsType<StyleVisionAnalyzerResult.Succeeded>(result);
        Assert.Equal(PaletteStyle.Warm, succeeded.Analysis.Palette.Value);
        Assert.Equal(1, provider.AnalyzeCallCount);
    }

    [Fact]
    public async Task UnknownStartedAttemptBlocksAutomaticRetry()
    {
        StubProvider provider = new(0.02m, CreateProviderSuccess());
        InMemoryAttemptStore attempts = new()
        {
            Ledger = new StyleVisionCostLedger(StyleVisionCostLedgerState.Unknown, null, false)
        };
        StyleVisionAnalyzer analyzer = new(provider, attempts, new InMemoryApprovalStore());

        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(
            CreateAnalyzerRequest(1m), CancellationToken.None);

        StyleVisionAnalyzerResult.Failed failed = Assert.IsType<StyleVisionAnalyzerResult.Failed>(result);
        Assert.Equal("style_vision.cost_unknown", failed.ErrorCode);
        Assert.Equal(0, provider.EstimateCallCount);
        Assert.Equal(0, provider.AnalyzeCallCount);
    }

    [Fact]
    public async Task CallerCancellationCompletesAttemptWithUnknownCostUsingNonCancelledToken()
    {
        using CancellationTokenSource cancellation = new();
        CancelingProvider provider = new(cancellation);
        InMemoryAttemptStore attempts = new();
        StyleVisionAnalyzer analyzer = new(provider, attempts, new InMemoryApprovalStore());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            analyzer.ExecuteAsync(CreateAnalyzerRequest(1m), cancellation.Token));

        StyleVisionAttemptRecord failed = Assert.Single(attempts.Records, record => record.Status == "failed");
        Assert.Equal("style_vision.caller_cancelled", failed.ErrorCode);
        Assert.Null(failed.ActualCostUsd);
        Assert.False(attempts.SaveCancellationStates[^1]);
    }

    [Fact]
    public async Task PreservesTypedTimeoutFailureAtApplicationBoundary()
    {
        StubProvider provider = new(
            0m,
            new StyleVisionResult.TimedOut("style_vision.provider_timeout", "timed out", null));
        StyleVisionAnalyzer analyzer = new(provider, new InMemoryAttemptStore(), new InMemoryApprovalStore());

        StyleVisionAnalyzerResult result = await analyzer.ExecuteAsync(
            CreateAnalyzerRequest(1m), CancellationToken.None);

        StyleVisionAnalyzerResult.Failed failed = Assert.IsType<StyleVisionAnalyzerResult.Failed>(result);
        Assert.Equal(StyleVisionFailureKind.TimedOut, failed.Kind);
    }

    private static StyleVisionAnalyzerRequest CreateAnalyzerRequest(decimal costLimitUsd) => new(
        Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
        123,
        costLimitUsd,
        0.5m,
        new StyleVisionRequest(
            new string('a', 64),
            ImmutableArray.Create(new StyleVisionFrame(
                new byte[] { 0xff, 0xd8, 0xff, 0xd9 },
                0,
                320,
                180,
                new string('b', 64),
                StyleReferenceFramePurpose.Opening)),
            null));

    private static StyleVisionResult CreateProviderSuccess() => new StyleVisionResult.Succeeded(
        new StyleVisionProviderAnalysis(
            new StyleVisionProviderCategory("LowerThird", 0.9m),
            new StyleVisionProviderCategory("Warm", 0.8m),
            new StyleVisionProviderCategory("Cut", 0.95m),
            new StyleVisionProviderCategory("ProductReveal", 0.75m)),
        new StyleVisionUsage(10, 2, 8, 2, 0.003m));

    private sealed class StubProvider(decimal estimatedCostUsd, StyleVisionResult result) : IStyleVisionProvider
    {
        public int EstimateCallCount { get; private set; }
        public int AnalyzeCallCount { get; private set; }

        public Task<StyleVisionCostEstimate> EstimateCostAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken)
        {
            EstimateCallCount++;
            return Task.FromResult(new StyleVisionCostEstimate(estimatedCostUsd, "test", "test-model"));
        }

        public Task<StyleVisionResult> AnalyzeAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken)
        {
            AnalyzeCallCount++;
            return Task.FromResult(result);
        }
    }

    private sealed class InMemoryAttemptStore : IStyleVisionAttemptStore
    {
        public List<StyleVisionAttemptRecord> Records { get; } = [];
        public List<bool> SaveCancellationStates { get; } = [];
        public StyleVisionCostLedger Ledger { get; init; } =
            new(StyleVisionCostLedgerState.Known, 0m, false);

        public Task<StyleVisionCostLedger> GetLedgerAsync(Guid intakeSessionId, CancellationToken cancellationToken)
        {
            StyleVisionAttemptRecord? completed = Records.LastOrDefault(item => item.Status == "succeeded");
            return Task.FromResult(completed is null
                ? Ledger
                : new StyleVisionCostLedger(StyleVisionCostLedgerState.Known, completed.ActualCostUsd, true));
        }

        public Task<StyleVisionAttemptRecord?> FindSucceededAsync(
            Guid intakeSessionId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Records.LastOrDefault(item => item.Status == "succeeded"));

        public Task SaveAsync(StyleVisionAttemptRecord attempt, CancellationToken cancellationToken)
        {
            Records.Add(attempt);
            SaveCancellationStates.Add(cancellationToken.IsCancellationRequested);
            return Task.CompletedTask;
        }
    }

    private sealed class CancelingProvider(CancellationTokenSource cancellation) : IStyleVisionProvider
    {
        public Task<StyleVisionCostEstimate> EstimateCostAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new StyleVisionCostEstimate(0m, "test", "test-model"));

        public Task<StyleVisionResult> AnalyzeAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.FromCanceled<StyleVisionResult>(cancellationToken);
        }
    }

    private sealed class InMemoryApprovalStore : IStyleVisionApprovalStore
    {
        private StyleVisionApproval? approval;

        public Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken) =>
            Task.FromResult(approval);

        public Task<StyleVisionApproval> SavePendingAsync(
            Guid intakeSessionId,
            long telegramUserId,
            decimal estimatedCostUsd,
            decimal accumulatedActualCostUsd,
            decimal limitUsd,
            CancellationToken cancellationToken)
        {
            approval ??= new StyleVisionApproval(
                Guid.NewGuid(), intakeSessionId, telegramUserId, 1,
                estimatedCostUsd, accumulatedActualCostUsd, limitUsd,
                StyleVisionApprovalStatus.Pending, DateTimeOffset.UtcNow, null);
            return Task.FromResult(approval);
        }

        public Task<bool> ResolveAsync(
            Guid intakeSessionId,
            long telegramUserId,
            int version,
            StyleVisionApprovalDecision decision,
            CancellationToken cancellationToken)
        {
            if (approval is null || approval.Version != version || approval.TelegramUserId != telegramUserId)
                return Task.FromResult(false);
            approval = approval with
            {
                Status = decision == StyleVisionApprovalDecision.Approve
                    ? StyleVisionApprovalStatus.Approved
                    : StyleVisionApprovalStatus.Rejected,
                DecidedAt = DateTimeOffset.UtcNow
            };
            return Task.FromResult(true);
        }

        public void Approve() => approval = approval! with
        {
            Status = StyleVisionApprovalStatus.Approved,
            DecidedAt = DateTimeOffset.UtcNow
        };
    }
}
