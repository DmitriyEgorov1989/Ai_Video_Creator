using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoFactory.VideoProduction.Infrastructure.Analysis;

internal static class SpatialSharpness
{
    private static readonly Regex Blur = new(@"blur mean:\s*(?<value>[0-9]+(?:\.[0-9]+)?)", RegexOptions.CultureInvariant);

    internal static decimal? Read(string diagnostics)
    {
        Match match = Blur.Match(diagnostics);
        return match.Success && decimal.TryParse(match.Groups["value"].Value, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal value)
            ? decimal.Round(1m / (1m + value), 6, MidpointRounding.AwayFromZero) : null;
    }
}
