using System.Collections.Immutable;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Media;

namespace VideoFactory.VideoProduction.UnitTests.QualityAssurance;

public sealed class OutputQualityAssuranceTests
{
    [Fact]
    public async Task AcceptsOutputWhenProbeAndFullDecodeMatchProfile()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            OutputQualityAssurance qa = new(
                new FakeProbe(CreateMetadata()),
                new FakeDecode(MediaDecodeResult.Succeeded()),
                TimeSpan.FromSeconds(5),
                65_536);

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(
                    path,
                    1080,
                    1920,
                    new FrameRate(30, 1),
                    900,
                    1,
                    true),
                CancellationToken.None);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.Equal(900, result.DurationFrames);
            Assert.Equal(1080, result.Width);
            Assert.Equal(1920, result.Height);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RejectsOutputWhenFullDecodeFails()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            OutputQualityAssurance qa = new(
                new FakeProbe(CreateMetadata()),
                new FakeDecode(MediaDecodeResult.Failed("media.decode_failed", "decode failed")),
                TimeSpan.FromSeconds(5),
                65_536);

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(path, 1080, 1920, new FrameRate(30, 1), 900, 1, true),
                CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal("media.decode_failed", result.ErrorCode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AcceptsDeprecatedYuvj420pAliasForConfiguredYuv420pProfile()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            OutputQualityAssurance qa = new(
                new FakeProbe(CreateMetadata("yuvj420p")),
                new FakeDecode(MediaDecodeResult.Succeeded()),
                TimeSpan.FromSeconds(5),
                65_536);

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(path, 1080, 1920, new FrameRate(30, 1), 900, 1, true, "yuv420p"),
                CancellationToken.None);

            Assert.True(result.IsSuccess, result.ErrorMessage);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RejectsCodecOutsideInstagramReelsProfile()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            MediaMetadata metadata = new(
                "mov,mp4,m4a",
                30_000_000,
                [new VideoStreamMetadata(0, "vp9", 1080, 1920, new FrameRate(30, 1), false, null)],
                [new AudioStreamMetadata(1, "aac", 48_000, 2)]);
            OutputQualityAssurance qa = new(
                new FakeProbe(metadata),
                new FakeDecode(MediaDecodeResult.Succeeded()),
                TimeSpan.FromSeconds(5),
                65_536);

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(path, 1080, 1920, new FrameRate(30, 1), 900, 1, true,
                    ExpectedVideoCodec: "h264", ExpectedAudioCodec: "aac"),
                CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal("media.video_codec_mismatch", result.ErrorCode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RejectsFinalOutputWhenMeasuredLoudnessMissesAudioDirectorTarget()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            OutputQualityAssurance qa = new(
                new FakeProbe(CreateMetadata()),
                new FakeDecode(MediaDecodeResult.Succeeded()),
                TimeSpan.FromSeconds(5),
                65_536,
                new FakeAudioQuality(OutputAudioQualityResult.Succeeded(-20m, -1.2m)));

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(path, 1080, 1920, new FrameRate(30, 1), 900, 1, true,
                    ExpectedLoudnessLufs: -16m, LoudnessToleranceLufs: 1m, MaximumTruePeakDbtp: -1m),
                CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal("media.audio_loudness_mismatch", result.ErrorCode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RejectsFinalOutputWhenMeasuredTruePeakExceedsAudioDirectorLimit()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            OutputQualityAssurance qa = new(
                new FakeProbe(CreateMetadata()),
                new FakeDecode(MediaDecodeResult.Succeeded()),
                TimeSpan.FromSeconds(5),
                65_536,
                new FakeAudioQuality(OutputAudioQualityResult.Succeeded(-16m, -0.4m)));

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(path, 1080, 1920, new FrameRate(30, 1), 900, 1, true,
                    ExpectedLoudnessLufs: -16m, LoudnessToleranceLufs: 1m, MaximumTruePeakDbtp: -1m),
                CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal("media.audio_true_peak_exceeded", result.ErrorCode);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AcceptsConfirmedSilenceWithoutApplyingFiniteLoudnessTargets()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1]);
            OutputQualityAssurance qa = new(
                new FakeProbe(CreateMetadata()),
                new FakeDecode(MediaDecodeResult.Succeeded()),
                TimeSpan.FromSeconds(5),
                65_536,
                new FakeAudioQuality(OutputAudioQualityResult.Silent()));

            OutputQualityResult result = await qa.VerifyAsync(
                new OutputQualityRequest(path, 1080, 1920, new FrameRate(30, 1), 900, 1, true,
                    ExpectedLoudnessLufs: -16m, LoudnessToleranceLufs: 1m, MaximumTruePeakDbtp: -1m),
                CancellationToken.None);

            Assert.True(result.IsSuccess, result.ErrorMessage);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static MediaMetadata CreateMetadata(string? pixelFormat = null) => new(
        "mov,mp4,m4a",
        30_000_000,
        ImmutableArray.Create(new VideoStreamMetadata(
            0,
            "h264",
            1080,
            1920,
            new FrameRate(30, 1),
            false,
            null, null, null, pixelFormat)),
        ImmutableArray.Create(new AudioStreamMetadata(1, "aac", 48_000, 2)));

    private sealed class FakeProbe(MediaMetadata metadata) : IMediaProbe
    {
        public Task<MediaProbeResult> ProbeAsync(ProbeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(MediaProbeResult.Succeeded(metadata));
    }

    private sealed class FakeDecode(MediaDecodeResult result) : IMediaDecodeVerifier
    {
        public Task<MediaDecodeResult> VerifyAsync(MediaDecodeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    private sealed class FakeAudioQuality(OutputAudioQualityResult result) : IOutputAudioQualityAnalyzer
    {
        public Task<OutputAudioQualityResult> AnalyzeAsync(
            OutputAudioQualityRequest request,
            CancellationToken cancellationToken) => Task.FromResult(result);
    }
}
