using System.Text.Json;
using System.Text.Json.Nodes;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Validation;
using VideoFactory.VideoProduction.UnitTests.Fixtures;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleProfileTests
{
    [Fact]
    public void V4PreservesItalicSerifAndTwoNormalizedPlacementBands()
    {
        CaptionAppearance appearance = new(CreateCaptions(), CaptionFontPreset.PTSerif, CaptionHighlightKind.None,
            "#FFFF00", 0m, 0.9m, true, italic: true,
            placements: [new(0m, 0.2m, 0.1m, 0.1m, 0.8m, 0.2m), new(0.2m, 1m, 0.1m, 0.7m, 0.8m, 0.2m)]);
        StyleProfile profile = new(StyleProfileFixture.CreateV3(), StyleProfileRevisionId.New(), appearance);
        string json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var restored = Assert.IsType<StyleProfileContractResult.Accepted>(StyleProfileContractDispatcher.Deserialize(json)).Profile;

        Assert.True(restored.CaptionAppearance!.Italic);
        Assert.Equal(CaptionFontPreset.PTSerif, restored.CaptionAppearance!.FontPreset);
        Assert.Equal(0.1m, restored.CaptionAppearance.Placements[0].TopFraction);
        Assert.Equal(0.7m, restored.CaptionAppearance.Placements[1].TopFraction);
        Assert.Equal(profile.Fingerprint, restored.Fingerprint);
    }

    [Fact]
    public void CaptionPlacementIntervalsRejectGapsAndOverlaps()
    {
        foreach (decimal start in new[] {0.1m, 0.3m})
            Assert.Throws<ArgumentException>(() => new CaptionAppearance(CreateCaptions(), CaptionFontPreset.PTSerif,
                CaptionHighlightKind.None, "#FFFF00", 0m, 0.9m, true, italic: true,
                placements: [new(0m, 0.2m, 0.1m, 0.1m, 0.8m, 0.2m), new(start, 1m, 0.1m, 0.7m, 0.8m, 0.2m)]));
    }

    [Fact]
    public void V4CaptionAppearanceRoundTripsAndParticipatesInFingerprint()
    {
        StyleProfile source = StyleProfileFixture.CreateV3();
        CaptionAppearance appearance = new(CreateCaptions(), CaptionFontPreset.Montserrat,
            CaptionHighlightKind.ActiveWord, "#FFFF00", 0.001m, 0.9m, true);
        StyleProfile profile = new(source, StyleProfileRevisionId.New(), appearance);
        string json = JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var restored = Assert.IsType<StyleProfileContractResult.Accepted>(StyleProfileContractDispatcher.Deserialize(json)).Profile;

        Assert.Equal(4, restored.SchemaVersion);
        Assert.Equal(appearance, restored.CaptionAppearance);
        Assert.Equal(profile.Fingerprint, restored.Fingerprint);
        Assert.Equal(3, source.SchemaVersion);
        Assert.NotEqual(source.Fingerprint, profile.Fingerprint);
        Assert.NotEqual(profile.Fingerprint, new StyleProfile(source, profile.RevisionId,
            new CaptionAppearance(CreateCaptions(), CaptionFontPreset.Inter, CaptionHighlightKind.ActiveWord,
                "#FFFF00", 0.001m, 0.9m, true)).Fingerprint);
    }

    [Theory]
    [InlineData("fontPreset", "remote-font")]
    [InlineData("highlightRgb", "url(secret)")]
    [InlineData("css", "color:red")]
    public void V4RejectsUnsupportedCaptionAppearanceFields(string field, string value)
    {
        StyleProfile profile = new(StyleProfileFixture.CreateV3(), StyleProfileRevisionId.New(),
            new CaptionAppearance(CreateCaptions(), CaptionFontPreset.Inter, CaptionHighlightKind.None, "#FFFF00", 0m, 1m, true));
        JsonObject document = JsonNode.Parse(JsonSerializer.Serialize(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject();
        document["captionAppearance"]![field] = value;

        Assert.IsType<StyleProfileContractResult.Invalid>(StyleProfileContractDispatcher.Deserialize(document.ToJsonString()));
    }

    [Fact]
    public void V2RecipeHashIsStableAndChangesWithShotStructure()
    {
        EditingRecipe first = StyleProfileFixture.CreateRecipe([0m, 0.5m, 1m]);
        EditingRecipe same = StyleProfileFixture.CreateRecipe([0m, 0.5m, 1m]);
        EditingRecipe changed = StyleProfileFixture.CreateRecipe([0m, 0.375m, 1m]);

        Assert.Equal(first.RecipeHash, same.RecipeHash);
        Assert.NotEqual(first.RecipeHash, changed.RecipeHash);
    }

    [Fact]
    public void V1AndV2ProfilesRoundTripWithoutChangingSchemaVersion()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web);
        StyleProfile v1 = StyleProfileFixture.Create();
        StyleProfile v2 = StyleProfileFixture.CreateV2();
        string v1Json = JsonSerializer.Serialize(v1, options);

        StyleProfile? restoredV1 = JsonSerializer.Deserialize<StyleProfile>(v1Json, options);
        StyleProfile? restoredV2 = JsonSerializer.Deserialize<StyleProfile>(JsonSerializer.Serialize(v2, options), options);
        StyleProfileContractResult dispatchedV1 = StyleProfileContractDispatcher.Deserialize(v1Json);

        Assert.DoesNotContain("editingRecipe", v1Json, StringComparison.Ordinal);
        Assert.IsType<StyleProfileContractResult.Accepted>(dispatchedV1);
        Assert.Equal(1, restoredV1?.SchemaVersion);
        Assert.Null(restoredV1?.EditingRecipe);
        Assert.Equal(v1.Fingerprint, restoredV1?.Fingerprint);
        Assert.Equal(2, restoredV2?.SchemaVersion);
        Assert.Equal(v2.EditingRecipe?.RecipeHash, restoredV2?.EditingRecipe?.RecipeHash);
        Assert.Equal(v2.Fingerprint, restoredV2?.Fingerprint);
    }

    [Fact]
    public void ContractDispatcherReturnsTypedResultsForVersionAndHashValidation()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web);
        string validJson = JsonSerializer.Serialize(StyleProfileFixture.CreateV2(), options);
        JsonObject invalidHash = JsonNode.Parse(validJson)!.AsObject();
        invalidHash["editingRecipe"]!["recipeHash"] = new string('0', 64);
        JsonObject invalidV1Document = JsonNode.Parse(
            JsonSerializer.Serialize(StyleProfileFixture.Create(), options))!.AsObject();
        invalidV1Document["editingRecipe"] = null;

        StyleProfileContractResult accepted = StyleProfileContractDispatcher.Deserialize(validJson);
        StyleProfileContractResult unsupported = StyleProfileContractDispatcher.Deserialize("""{"schemaVersion":99}""");
        StyleProfileContractResult invalid = StyleProfileContractDispatcher.Deserialize(invalidHash.ToJsonString());
        StyleProfileContractResult invalidV1 = StyleProfileContractDispatcher.Deserialize(
            invalidV1Document.ToJsonString());

        Assert.Equal(2, Assert.IsType<StyleProfileContractResult.Accepted>(accepted).Profile.SchemaVersion);
        Assert.Equal(99, Assert.IsType<StyleProfileContractResult.UnsupportedVersion>(unsupported).Version);
        Assert.Equal(
            "style_profile.recipe_hash_mismatch",
            Assert.IsType<StyleProfileContractResult.Invalid>(invalid).Code);
        Assert.Equal(
            "style_profile.contract_invalid",
            Assert.IsType<StyleProfileContractResult.Invalid>(invalidV1).Code);
    }

    [Fact]
    public void ContractDispatcherRejectsMissingRequiredRecipeProperties()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web);
        JsonObject document = JsonNode.Parse(
            JsonSerializer.Serialize(StyleProfileFixture.CreateV2(), options))!.AsObject();
        document["editingRecipe"]!["effects"] = new JsonArray(new JsonObject());

        StyleProfileContractResult result = StyleProfileContractDispatcher.Deserialize(document.ToJsonString());

        Assert.Equal(
            "style_profile.contract_invalid",
            Assert.IsType<StyleProfileContractResult.Invalid>(result).Code);
    }

    [Fact]
    public void V2RecipeRejectsInvalidStructureColorsAndFractions()
    {
        Assert.Throws<ArgumentException>(() => EditingRecipe.Create(
            [new RecipeShot(0m, 0.4m), new RecipeShot(0.5m, 1m)],
            [new RecipeTransition(1, RecipeTransitionKind.Cut, 1)],
            CreateCaptions(),
            new PaletteRecipe("#000000", "#FFFFFF", "#FF0000"),
            new HookRecipe(HookTreatment.ProductReveal, 30),
            [],
            [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]));
        Assert.Throws<ArgumentException>(() => EditingRecipe.Create(
            [new RecipeShot(0m, 0.5m), new RecipeShot(0.5m, 1m)],
            [],
            CreateCaptions(),
            new PaletteRecipe("#000000", "#FFFFFF", "#FF0000"),
            new HookRecipe(HookTreatment.ProductReveal, 30),
            [],
            [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptionRecipe(
            0.8m, 0.7m, 0.3m, 0.2m, 0.04m, CaptionWeight.Bold,
            "#FFFFFF", "#000000", 0.7m, CaptionBorder.None,
            CaptionCasing.AsSpoken, CaptionAnimationKind.None, 2));
        Assert.Throws<ArgumentException>(() => new PaletteRecipe("#000000", "#ffffff", "#FF0000"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecipeEffect(RecipeEffectKind.Overlay, 1.01m));
    }

    [Fact]
    public void V2FixturesHaveExpectedSemanticHashResults()
    {
        string fixtures = Path.Combine(FindRepositoryRoot(), "contracts", "fixtures");

        StyleProfileContractResult valid = StyleProfileContractDispatcher.Deserialize(
            File.ReadAllText(Path.Combine(fixtures, "style-profile.v2.valid.json")));
        StyleProfileContractResult invalid = StyleProfileContractDispatcher.Deserialize(
            File.ReadAllText(Path.Combine(fixtures, "style-profile.v2.invalid-recipe-hash.json")));

        Assert.IsType<StyleProfileContractResult.Accepted>(valid);
        Assert.Equal(
            "style_profile.recipe_hash_mismatch",
            Assert.IsType<StyleProfileContractResult.Invalid>(invalid).Code);
    }

    [Fact]
    public void V3FixtureWrapsOnlyApprovedMimicMeasurements()
    {
        string fixtures = Path.Combine(FindRepositoryRoot(), "contracts", "fixtures");

        StyleProfileContractResult valid = StyleProfileContractDispatcher.Deserialize(
            File.ReadAllText(Path.Combine(fixtures, "style-profile.v3.valid.json")));
        StyleProfileContractResult invalid = StyleProfileContractDispatcher.Deserialize(
            File.ReadAllText(Path.Combine(fixtures, "style-profile.v3.invalid-exact-motion.json")));

        Assert.True(
            valid is StyleProfileContractResult.Accepted,
            (valid as StyleProfileContractResult.Invalid)?.Message);
        StyleProfile profile = ((StyleProfileContractResult.Accepted)valid).Profile;
        Assert.Equal(3, profile.SchemaVersion);
        Assert.Equal(3, profile.ReferenceAnalysis?.Shots.Length);
        Assert.Equal(ReferenceCaptionAvailabilityStatus.Unavailable, profile.ReferenceAnalysis?.Captions.Status);
        Assert.Equal(
            "style_profile.contract_invalid",
            Assert.IsType<StyleProfileContractResult.Invalid>(invalid).Code);
    }

    [Theory]
    [InlineData("captions")]
    [InlineData("transition")]
    public void V3RejectsMeasurementsExcludedByWindowsSpike(string mutation)
    {
        string path = Path.Combine(
            FindRepositoryRoot(), "contracts", "fixtures", "style-profile.v3.valid.json");
        JsonObject document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        if (mutation == "captions")
            document["captions"]!["layout"] = new JsonObject { ["value"] = "FullFrame", ["confidenceFraction"] = 1 };
        else
            document["transitions"]!["dominantKind"]!["value"] = "Dissolve";

        StyleProfileContractResult result = StyleProfileContractDispatcher.Deserialize(document.ToJsonString());

        StyleProfileContractResult.Invalid invalid = Assert.IsType<StyleProfileContractResult.Invalid>(result);
        Assert.Equal("style_profile.contract_invalid", invalid.Code);
        Assert.Contains("Style Profile V3", invalid.Message, StringComparison.Ordinal);
    }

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

    private static CaptionRecipe CreateCaptions() => new(
        0.1m,
        0.7m,
        0.8m,
        0.2m,
        0.04m,
        CaptionWeight.Bold,
        "#FFFFFF",
        "#000000",
        0.7m,
        CaptionBorder.None,
        CaptionCasing.AsSpoken,
        CaptionAnimationKind.None,
        2);

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "contracts")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
