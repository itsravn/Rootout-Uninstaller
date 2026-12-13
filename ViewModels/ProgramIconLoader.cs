using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Rootout.Core.Programs;

namespace Rootout.ViewModels;

/// <summary>
/// Programların kendi simgelerini (DisplayIcon veya kurulum klasöründeki .exe) yükler.
/// UI iş parçacığında çağrılmalıdır; aynı dosya için sonuç önbelleğe alınır.
/// </summary>
internal static class ProgramIconLoader
{
    private const uint IconRequestSize = 64;

    private static readonly Dictionary<string, Task<ImageSource?>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Task<string?>> PathCache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ImageSource?> LoadAsync(InstalledProgram program)
    {
        var key = $"{program.RegistryKeyPath}|{program.DisplayName}";
        if (!PathCache.TryGetValue(key, out var pathTask))
        {
            // Dosya sistemi araması UI iş parçacığını bekletmesin.
            pathTask = Task.Run(() => ResolveIconPath(program));
            PathCache[key] = pathTask;
        }

        var path = await pathTask;
        if (path is null)
        {
            return null;
        }

        if (!Cache.TryGetValue(path, out var imageTask))
        {
            imageTask = LoadImageAsync(path);
            Cache[path] = imageTask;
        }

        return await imageTask;
    }

    private static async Task<ImageSource?> LoadImageAsync(string path)
    {
        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp")
            {
                return new BitmapImage(new Uri(path)) { DecodePixelWidth = (int)IconRequestSize };
            }

            // .exe / .dll / .ico için Windows kabuğunun simgesi (Gezgin'de görünen simge).
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(
                ThumbnailMode.SingleItem,
                IconRequestSize,
                ThumbnailOptions.ResizeThumbnail);
            if (thumbnail is null || thumbnail.Size == 0)
            {
                return null;
            }

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(thumbnail);
            return bitmap;
        }
        catch (Exception)
        {
            // Erişilemeyen / bozuk simge: baş harf avatarına düşülür.
            return null;
        }
    }

    private static string? ResolveIconPath(InstalledProgram program)
    {
        var fromDisplayIcon = ParseIconPath(program.DisplayIcon);
        if (fromDisplayIcon is not null && File.Exists(fromDisplayIcon))
        {
            return fromDisplayIcon;
        }

        return FindMainExecutable(program.InstallLocation, program.DisplayName);
    }

    /// <summary>"\"C:\x\app.exe\",0" veya "C:\x\app.ico" biçimindeki DisplayIcon değerinden dosya yolunu çıkarır.</summary>
    internal static string? ParseIconPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = Environment.ExpandEnvironmentVariables(raw.Trim());
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            value = end > 0 ? value[1..end] : value.Trim('"');
        }
        else
        {
            var comma = value.LastIndexOf(',');
            if (comma > 0 && int.TryParse(value[(comma + 1)..].Trim(), out _))
            {
                value = value[..comma];
            }
        }

        value = value.Trim();
        return Path.IsPathFullyQualified(value) ? value : null;
    }

    private static string? FindMainExecutable(string? installLocation, string displayName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installLocation))
            {
                return null;
            }

            var dir = installLocation.Trim().Trim('"');
            if (!Directory.Exists(dir))
            {
                return null;
            }

            var exes = Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).Contains("unins", StringComparison.OrdinalIgnoreCase) &&
                            !Path.GetFileName(f).Contains("setup", StringComparison.OrdinalIgnoreCase) &&
                            !Path.GetFileName(f).Contains("crash", StringComparison.OrdinalIgnoreCase) &&
                            !Path.GetFileName(f).Contains("update", StringComparison.OrdinalIgnoreCase))
                .Take(40)
                .ToList();
            if (exes.Count == 0)
            {
                return null;
            }

            // Adı program adına en çok benzeyen .exe; yoksa en büyük dosya.
            var firstWord = displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            var byName = exes.FirstOrDefault(f =>
                firstWord.Length >= 3 &&
                Path.GetFileNameWithoutExtension(f).Contains(firstWord, StringComparison.OrdinalIgnoreCase));
            return byName ?? exes.OrderByDescending(f => new FileInfo(f).Length).First();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
