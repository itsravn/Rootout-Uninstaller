using System.Text.Json;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

/// <summary>Rootout ile kaldırılmış bir programın kaydı ("bu belge hangi uygulamaya ait?" sorusunun kanıtı).</summary>
public sealed record UninstalledProgramRecord(
    string DisplayName,
    string Publisher,
    string InstallLocation,
    DateTime UninstalledAtUtc,
    string Source = "History");

/// <summary>
/// Kaldırılan programları %LocalAppData%\Rootout\uninstall-history.json dosyasında tutar.
/// Yazma/okuma hataları uygulamayı durdurmaz; günlüğe yazılıp atlanır.
/// </summary>
public sealed class UninstallHistoryService
{
    private const int MaxEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object SyncRoot = new();

    private readonly string _filePath;
    private readonly ICleanupLogger _logger;

    public UninstallHistoryService(string? filePath = null, ICleanupLogger? logger = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(AppInfo.DataDirectory, "uninstall-history.json")
            : filePath;
        _logger = logger ?? new FileCleanupLogger();
    }

    public string FilePath => _filePath;

    public IReadOnlyList<UninstalledProgramRecord> Load()
    {
        lock (SyncRoot)
        {
            return LoadUnlocked();
        }
    }

    public void Record(InstalledProgram program, DateTime? whenUtc = null)
    {
        if (string.IsNullOrWhiteSpace(program.DisplayName))
        {
            return;
        }

        lock (SyncRoot)
        {
            var list = LoadUnlocked().ToList();
            list.RemoveAll(r => string.Equals(r.DisplayName, program.DisplayName, StringComparison.OrdinalIgnoreCase));
            list.Add(new UninstalledProgramRecord(
                program.DisplayName.Trim(),
                program.Publisher ?? string.Empty,
                program.InstallLocation ?? string.Empty,
                whenUtc ?? DateTime.UtcNow));

            if (list.Count > MaxEntries)
            {
                list = list.OrderByDescending(r => r.UninstalledAtUtc).Take(MaxEntries).ToList();
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                var tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOptions));
                File.Move(tmp, _filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogSkipped("History", "Write", _filePath, ex.GetType().Name);
            }
        }
    }

    private List<UninstalledProgramRecord> LoadUnlocked()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return [];
            }

            var list = JsonSerializer.Deserialize<List<UninstalledProgramRecord>>(File.ReadAllText(_filePath), JsonOptions);
            return list?.Where(r => r is not null && !string.IsNullOrWhiteSpace(r.DisplayName)).ToList() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("History", "Read", _filePath, ex.GetType().Name);
            return [];
        }
    }
}
