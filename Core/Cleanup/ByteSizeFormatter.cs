using Rootout.Core.Localization;

namespace Rootout.Core.Cleanup;

public static class ByteSizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes, string? language = null)
    {
        if (bytes <= 0)
        {
            return LocalizationService.Get("Format.Clean", language);
        }

        var culture = LocalizationService.GetCulture(language);
        double value = bytes;
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < Units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        if (unitIndex == 0)
        {
            return $"{bytes.ToString(culture)} {Units[0]}";
        }

        var rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        var formatted = rounded % 1 == 0
            ? ((long)rounded).ToString(culture)
            : rounded.ToString("0.0", culture);

        return $"{formatted} {Units[unitIndex]}";
    }
}
