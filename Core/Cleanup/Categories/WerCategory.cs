namespace Rootout.Core.Cleanup.Categories;

public sealed class WerCategory : CleanupCategory
{
    private readonly IReadOnlyList<string> _roots;

    public WerCategory(IEnumerable<string>? roots = null, ICleanupLogger? logger = null)
        : base(logger)
    {
        if (roots is not null)
        {
            _roots = roots.ToList();
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _roots = [Path.Combine(localAppData, "Microsoft", "Windows", "WER")];
        }
    }

    public override string Id => "wer";
    public override string Name => "Windows Hata Raporları";
    public override string Description => "Kullanıcıya ait eski Windows hata raporu kayıtları";

    public override IReadOnlyList<string> Roots() => _roots;
}
