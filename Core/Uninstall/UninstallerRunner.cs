using System.ComponentModel;
using System.Diagnostics;
using Rootout.Core.Cleanup;
using Rootout.Core.Programs;

namespace Rootout.Core.Uninstall;

public enum UninstallRunStatus
{
    Completed,
    StillInstalled,
    Cancelled,
    Failed,

    /// <summary>Kaldırıcı kaydı boş/bozuk ya da kaldırıcı dosyası diskte yok: "Zorla kaldır" önerilir.</summary>
    UninstallerMissing
}

/// <param name="WasSilent">Kaldırıcı sessiz anahtarla (arayüzsüz) çalıştırıldı mı?</param>
public sealed record UninstallRunResult(
    UninstallRunStatus Status,
    int? ExitCode = null,
    bool WasSilent = false,
    InstallerTechnology Technology = InstallerTechnology.Unknown);

/// <summary>Tek bir programın kaldırıcısını çalıştırır (toplu kaldırma servisi bu arayüz üzerinden test edilir).</summary>
public interface IUninstallExecutor
{
    Task<UninstallRunResult> RunUninstallAsync(InstalledProgram program, bool preferSilent, CancellationToken cancellationToken);
}

public sealed class UninstallerRunner : IUninstallExecutor
{
    private const int ErrorCancelledByUser = 1223;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private readonly IRegistryReader _registry;
    private readonly ICleanupLogger _logger;

    public UninstallerRunner(IRegistryReader? registry = null, ICleanupLogger? logger = null)
    {
        _registry = registry ?? new WindowsRegistryReader();
        _logger = logger ?? new FileCleanupLogger();
    }

    public Task<UninstallRunResult> RunUninstallAsync(
        InstalledProgram program,
        CancellationToken cancellationToken = default)
        => RunUninstallAsync(program, preferSilent: false, cancellationToken);

    /// <summary>
    /// Kaldırıcıyı çalıştırır. <paramref name="preferSilent"/> true ise bilinen kaldırıcılar sessiz anahtarla çalıştırılır
    /// (bkz. <see cref="SilentUninstallResolver"/>); teknoloji bilinmiyorsa normal arayüzlü kaldırıcı açılır.
    /// </summary>
    public async Task<UninstallRunResult> RunUninstallAsync(
        InstalledProgram program,
        bool preferSilent,
        CancellationToken cancellationToken = default)
    {
        var plan = SilentUninstallResolver.Resolve(program, preferSilent, ElevationService.IsProcessElevated());
        if (plan is null)
        {
            _logger.LogSkipped("Uninstall", "Parse", program.DisplayName, "EmptyOrInvalidUninstallString");
            return new UninstallRunResult(UninstallRunStatus.UninstallerMissing);
        }

        if (IsUninstallerFileMissing(plan.FileName))
        {
            _logger.LogSkipped("Uninstall", "Start", plan.FileName, "UninstallerFileMissing");
            return new UninstallRunResult(UninstallRunStatus.UninstallerMissing, Technology: plan.Technology);
        }

        var parsed = plan;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = parsed.FileName,
                Arguments = parsed.Arguments,
                UseShellExecute = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                _logger.LogSkipped("Uninstall", "Start", program.DisplayName, "ProcessStartReturnedNull");
                return new UninstallRunResult(UninstallRunStatus.Failed);
            }

            await process.WaitForExitAsync(cancellationToken);
            var exitCode = process.ExitCode;

            // MSI kullanıcı iptali kodu 1602 (ERROR_INSTALL_USEREXIT)
            if (parsed.IsMsi && exitCode == 1602)
            {
                return new UninstallRunResult(UninstallRunStatus.Cancelled, exitCode, plan.IsSilent, plan.Technology);
            }

            // Bazı kaldırıcılar kopya başlatıp hemen çıkar: kısa süre Uninstall kaydını kontrol et.
            if (!string.IsNullOrWhiteSpace(program.RegistryKeyPath))
            {
                // Sessiz kaldırıcılar (ör. QuietUninstallString ile başlatılan yardımcılar) kaydı biraz daha geç silebilir.
                var stillExists = await WaitForRegistryRemovalAsync(program, plan.IsSilent ? 20 : 8, cancellationToken);
                if (stillExists)
                {
                    return new UninstallRunResult(UninstallRunStatus.StillInstalled, exitCode, plan.IsSilent, plan.Technology);
                }
            }

            return new UninstallRunResult(UninstallRunStatus.Completed, exitCode, plan.IsSilent, plan.Technology);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is ErrorFileNotFound or ErrorPathNotFound)
        {
            _logger.LogSkipped("Uninstall", "Start", program.DisplayName, "UninstallerFileMissing");
            return new UninstallRunResult(UninstallRunStatus.UninstallerMissing, Technology: plan.Technology);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelledByUser)
        {
            _logger.LogSkipped("Uninstall", "UAC", program.DisplayName, "UserCancelled");
            return new UninstallRunResult(UninstallRunStatus.Cancelled);
        }
        catch (OperationCanceledException)
        {
            return new UninstallRunResult(UninstallRunStatus.Cancelled);
        }
        catch (Exception ex)
        {
            _logger.LogSkipped("Uninstall", "Run", program.DisplayName, ex.GetType().Name);
            return new UninstallRunResult(UninstallRunStatus.Failed);
        }
    }

    /// <summary>Kaldırıcı tam yolla kayıtlı ama dosya diskte yoksa true (msiexec gibi PATH üzerindeki adlar hariç).</summary>
    public static bool IsUninstallerFileMissing(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return true;
        }

        try
        {
            return Path.IsPathFullyQualified(fileName) && !File.Exists(fileName);
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> WaitForRegistryRemovalAsync(InstalledProgram program, int maxChecks, CancellationToken cancellationToken)
    {
        for (var i = 0; i < maxChecks; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var displayName = _registry.GetValue(
                program.RegistryHive,
                program.RegistryView,
                program.RegistryKeyPath,
                "DisplayName");

            if (displayName is null)
            {
                return false;
            }

            if (i < maxChecks - 1)
            {
                await Task.Delay(500, cancellationToken);
            }
        }

        return true;
    }
}
