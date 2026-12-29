using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Domain.Validation;

public static class AnalysisValidator
{
    /// <summary>Проверяет агрегированный Analysis V3 и source-scoped ссылки.</summary>
    public static ImmutableArray<ValidationIssue> Validate(
        MultiSourceAnalysisResult analysis,
        IReadOnlyDictionary<ArtifactId, MediaAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(assets);
        List<ValidationIssue> issues = [];
        if (analysis.SchemaVersion != 3)
            Add(issues, "analysis.schema_version", "schemaVersion", "Analysis schema version 3 is required.");
        if (analysis.RevisionId.IsEmpty)
            Add(issues, "analysis.revision_empty", "revisionId", "Revision ID is required.");
        if (analysis.Sources.IsDefaultOrEmpty)
        {
            Add(issues, "analysis.sources_empty", "sources", "At least one analysis source is required.");
            return [.. issues];
        }
        if (analysis.AllowedSegments.IsDefault)
            Add(issues, "analysis.segments_uninitialized", "allowedSegments", "Allowed segments must be initialized.");

        HashSet<(ArtifactId Original, ArtifactId Master)> pairs = [];
        HashSet<SegmentId> segmentIds = [];
        for (int index = 0; index < analysis.Sources.Length; index++)
        {
            AnalysisSource source = analysis.Sources[index];
            if (!pairs.Add((source.OriginalAssetId, source.MasterAssetId)))
                Add(issues, "analysis.source_duplicate", $"sources[{index}]", "Original/Master source pairs must be unique.");

            ImmutableArray<AllowedSegment> sourceSegments = analysis.AllowedSegments.IsDefault
                ? []
                : [.. analysis.AllowedSegments.Where(segment =>
                    segment.Mapping.OriginalAssetId == source.OriginalAssetId
                    && segment.Mapping.MasterAssetId == source.MasterAssetId)];
            AnalysisResult compatible = new(
                2,
                analysis.RevisionId,
                source.OriginalAssetId,
                source.MasterAssetId,
                source.Speech,
                source.Pauses,
                source.Scenes,
                sourceSegments)
            {
                Features = source.Features
            };
            foreach (ValidationIssue issue in Validate(compatible, assets))
                issues.Add(issue with { Path = $"sources[{index}].{issue.Path}" });
        }

        if (!analysis.AllowedSegments.IsDefault)
        {
            for (int index = 0; index < analysis.AllowedSegments.Length; index++)
            {
                AllowedSegment segment = analysis.AllowedSegments[index];
                if (!segmentIds.Add(segment.Id))
                    Add(issues, "analysis.segment_id_duplicate", $"allowedSegments[{index}].id", "Segment IDs must be globally unique.");
                if (!pairs.Contains((segment.Mapping.OriginalAssetId, segment.Mapping.MasterAssetId)))
                    Add(issues, "analysis.source_mapping_invalid", $"allowedSegments[{index}].mapping", "Mapping must use one declared Original/Master source pair.");
            }
        }

        return [.. issues];
    }

    public static ImmutableArray<ValidationIssue> Validate(
        AnalysisResult analysis,
        IReadOnlyDictionary<ArtifactId, MediaAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(assets);

        List<ValidationIssue> issues = [];
        if (analysis.SchemaVersion is not 1 and not 2 and not 4)
        {
            Add(issues, "analysis.schema_version", "schemaVersion", "Single-source analysis schema version 1, 2 or 4 is supported.");
        }

        if (analysis.RevisionId.IsEmpty) Add(issues, "analysis.revision_empty", "revisionId", "Revision ID is required.");
        MediaAsset? original = GetAsset(analysis.OriginalAssetId, "originalAssetId", assets, issues);
        MediaAsset? master = GetAsset(analysis.MasterAssetId, "masterAssetId", assets, issues);
        CheckVideoAsset(original, "originalAssetId", issues);
        CheckVideoAsset(master, "masterAssetId", issues);

        ValidateCollections(analysis, issues);
        ValidateMasterRanges(analysis, master, issues);
        ValidateSegments(analysis, original, master, issues);
        ValidateFeatures(analysis, issues);

        return [.. issues];
    }

    private static MediaAsset? GetAsset(
        ArtifactId id,
        string path,
        IReadOnlyDictionary<ArtifactId, MediaAsset> assets,
        List<ValidationIssue> issues)
    {
        if (id.IsEmpty)
        {
            Add(issues, "asset.id_empty", path, "Artifact ID is required.");
            return null;
        }

        if (!assets.TryGetValue(id, out MediaAsset? asset))
        {
            Add(issues, "asset.unknown", path, "The analysis refers to an unknown asset.");
        }
        else if (asset.Id != id)
        {
            Add(issues, "asset.catalog_id_mismatch", path, "Asset catalog key does not match the asset ID.");
        }

        return asset;
    }

    private static void CheckVideoAsset(
        MediaAsset? asset,
        string path,
        List<ValidationIssue> issues)
    {
        if (asset is not null && asset.Metadata.VideoStreams.Length == 0)
        {
            Add(issues, "asset.video_stream_missing", path, "Analysis source asset must contain a video stream.");
        }
    }

    private static void ValidateCollections(AnalysisResult analysis, List<ValidationIssue> issues)
    {
        if (analysis.Speech.IsDefault) Add(issues, "analysis.speech_uninitialized", "speech", "Speech collection must be initialized.");
        if (analysis.Pauses.IsDefault) Add(issues, "analysis.pauses_uninitialized", "pauses", "Pauses collection must be initialized.");
        if (analysis.Scenes.IsDefault) Add(issues, "analysis.scenes_uninitialized", "scenes", "Scenes collection must be initialized.");
        if (analysis.AllowedSegments.IsDefault) Add(issues, "analysis.segments_uninitialized", "allowedSegments", "Allowed segments must be initialized.");
    }

    private static void ValidateMasterRanges(
        AnalysisResult analysis,
        MediaAsset? master,
        List<ValidationIssue> issues)
    {
        if (master is null) return;

        if (analysis.StaticIntervals is { } intervals)
        {
            long previousEnd = 0;
            if (analysis.SchemaVersion != 4 || intervals.IsDefault)
                Add(issues, "analysis.static_intervals_invalid", "staticIntervals", "Static measurements require V4 and an initialized collection.");
            else foreach (MasterRange interval in intervals)
            {
                if (interval.StartMicroseconds < previousEnd || interval.EndMicroseconds > master.Metadata.DurationMicroseconds)
                    Add(issues, "analysis.static_intervals_invalid", "staticIntervals", "Static measurements must be ordered, non-overlapping and inside the master.");
                previousEnd = interval.EndMicroseconds;
            }
        }

        if (!analysis.Speech.IsDefault)
        {
            for (int index = 0; index < analysis.Speech.Length; index++)
            {
                SpeechSegment speech = analysis.Speech[index];
                CheckMasterBounds(speech.Interval, master, $"speech[{index}].interval", issues);
                if (string.IsNullOrWhiteSpace(speech.Text))
                {
                    Add(issues, "analysis.speech_text_empty", $"speech[{index}].text", "Speech text cannot be empty.");
                }

                if (speech.Words.IsDefault)
                {
                    Add(issues, "analysis.words_uninitialized", $"speech[{index}].words", "Words collection must be initialized.");
                    continue;
                }

                long previousWordEnd = speech.Interval.StartMicroseconds;
                for (int wordIndex = 0; wordIndex < speech.Words.Length; wordIndex++)
                {
                    WordTiming word = speech.Words[wordIndex];
                    string wordPath = $"speech[{index}].words[{wordIndex}]";
                    if (string.IsNullOrWhiteSpace(word.Text))
                        Add(issues, "analysis.word_text_empty", $"{wordPath}.text", "Word text cannot be empty.");
                    if (word.Interval.DurationMicroseconds <= 0 || !speech.Interval.Contains(word.Interval))
                    {
                        Add(issues, "analysis.word_outside_speech", $"{wordPath}.interval", "Word must be a positive interval inside its speech segment.");
                    }
                    if (word.Interval.StartMicroseconds < previousWordEnd)
                        Add(issues, "analysis.words_not_ordered", $"{wordPath}.interval", "Words must be ordered and non-overlapping.");
                    previousWordEnd = Math.Max(previousWordEnd, word.Interval.EndMicroseconds);
                }
            }
        }

        if (!analysis.Pauses.IsDefault)
        {
            for (int index = 0; index < analysis.Pauses.Length; index++)
                CheckMasterBounds(analysis.Pauses[index], master, $"pauses[{index}]", issues);
        }

        if (!analysis.Scenes.IsDefault)
        {
            for (int index = 0; index < analysis.Scenes.Length; index++)
                CheckMasterBounds(analysis.Scenes[index].Interval, master, $"scenes[{index}].interval", issues);
        }
    }

    private static void ValidateSegments(
        AnalysisResult analysis,
        MediaAsset? original,
        MediaAsset? master,
        List<ValidationIssue> issues)
    {
        if (analysis.AllowedSegments.IsDefault) return;

        HashSet<SegmentId> ids = [];
        for (int index = 0; index < analysis.AllowedSegments.Length; index++)
        {
            AllowedSegment segment = analysis.AllowedSegments[index];
            string path = $"allowedSegments[{index}]";
            if (segment.Id.IsEmpty) Add(issues, "analysis.segment_id_empty", $"{path}.id", "Segment ID is required.");
            else if (!ids.Add(segment.Id)) Add(issues, "analysis.segment_id_duplicate", $"{path}.id", "Segment IDs must be unique.");

            if (segment.Mapping.OriginalAssetId != analysis.OriginalAssetId)
                Add(issues, "analysis.original_asset_mismatch", $"{path}.mapping.originalAssetId", "Mapping must use the analysis original asset.");
            if (segment.Mapping.MasterAssetId != analysis.MasterAssetId)
                Add(issues, "analysis.master_asset_mismatch", $"{path}.mapping.masterAssetId", "Mapping must use the analysis master asset.");
            if (segment.Mapping.Original.DurationMicroseconds != segment.Mapping.Master.DurationMicroseconds)
                Add(issues, "timeline.mapping_duration_mismatch", $"{path}.mapping", "Original and master intervals must have equal duration when no time transformation is defined.");

            if (original is not null && !IsInside(segment.Mapping.Original, original.Metadata.DurationMicroseconds))
                Add(issues, "timeline.original_out_of_bounds", $"{path}.mapping.original", "Original interval exceeds asset duration.");
            if (master is not null)
                CheckMasterBounds(segment.Mapping.Master, master, $"{path}.mapping.master", issues);

            if (analysis.SchemaVersion >= 2)
            {
                if (segment.Features.TechnicalIssues.IsDefault)
                    Add(issues, "analysis.features_uninitialized", $"{path}.features", "Feature issues collection must be initialized.");
                if (segment.Confidence is < 0m or > 1m)
                    Add(issues, "analysis.confidence_out_of_range", $"{path}.confidence", "Confidence must be between 0 and 1.");
                if (segment.SpeechSegmentIds.IsDefault)
                    Add(issues, "analysis.speech_links_uninitialized", $"{path}.speechSegmentIds", "Speech links collection must be initialized.");
                if (segment.SceneIndexes.IsDefault)
                    Add(issues, "analysis.scene_links_uninitialized", $"{path}.sceneIndexes", "Scene links collection must be initialized.");
                foreach (int sceneIndex in segment.SceneIndexes)
                {
                    if (sceneIndex < 0 || sceneIndex >= analysis.Scenes.Length)
                        Add(issues, "analysis.scene_link_invalid", $"{path}.sceneIndexes", "Scene link must refer to an existing scene.");
                }

                HashSet<SegmentId> speechIds = analysis.Speech
                    .Where(item => item.SegmentId is not null)
                    .Select(item => item.SegmentId!.Value)
                    .ToHashSet();
                foreach (SegmentId speechId in segment.SpeechSegmentIds)
                {
                    if (!speechIds.Contains(speechId))
                        Add(issues, "analysis.speech_link_invalid", $"{path}.speechSegmentIds", "Speech link must refer to an existing speech segment.");
                }
            }
        }
    }

    private static void ValidateFeatures(AnalysisResult analysis, List<ValidationIssue> issues)
    {
        if (analysis.Features.SchemaVersion != 1)
        {
            Add(issues, "analysis.features_schema_version", "features.schemaVersion", "Only feature schema version 1 is supported.");
        }

        HashSet<SegmentId> knownSegments = analysis.AllowedSegments
            .Select(segment => segment.Id)
            .ToHashSet();
        HashSet<SegmentId> featureSegments = [];
        for (int index = 0; index < analysis.Features.Segments.Length; index++)
        {
            SegmentAnalysisFeatures feature = analysis.Features.Segments[index];
            string path = $"features.segments[{index}]";
            if (!knownSegments.Contains(feature.SegmentId))
                Add(issues, "analysis.feature_segment_unknown", $"{path}.segmentId", "Feature refers to an unknown segment.");
            if (!featureSegments.Add(feature.SegmentId))
                Add(issues, "analysis.feature_segment_duplicate", $"{path}.segmentId", "Feature segments must be unique.");
            CheckScore(feature.SemanticRelevance, $"{path}.semanticRelevance", issues);
            CheckScore(feature.Sharpness, $"{path}.sharpness", issues);
            CheckScore(feature.Composition, $"{path}.composition", issues);
            CheckScore(feature.Motion, $"{path}.motion", issues);
            CheckScore(feature.AudioEnergy, $"{path}.audioEnergy", issues);
            CheckScore(feature.Confidence, $"{path}.confidence", issues);
        }
    }

    private static void CheckScore(decimal value, string path, List<ValidationIssue> issues)
    {
        if (value < 0m || value > 1m)
            Add(issues, "analysis.feature_score_invalid", path, "Feature score must be between 0 and 1.");
    }

    private static void CheckMasterBounds(
        MasterRange range,
        MediaAsset master,
        string path,
        List<ValidationIssue> issues)
    {
        if (range.DurationMicroseconds <= 0 || range.EndMicroseconds > master.Metadata.DurationMicroseconds)
            Add(issues, "timeline.master_out_of_bounds", path, "Master interval exceeds asset duration.");
    }

    private static bool IsInside(OriginalRange range, long durationMicroseconds) =>
        range.DurationMicroseconds > 0 && range.EndMicroseconds <= durationMicroseconds;

    private static void Add(List<ValidationIssue> issues, string code, string path, string message) =>
        issues.Add(new ValidationIssue(code, path, message));
}
