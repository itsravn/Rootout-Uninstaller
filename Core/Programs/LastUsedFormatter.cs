using Rootout.Core.Localization;

namespace Rootout.Core.Programs;

public static class LastUsedFormatter
{
    public const string UnknownText = "Bilinmiyor";

    public static string Format(DateTime? lastUsedUtc, DateTime? referenceUtc = null, string? language = null)
    {
        if (!lastUsedUtc.HasValue)
        {
            return LocalizationService.Get("Format.Unknown", language);
        }

        var now = (referenceUtc ?? DateTime.UtcNow).ToUniversalTime();
        var used = lastUsedUtc.Value.ToUniversalTime();
        var days = (int)Math.Floor((now.Date - used.Date).TotalDays);

        if (days <= 0)
        {
            return LocalizationService.Get("Format.Today", language);
        }

        if (days == 1)
        {
            return LocalizationService.Get("Format.Yesterday", language);
        }

        if (days <= 30)
        {
            return LocalizationService.Format(language ?? LocalizationService.CurrentLanguage, "Format.DaysAgo", days);
        }

        if (days <= 364)
        {
            var months = Math.Max(1, days / 30);
            return LocalizationService.Format(language ?? LocalizationService.CurrentLanguage, "Format.MonthsAgo", months);
        }

        var years = Math.Max(1, days / 365);
        return LocalizationService.Format(language ?? LocalizationService.CurrentLanguage, "Format.YearsAgo", years);
    }
}
