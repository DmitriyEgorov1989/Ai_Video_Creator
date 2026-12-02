using System.Text.Json;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleProfileTests
{
    [Fact]
    public void InvalidNumericInvariantsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StyleMetric.Known(1m, 1.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => StyleMetric.Known(decimal.MaxValue, 1m));

        Assert.Throws<ArgumentOutOfRangeException>(() => new PacingStyleProfile(
            durationMilliseconds: StyleMetric.Known(-1m, 1m),
            shotCount: StyleMetric.Unknown(),
            cutsPerMinute: StyleMetric.Unknown(),
            medianShotDurationMilliseconds: StyleMetric.Unknown(),
            shotDurationP25Milliseconds: StyleMetric.Unknown(),
            shotDurationP75Milliseconds: StyleMetric.Unknown(),
            openingShotDurationMilliseconds: StyleMetric.Unknown()));

        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioStyleProfile(
            targetLoudnessLufs: StyleMetric.Known(-4m, 1m),
            maximumTruePeakDbtp: StyleMetric.Unknown()));

        Assert.Throws<ArgumentException>(() => new PacingStyleProfile(
            durationMilliseconds: StyleMetric.Unknown(),
            shotCount: StyleMetric.Unknown(),
            cutsPerMinute: StyleMetric.Unknown(),
            medianShotDurationMilliseconds: StyleMetric.Known(700m, 1m),
            shotDurationP25Milliseconds: StyleMetric.Known(800m, 1m),
            shotDurationP75Milliseconds: StyleMetric.Known(1_700m, 1m),
            openingShotDurationMilliseconds: StyleMetric.Unknown()));
    }

    [Fact]
    public void FingerprintIsDeterministicAndIncludesAnalyzerVersions()
    {
        StyleProfile first = CreateProfile([
            new StyleProfileProvenance("vision", "2.0.0", new string('a', 64)),
            new StyleProfileProvenance("ffmpeg", "7.1", new string('a', 64))]);
        StyleProfile sameContent = CreateProfile([
            new StyleProfileProvenance("ffmpeg", "7.1", new string('a', 64)),
            new StyleProfileProvenance("vision", "2.0.0", new string('a', 64))]);
        StyleProfile changedAnalyzer = CreateProfile([
            new StyleProfileProvenance("ffmpeg", "7.2", new string('a', 64)),
            new StyleProfileProvenance("vision", "2.0.0", new string('a', 64))]);

        Assert.Matches("^[0-9a-f]{64}$", first.Fingerprint);
        Assert.Equal("358d4420dd5efdd1384dab6d2d77483e2a75435a012bc8ac43874d1fd6b56480", first.Fingerprint);
        Assert.Equal(first.Fingerprint, sameContent.Fingerprint);
        Assert.NotEqual(first.Fingerprint, changedAnalyzer.Fingerprint);
    }

    [Fact]
    public void FingerprintNormalizesEquivalentDecimalRepresentations()
    {
        StyleProfile first = CreateProfile([
            new StyleProfileProvenance("ffmpeg", "7.1", new string('a', 64))],
            confidenceFraction: 1.0m);
        StyleProfile sameValues = CreateProfile([
            new StyleProfileProvenance("ffmpeg", "7.1", new string('a', 64))],
            confidenceFraction: 1.00m);

        Assert.Equal(first.Fingerprint, sameValues.Fingerprint);
    }

    [Fact]
    public void JsonRepresentationUsesSchemaStringsForIdsAndEnums()
    {
        StyleProfile profile = CreateProfile([
            new StyleProfileProvenance("ffmpeg", "7.1", new string('a', 64))]);

        string json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using JsonDocument document = JsonDocument.Parse(json);

        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("id").ValueKind);
        Assert.Equal("Known", document.RootElement.GetProperty("pacing").GetProperty("durationMilliseconds").GetProperty("status").GetString());
        Assert.Equal("High", document.RootElement.GetProperty("visual").GetProperty("motion").GetProperty("value").GetString());
    }

    [Fact]
    public void CompleteProfileRoundTripsThroughValidatedJsonConstructor()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web);
        StyleProfile profile = CreateProfile([
            new StyleProfileProvenance("ffmpeg", "7.1", new string('a', 64))]);

        StyleProfile? deserialized = JsonSerializer.Deserialize<StyleProfile>(
            JsonSerializer.Serialize(profile, options),
            options);

        Assert.NotNull(deserialized);
        Assert.Equal(profile.Fingerprint, deserialized.Fingerprint);
        Assert.Equal(profile.Id, deserialized.Id);
    }

    [Fact]
    public void MetricCanBeDeserializedThroughItsValidatedConstructor()
    {
        StyleMetric? metric = JsonSerializer.Deserialize<StyleMetric>(
            """{"status":"Known","value":1.5,"confidenceFraction":0.8}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(StyleMetric.Known(1.5m, 0.8m), metric);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<StyleMetric>(
            """{"status":0,"value":1.5,"confidenceFraction":0.8}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<StyleCategory<MotionLevel>>(
            """{"value":" High ","confidenceFraction":0.8}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<StyleProfileId>(
            "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<StyleProfileId>(
            "{}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static StyleProfile CreateProfile(
        IEnumerable<StyleProfileProvenance> provenance,
        decimal confidenceFraction = 1m) =>
        new(
            StyleProfileId.New(),
            StyleProfileRevisionId.New(),
            new PacingStyleProfile(
                StyleMetric.Known(30_000m, confidenceFraction),
                StyleMetric.Known(12m, confidenceFraction),
                StyleMetric.Known(22m, 0.95m),
                StyleMetric.Known(1_200m, 0.95m),
                StyleMetric.Known(800m, 0.9m),
                StyleMetric.Known(1_700m, 0.9m),
                StyleMetric.Known(900m, confidenceFraction)),
            new SpeechStyleProfile(
                StyleMetric.Known(0.72m, 0.9m),
                StyleMetric.Known(350m, 0.85m),
                StyleMetric.Known(145m, 0.9m)),
            new VisualStyleProfile(
                new StyleCategory<MotionLevel>(MotionLevel.High, 0.8m),
                new StyleCategory<ExposureStyle>(ExposureStyle.Balanced, 0.9m),
                new StyleCategory<PaletteStyle>(PaletteStyle.Warm, 0.75m),
                new StyleCategory<VisualHookKind>(VisualHookKind.ProductReveal, 0.8m)),
            new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.LowerThird, 0.9m)),
            new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Cut, confidenceFraction)),
            new AudioStyleProfile(
                StyleMetric.Known(-16m, confidenceFraction),
                StyleMetric.Known(-1m, confidenceFraction)),
            provenance);
}
