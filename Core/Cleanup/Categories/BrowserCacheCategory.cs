namespace Rootout.Core.Cleanup.Categories;

public sealed class BrowserCacheCategory : CleanupCategory
{
    private static readonly string[] ChromiumCacheSubfolders =
    [
        Path.Combine("Cache", "Cache_Data"),
        "Code Cache",
        "GPUCache"
    ];

    private readonly IReadOnlyList<string>? _customRoots;

    public BrowserCacheCategory(IEnumerable<string>? roots = null, ICleanupLogger? logger = null)
        : base(logger)
    {
        _customRoots = roots?.ToList();
    }

    public override string Id => "browser-cache";
    public override string Name => "Tarayıcı Önbellekleri";
    public override string Description => "Edge, Chrome ve Firefox önbellek dosyaları";

    public override IReadOnlyList<string> Roots()
    {
        if (_customRoots is not null)
        {
            return _customRoots;
        }

        return DiscoverBrowserCacheRoots();
    }

    public static IReadOnlyList<string> DiscoverBrowserCacheRoots(string? localAppDataOverride = null)
    {
        var localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : localAppDataOverride;

        var discovered = new List<string>();

        // Edge (bu bilgisayarda doğrulandı) ve Chrome (bu bilgisayarda doğrulanmadı)
        string[] chromiumUserDataRoots =
        [
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data")
        ];

        foreach (var userDataRoot in chromiumUserDataRoots)
        {
            if (!Directory.Exists(userDataRoot))
            {
                continue;
            }

            try
            {
                foreach (var profileDir in Directory.EnumerateDirectories(userDataRoot))
                {
                    foreach (var subfolder in ChromiumCacheSubfolders)
                    {
                        var candidate = Path.Combine(profileDir, subfolder);
                        if (Directory.Exists(candidate))
                        {
                            discovered.Add(candidate);
                        }
                    }
                }
            }
            catch
            {
                // Erişilemeyen profil klasörleri sessizce atlanır.
            }
        }

        // Firefox (bu bilgisayarda doğrulanmadı) — yalnızca cache2 klasörü
        var firefoxProfilesRoot = Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(firefoxProfilesRoot))
        {
            try
            {
                foreach (var profileDir in Directory.EnumerateDirectories(firefoxProfilesRoot))
                {
                    var cache2 = Path.Combine(profileDir, "cache2");
                    if (Directory.Exists(cache2))
                    {
                        discovered.Add(cache2);
                    }
                }
            }
            catch
            {
                // Erişilemeyen profil klasörleri sessizce atlanır.
            }
        }

        return discovered;
    }
}
