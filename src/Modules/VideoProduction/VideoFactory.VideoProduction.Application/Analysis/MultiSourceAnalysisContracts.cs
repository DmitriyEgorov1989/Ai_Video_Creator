using VideoFactory.VideoProduction.Domain.Analysis;

namespace VideoFactory.VideoProduction.Application.Analysis;

/// <summary>Преобразует одноисходниковые Analysis V1/V2/V4 в единое представление источников.</summary>
public static class AnalysisContractAdapter
{
    /// <summary>Адаптирует результат в агрегат ровно с одним источником; измерения V4 сохраняются в памяти для контроля качества.</summary>
    /// <param name="analysis">Analysis V1/V2/V4; не может быть <see langword="null"/>.</param>
    /// <returns>Source-scoped представление, сохраняющее ревизию, таймлайны, признаки и сегменты исходного результата.</returns>
    public static MultiSourceAnalysisResult ToMultiSource(AnalysisResult analysis)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        return new MultiSourceAnalysisResult(
            3,
            analysis.RevisionId,
            [new AnalysisSource(
                analysis.OriginalAssetId,
                analysis.MasterAssetId,
                analysis.Speech,
                analysis.Pauses,
                analysis.Scenes,
                analysis.Features) { StaticIntervals = analysis.SchemaVersion == 4 ? analysis.StaticIntervals : null }],
            analysis.AllowedSegments);
    }
}
