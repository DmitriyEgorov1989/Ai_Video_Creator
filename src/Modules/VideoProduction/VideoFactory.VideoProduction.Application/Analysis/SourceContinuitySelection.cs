using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Application.Analysis;

internal static class SourceContinuitySelection
{
    internal static IReadOnlyList<MasterRange> Build(long duration, IReadOnlyList<SpeechSegment> speech,
        IReadOnlyList<MasterRange> scenes, IReadOnlyList<MasterRange>? staticIntervals, IReadOnlyList<MasterRange> pauses)
    {
        long[] boundaries = new[] { 0L, duration }
            .Concat(speech.SelectMany(item => new[] { item.Interval.StartMicroseconds, item.Interval.EndMicroseconds }))
            .Concat(scenes.SelectMany(item => new[] { item.StartMicroseconds, item.EndMicroseconds }))
            .Where(time => time >= 0 && time <= duration)
            .Where(time => !speech.Any(item => item.Interval.StartMicroseconds < time && time < item.Interval.EndMicroseconds))
            .Distinct().Order().ToArray();
        List<MasterRange> removed = [];
        if (staticIntervals is not null)
        {
            var quietStatic = Merge(staticIntervals.SelectMany(still => pauses.Select(pause =>
                (Start: Math.Max(still.StartMicroseconds, pause.StartMicroseconds), End: Math.Min(duration, Math.Min(still.EndMicroseconds, pause.EndMicroseconds)))))
                .Where(range => range.End > range.Start).Select(range => new MasterRange(range.Start, range.End)));
            var protectedSpeech = Merge(speech.Select(item => new MasterRange(
                Math.Max(0, item.Interval.StartMicroseconds - 200_000), Math.Min(duration, item.Interval.EndMicroseconds + 200_000))));
            foreach (MasterRange interval in quietStatic)
                foreach (MasterRange idle in Subtract(interval, protectedSpeech))
                    if (idle.DurationMicroseconds > 4_000_000)
                        removed.Add(new MasterRange(idle.StartMicroseconds + 4_000_000, idle.EndMicroseconds));
        }
        return boundaries.Zip(boundaries.Skip(1), (start, end) => new MasterRange(start, end))
            .SelectMany(interval => Subtract(interval, removed)).ToArray();
    }

    private static IReadOnlyList<MasterRange> Merge(IEnumerable<MasterRange> ranges)
    {
        List<MasterRange> result = [];
        foreach (MasterRange range in ranges.OrderBy(item => item.StartMicroseconds))
        {
            if (result.Count > 0 && range.StartMicroseconds <= result[^1].EndMicroseconds)
                result[^1] = new MasterRange(result[^1].StartMicroseconds, Math.Max(range.EndMicroseconds, result[^1].EndMicroseconds));
            else result.Add(range);
        }
        return result;
    }

    private static IEnumerable<MasterRange> Subtract(MasterRange interval, IReadOnlyList<MasterRange> removed)
    {
        long start = interval.StartMicroseconds;
        foreach (MasterRange cut in removed)
        {
            if (cut.EndMicroseconds <= start || cut.StartMicroseconds >= interval.EndMicroseconds) continue;
            if (cut.StartMicroseconds > start) yield return new MasterRange(start, cut.StartMicroseconds);
            start = Math.Max(start, cut.EndMicroseconds);
            if (start >= interval.EndMicroseconds) yield break;
        }
        if (start < interval.EndMicroseconds) yield return new MasterRange(start, interval.EndMicroseconds);
    }
}
