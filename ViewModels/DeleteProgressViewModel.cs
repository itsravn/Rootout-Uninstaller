using System.ComponentModel;
using System.Runtime.CompilerServices;
using Rootout.Core.Cleanup;
using Rootout.Core.Localization;
using Rootout.Core.Uninstall;

namespace Rootout.ViewModels;

/// <summary>
/// Yedekle+sil sırasında ekranda gösterilen ilerleme: "Yedekleniyor ve siliniyor… (%xx)" ve
/// şu an işlenen öğenin yolu. Kalıntılar ekranı ve Belgeler kartı tarafından ortak kullanılır.
/// </summary>
public sealed class DeleteProgressViewModel : INotifyPropertyChanged
{
    private int _percent;
    private string _currentPath = string.Empty;
    private string _counterText = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Percent
    {
        get => _percent;
        private set
        {
            if (_percent != value)
            {
                _percent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public string StatusText => LocalizationService.Format("Delete.ProgressFormat", Percent);

    /// <summary>Şu an yedeklenen/silinen dosya, klasör veya kayıt anahtarı.</summary>
    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (_currentPath != value)
            {
                _currentPath = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>"3 / 7" biçiminde öğe sırası.</summary>
    public string CounterText
    {
        get => _counterText;
        private set
        {
            if (_counterText != value)
            {
                _counterText = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>UI iş parçacığında oluşturulmalıdır; bildirimleri UI'a taşır.</summary>
    public IProgress<BackupProgress> CreateProgress(CancellationToken cancellationToken = default)
    {
        Reset();
        return new Progress<BackupProgress>(p =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Percent = Math.Max(Percent, (int)Math.Round(p.Fraction * 100));
            CurrentPath = p.CurrentPath;
            CounterText = p.ItemCount > 0 ? $"{p.ItemIndex} / {p.ItemCount}" : string.Empty;
        });
    }

    /// <summary>Silme sonucu özeti; yedeksiz silinen öğeleri (akıllı yedekleme / yedek kapalı) ayrıca belirtir.</summary>
    public static string BuildSummary(LeftoverDeleteResult result)
    {
        var cleaned = result.CleanedBytes > 0 ? ByteSizeFormatter.Format(result.CleanedBytes) : "0 B";
        string summary;
        if (result.DeletedCount == 0)
        {
            summary = LocalizationService.Get("Leftovers.NothingDeleted");
        }
        else if (result.DeletedWithoutBackupCount >= result.DeletedCount)
        {
            summary = LocalizationService.Format("Leftovers.DeletedNoBackupSummary", cleaned);
        }
        else
        {
            summary = LocalizationService.Format("Leftovers.DeletedSummary", cleaned);
            if (result.DeletedWithoutBackupCount > 0)
            {
                summary += LocalizationService.Format("Leftovers.NoBackupSuffix", result.DeletedWithoutBackupCount);
            }
        }

        if (result.SkippedCount > 0)
        {
            summary += LocalizationService.Format("Leftovers.SkippedSuffix", result.SkippedCount);
        }

        return summary;
    }

    public void Reset()
    {
        Percent = 0;
        CurrentPath = string.Empty;
        CounterText = string.Empty;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
