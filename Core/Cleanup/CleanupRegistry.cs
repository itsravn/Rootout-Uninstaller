using Rootout.Core.Cleanup.Categories;

namespace Rootout.Core.Cleanup;

public static class CleanupRegistry
{
    public static readonly TimeSpan DefaultAgeThreshold = TimeSpan.FromDays(7);

    public static IReadOnlyList<CleanupCategory> CreateDefaultCategories(ICleanupLogger? logger = null)
    {
        var sharedLogger = logger ?? new FileCleanupLogger();
        return
        [
            new UserTempCategory(logger: sharedLogger),
            new ThumbnailCategory(logger: sharedLogger),
            new BrowserCacheCategory(logger: sharedLogger),
            new WerCategory(logger: sharedLogger),
            new ArchiveLeftoverCategory(logger: sharedLogger)
        ];
    }
}
