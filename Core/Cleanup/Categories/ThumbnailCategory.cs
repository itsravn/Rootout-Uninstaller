namespace Rootout.Core.Cleanup.Categories;

public sealed class ThumbnailCategory : CleanupCategory
{
    private readonly IReadOnlyList<string> _roots;

    public ThumbnailCategory(IEnumerable<string>? roots = null, ICleanupLogger? logger = null)
        : base(logger)
    {
        if (roots is not null)
        {
            _roots = roots.ToList();
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _roots = [Path.Combine(localAppData, "Microsoft", "Windows", "Explorer")];
        }
    }

    public override string Id => "thumbnails";
    public override string Name => "Küçük Resim Önbelleği";
    public override string Description => "Windows Gezgini simge ve küçük resim önbellekleri";

    public override IReadOnlyList<string> Roots() => _roots;

    protected override bool ShouldInclude(FileInfo file, DateTime cutoff)
    {
        var name = file.Name;
        var isCacheDb =
            name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) &&
            (name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase));

        return isCacheDb && base.ShouldInclude(file, cutoff);
    }
}
