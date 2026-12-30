using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Application.Analysis;

/// <summary>Выбирает ограниченные позиции кадров; время задаётся в микросекундах master.</summary>
public sealed class FrameSamplingPolicy
{
    /// <summary>Создаёт выборку по всей длительности; scenes и salient не допускают null, пустые коллекции разрешены.</summary>
    /// <param name="durationMicroseconds">Длительность master в микросекундах; неположительное значение даёт пустую выборку.</param>
    /// <param name="scenes">Измеренные сцены; пустые диапазоны и диапазоны за пределами master игнорируются.</param>
    /// <param name="salient">Измеренные интересные моменты в микросекундах master; повторы и позиции вне master игнорируются.</param>
    /// <param name="maximumFrames">Верхний предел числа позиций; неположительное значение даёт пустую выборку.</param>
    /// <returns>Отсортированные уникальные позиции. Начало и конец имеют приоритет; часть бюджета зарезервирована для покрытия длительности.</returns>
    public IReadOnlyList<long> Select(long durationMicroseconds, IReadOnlyList<MasterRange> scenes,
        IReadOnlyList<long> salient, int maximumFrames)
    {
        if (durationMicroseconds <= 0 || maximumFrames <= 0)
            return [];

        // Отступ от конца уменьшает риск seek за последним декодируемым кадром.
        var last = Math.Max(0, durationMicroseconds - 100_000);
        var selected = new SortedSet<long> { 0 };
        if (maximumFrames > 1)
            selected.Add(last);

        // Половина оставшихся позиций резервируется под покрытие всей длительности.
        var candidateLimit = selected.Count + (maximumFrames - selected.Count + 1) / 2;
        foreach (var time in salient.Where(time => time >= 0 && time < durationMicroseconds).Distinct().Order())
        {
            if (selected.Count >= candidateLimit)
                break;
            selected.Add(time);
        }

        foreach (var scene in scenes.OrderBy(scene => scene.StartMicroseconds))
        {
            if (selected.Count >= candidateLimit)
                break;
            if (scene.DurationMicroseconds > 0 && scene.EndMicroseconds <= durationMicroseconds
                && !selected.Any(time => time >= scene.StartMicroseconds && time < scene.EndMicroseconds))
                selected.Add(scene.StartMicroseconds + scene.DurationMicroseconds / 2);
        }

        while (selected.Count < maximumFrames)
        {
            var positions = selected.ToArray();
            long widestGap = 0;
            long midpoint = 0;
            for (var index = 1; index < positions.Length; index++)
            {
                var gap = positions[index] - positions[index - 1];
                if (gap > widestGap)
                {
                    widestGap = gap;
                    midpoint = positions[index - 1] + gap / 2;
                }
            }
            if (widestGap <= 1)
                break;
            selected.Add(midpoint);
        }

        return selected.ToArray();
    }
}
