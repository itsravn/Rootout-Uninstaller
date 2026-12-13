using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

public enum BatchUninstallStage
{
    Uninstalling,
    ScanningLeftovers,
    Done
}

/// <summary>Toplu kaldırma ilerlemesi: sıradaki program, sıra numarası (1'den başlar) ve genel oran (0-1).</summary>
public sealed record BatchUninstallProgress(
    BatchUninstallStage Stage,
    int Index,
    int Count,
    string ProgramName,
    double Fraction);

public sealed record BatchUninstallItemResult(InstalledProgram Program, UninstallRunResult Result);

public sealed record BatchUninstallResult(IReadOnlyList<BatchUninstallItemResult> Items, bool WasCancelled)
{
    public int CompletedCount => Items.Count(i => i.Result.Status == UninstallRunStatus.Completed);
    public int SilentCount => Items.Count(i => i.Result.Status == UninstallRunStatus.Completed && i.Result.WasSilent);
    public int StillInstalledCount => Items.Count(i => i.Result.Status == UninstallRunStatus.StillInstalled);
    public int CancelledCount => Items.Count(i => i.Result.Status == UninstallRunStatus.Cancelled);
    public int FailedCount => Items.Count(i => i.Result.Status == UninstallRunStatus.Failed);
    public int MissingCount => Items.Count(i => i.Result.Status == UninstallRunStatus.UninstallerMissing);

    /// <summary>Kaldırma tamamlanan programlar: ortak kalıntı taraması bunlar için yapılır.</summary>
    public IReadOnlyList<InstalledProgram> Removed => Items
        .Where(i => i.Result.Status == UninstallRunStatus.Completed)
        .Select(i => i.Program)
        .ToList();

    /// <summary>Kaldırıcısı bulunamayan programlar: "Zorla kaldır" önerilir.</summary>
    public IReadOnlyList<InstalledProgram> Missing => Items
        .Where(i => i.Result.Status == UninstallRunStatus.UninstallerMissing)
        .Select(i => i.Program)
        .ToList();
}

/// <summary>
/// Seçilen programların kaldırıcılarını SIRAYLA çalıştırır (iki kaldırıcı aynı anda çalışırsa MSI 1618 hatası verir),
/// ardından kaldırılanların tümü için tek bir ortak kalıntı taraması yapar.
/// İptal edilirse çalışan kaldırıcı yarıda kesilmez; sıradaki programa geçilmez.
/// </summary>
public sealed class BatchUninstallService
{
    private readonly IUninstallExecutor _executor;

    public BatchUninstallService(IUninstallExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public async Task<BatchUninstallResult> RunAsync(
        IReadOnlyList<InstalledProgram> programs,
        bool preferSilent,
        IProgress<BatchUninstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<BatchUninstallItemResult>();
        var count = programs.Count;
        for (var i = 0; i < count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new BatchUninstallResult(results, WasCancelled: true);
            }

            var program = programs[i];
            progress?.Report(new BatchUninstallProgress(BatchUninstallStage.Uninstalling, i + 1, count, program.DisplayName, (double)i / count));

            UninstallRunResult result;
            try
            {
                // İptal belirteci kaldırıcıya verilmez: yarıda kalan bir kaldırıcı programı bozuk bırakabilir.
                result = await _executor.RunUninstallAsync(program, preferSilent, CancellationToken.None);
            }
            catch (Exception)
            {
                result = new UninstallRunResult(UninstallRunStatus.Failed);
            }

            results.Add(new BatchUninstallItemResult(program, result));
            progress?.Report(new BatchUninstallProgress(BatchUninstallStage.Uninstalling, i + 1, count, program.DisplayName, (double)(i + 1) / count));
        }

        progress?.Report(new BatchUninstallProgress(BatchUninstallStage.Done, count, count, string.Empty, 1));
        return new BatchUninstallResult(results, WasCancelled: false);
    }

    /// <summary>
    /// Kaldırılan programların hepsi için kalıntı tarar ve sonuçları birleştirir. Aynı yol birden çok programdan
    /// bulunursa tek kez listelenir; risklerden biri "Emin değilim" ise temkinli olan seçilir.
    /// Tarama sırasında "diğer programlar" olarak yalnızca hâlâ yüklü olanlar verilir (toplu listedekiler değil).
    /// </summary>
    public static IReadOnlyList<LeftoverCandidate> ScanCombined(
        IReadOnlyList<InstalledProgram> removed,
        IReadOnlyList<InstalledProgram> stillInstalled,
        Func<InstalledProgram, IEnumerable<InstalledProgram>, CancellationToken, IReadOnlyList<LeftoverCandidate>> scan,
        IProgress<BatchUninstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, LeftoverCandidate>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        for (var i = 0; i < removed.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var program = removed[i];
            progress?.Report(new BatchUninstallProgress(BatchUninstallStage.ScanningLeftovers, i + 1, removed.Count, program.DisplayName, (double)i / Math.Max(1, removed.Count)));

            foreach (var candidate in scan(program, stillInstalled, cancellationToken))
            {
                if (merged.TryGetValue(candidate.FullPath, out var existing))
                {
                    if (existing.Risk == LeftoverRisk.Safe && candidate.Risk == LeftoverRisk.Uncertain)
                    {
                        merged[candidate.FullPath] = candidate;
                    }

                    continue;
                }

                merged[candidate.FullPath] = candidate;
                order.Add(candidate.FullPath);
            }
        }

        progress?.Report(new BatchUninstallProgress(BatchUninstallStage.Done, removed.Count, removed.Count, string.Empty, 1));
        return order
            .Select(p => merged[p])
            .OrderBy(c => c.Risk)
            .ThenBy(c => c.Owner, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Kind)
            .ThenBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
