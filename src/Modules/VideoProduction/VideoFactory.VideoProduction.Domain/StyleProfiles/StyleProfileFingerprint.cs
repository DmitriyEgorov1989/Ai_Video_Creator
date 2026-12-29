using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

internal static class StyleProfileFingerprint
{
    public static string Compute(StyleProfile profile)
    {
        using MemoryStream payload = new();
        using (Utf8JsonWriter writer = new(payload))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", profile.SchemaVersion);
            WritePacing(writer, profile.Pacing);
            WriteSpeech(writer, profile.Speech);
            WriteVisual(writer, profile.Visual);
            WriteCategorySection(writer, "captions", "layout", profile.Captions.Layout);
            WriteCategorySection(writer, "transitions", "dominantKind", profile.Transitions.DominantKind);
            writer.WritePropertyName("audio");
            writer.WriteStartObject();
            WriteMetric(writer, "targetLoudnessLufs", profile.Audio.TargetLoudnessLufs);
            WriteMetric(writer, "maximumTruePeakDbtp", profile.Audio.MaximumTruePeakDbtp);
            writer.WriteEndObject();
            writer.WritePropertyName("provenance");
            writer.WriteStartArray();
            foreach (StyleProfileProvenance item in profile.Provenance
                         .OrderBy(item => item.AnalyzerId, StringComparer.Ordinal)
                         .ThenBy(item => item.AnalyzerVersion, StringComparer.Ordinal)
                         .ThenBy(item => item.ReferenceSha256, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("analyzerId", item.AnalyzerId);
                writer.WriteString("analyzerVersion", item.AnalyzerVersion);
                writer.WriteString("referenceSha256", item.ReferenceSha256);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (profile.EditingRecipe is not null)
                writer.WriteString("editingRecipeHash", profile.EditingRecipe.RecipeHash);
            if (profile.ReferenceAnalysis is not null)
                WriteReferenceAnalysis(writer, profile.ReferenceAnalysis);
            if (profile.CaptionAppearance is not null)
                WriteCaptionAppearance(writer, profile.CaptionAppearance);
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(payload.ToArray()));
    }

    private static void WriteReferenceAnalysis(Utf8JsonWriter writer, ReferenceStyleAnalysis analysis)
    {
        writer.WritePropertyName("referenceAnalysis");
        writer.WriteStartObject();
        writer.WritePropertyName("metadata");
        writer.WriteStartObject();
        writer.WriteNumber("durationMilliseconds", analysis.Metadata.DurationMilliseconds);
        writer.WriteNumber("width", analysis.Metadata.Width);
        writer.WriteNumber("height", analysis.Metadata.Height);
        writer.WritePropertyName("frameRate");
        writer.WriteStartObject();
        writer.WriteNumber("numerator", analysis.Metadata.FrameRate.Numerator);
        writer.WriteNumber("denominator", analysis.Metadata.FrameRate.Denominator);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WritePropertyName("shots");
        writer.WriteStartArray();
        foreach (ReferenceStyleShot shot in analysis.Shots)
        {
            writer.WriteStartObject();
            WriteDecimal(writer, "startFraction", shot.StartFraction);
            WriteDecimal(writer, "endFraction", shot.EndFraction);
            writer.WriteString("motion", shot.Motion.ToString());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        WriteMetric(writer, "beatsPerMinute", analysis.BeatsPerMinute);
        writer.WritePropertyName("captions");
        writer.WriteStartObject();
        writer.WriteString("status", analysis.Captions.Status.ToString());
        writer.WriteString("reason", analysis.Captions.Reason.ToString());
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteCaptionAppearance(Utf8JsonWriter writer, CaptionAppearance appearance)
    {
        CaptionRecipe recipe = appearance.Recipe;
        writer.WritePropertyName("captionAppearance");
        writer.WriteStartObject();
        WriteDecimal(writer, "left", recipe.LeftFraction);
        WriteDecimal(writer, "top", recipe.TopFraction);
        WriteDecimal(writer, "width", recipe.WidthFraction);
        WriteDecimal(writer, "height", recipe.HeightFraction);
        WriteDecimal(writer, "fontSize", recipe.FontSizeHeightFraction);
        writer.WriteString("weight", recipe.Weight.ToString());
        writer.WriteString("foreground", recipe.ForegroundRgb);
        writer.WriteString("background", recipe.BackgroundRgb);
        WriteDecimal(writer, "backgroundOpacity", recipe.BackgroundOpacityFraction);
        writer.WriteString("border", recipe.Border.ToString());
        writer.WriteString("casing", recipe.Casing.ToString());
        writer.WriteString("animation", recipe.Animation.ToString());
        writer.WriteNumber("maximumLines", recipe.MaximumLines);
        writer.WriteString("fontPreset", appearance.FontPreset.ToString());
        writer.WriteString("highlight", appearance.Highlight.ToString());
        writer.WriteString("highlightRgb", appearance.HighlightRgb);
        WriteDecimal(writer, "borderWidth", appearance.BorderWidthHeightFraction);
        WriteDecimal(writer, "confidence", appearance.ConfidenceFraction);
        writer.WriteBoolean("fontIsApproximate", appearance.FontIsApproximate);
        if (appearance.OwnerApproval is { } approval)
        {
            writer.WriteStartObject("ownerApproval");
            writer.WriteString("previewSha256", approval.PreviewSha256);
            writer.WriteString("approvedAt", approval.ApprovedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        if (appearance.Italic) writer.WriteBoolean("italic", true);
        if (!appearance.Placements.IsDefaultOrEmpty)
        {
            writer.WriteStartArray("placements");
            foreach (CaptionPlacementInterval placement in appearance.Placements)
            {
                writer.WriteStartObject();
                WriteDecimal(writer, "start", placement.StartFraction); WriteDecimal(writer, "end", placement.EndFraction);
                WriteDecimal(writer, "left", placement.LeftFraction); WriteDecimal(writer, "top", placement.TopFraction);
                WriteDecimal(writer, "width", placement.WidthFraction); WriteDecimal(writer, "height", placement.HeightFraction);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void WritePacing(Utf8JsonWriter writer, PacingStyleProfile pacing)
    {
        writer.WritePropertyName("pacing");
        writer.WriteStartObject();
        WriteMetric(writer, "durationMilliseconds", pacing.DurationMilliseconds);
        WriteMetric(writer, "shotCount", pacing.ShotCount);
        WriteMetric(writer, "cutsPerMinute", pacing.CutsPerMinute);
        WriteMetric(writer, "medianShotDurationMilliseconds", pacing.MedianShotDurationMilliseconds);
        WriteMetric(writer, "shotDurationP25Milliseconds", pacing.ShotDurationP25Milliseconds);
        WriteMetric(writer, "shotDurationP75Milliseconds", pacing.ShotDurationP75Milliseconds);
        WriteMetric(writer, "openingShotDurationMilliseconds", pacing.OpeningShotDurationMilliseconds);
        writer.WriteEndObject();
    }

    private static void WriteSpeech(Utf8JsonWriter writer, SpeechStyleProfile speech)
    {
        writer.WritePropertyName("speech");
        writer.WriteStartObject();
        WriteMetric(writer, "speechRatioFraction", speech.SpeechRatioFraction);
        WriteMetric(writer, "medianPauseDurationMilliseconds", speech.MedianPauseDurationMilliseconds);
        WriteMetric(writer, "wordsPerMinute", speech.WordsPerMinute);
        writer.WriteEndObject();
    }

    private static void WriteVisual(Utf8JsonWriter writer, VisualStyleProfile visual)
    {
        writer.WritePropertyName("visual");
        writer.WriteStartObject();
        WriteCategory(writer, "motion", visual.Motion);
        WriteCategory(writer, "exposure", visual.Exposure);
        WriteCategory(writer, "palette", visual.Palette);
        WriteCategory(writer, "hook", visual.Hook);
        writer.WriteEndObject();
    }

    private static void WriteCategorySection<TCategory>(
        Utf8JsonWriter writer,
        string sectionName,
        string propertyName,
        StyleCategory<TCategory> category)
        where TCategory : struct, Enum
    {
        writer.WritePropertyName(sectionName);
        writer.WriteStartObject();
        WriteCategory(writer, propertyName, category);
        writer.WriteEndObject();
    }

    private static void WriteMetric(Utf8JsonWriter writer, string propertyName, StyleMetric metric)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartObject();
        writer.WriteString("status", metric.Status.ToString());
        if (metric.Value is decimal value) WriteDecimal(writer, "value", value);
        else writer.WriteNull("value");
        WriteDecimal(writer, "confidenceFraction", metric.ConfidenceFraction);
        writer.WriteEndObject();
    }

    private static void WriteCategory<TCategory>(
        Utf8JsonWriter writer,
        string propertyName,
        StyleCategory<TCategory> category)
        where TCategory : struct, Enum
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartObject();
        writer.WriteString("value", category.Value.ToString());
        WriteDecimal(writer, "confidenceFraction", category.ConfidenceFraction);
        writer.WriteEndObject();
    }

    private static void WriteDecimal(Utf8JsonWriter writer, string propertyName, decimal value)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteRawValue(value.ToString("G29", CultureInfo.InvariantCulture));
    }
}
