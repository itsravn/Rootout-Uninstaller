using System.Security.AccessControl;
using System.Security.Principal;

namespace Rootout.Core.Uninstall;

/// <summary>
/// Yönetici izniyle yapılan işlerin yazdığı korumalı depo: %ProgramData%\Rootout (backup, results, logs).
/// Klasörün sahibi Administrators'tır; devralma kapalıdır; yalnızca SYSTEM ve Administrators yazabilir, Users okur.
/// Yükseltilmiş süreç kullanıcının yazabildiği hiçbir klasöre yazmaz: junction ile yönlendirme yapılamaz ve
/// normal bir süreç buradaki yedekleri, sonuçları veya manifest'leri değiştiremez.
/// </summary>
public sealed class ProtectedStore
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    public ProtectedStore(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.Name)
            : Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static ProtectedStore Default { get; } = new();

    public string RootDirectory { get; }

    public string BackupDirectory => Path.Combine(RootDirectory, "backup");

    public string ResultsDirectory => Path.Combine(RootDirectory, "results");

    public string LogsDirectory => Path.Combine(RootDirectory, "logs");

    /// <summary>Kök ve alt klasörlerin olması gereken güvenlik tanımı (testler için açık).</summary>
    public static DirectorySecurity BuildSecurity(bool includeOwner = true)
    {
        var security = new DirectorySecurity();
        if (includeOwner)
        {
            security.SetOwner(Administrators);
        }

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// YALNIZCA yükseltilmiş süreçte çağrılır: depoyu oluşturur ve sahibini/izinlerini sıfırlar. Kök veya alt
    /// klasörlerden biri junction/symlink ise ya da güvenlik uygulanamazsa false (iş yapılmaz).
    /// </summary>
    public bool TryEnsureSecured(bool includeOwner = true)
    {
        try
        {
            if (LeftoverSafetyGuard.HasReparsePointInChain(RootDirectory))
            {
                return false;
            }

            var root = new DirectoryInfo(RootDirectory);
            if (!root.Exists)
            {
                root.Create(BuildSecurity(includeOwner));
            }

            // Önceden (ör. başka bir kullanıcı tarafından) oluşturulmuş olabilir: sahibini ve izinlerini zorla sıfırla.
            root.SetAccessControl(BuildSecurity(includeOwner));

            foreach (var sub in new[] { BackupDirectory, ResultsDirectory, LogsDirectory })
            {
                var info = new DirectoryInfo(sub);
                if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                if (!info.Exists)
                {
                    info.Create();
                }

                // Alt klasör, kök kilitlenmeden önce oluşturulmuşsa kendi izinlerini taşıyabilir.
                info.SetAccessControl(BuildSecurity(includeOwner));
            }

            return !LeftoverSafetyGuard.HasReparsePointInChain(BackupDirectory) &&
                   !LeftoverSafetyGuard.HasReparsePointInChain(ResultsDirectory) &&
                   !LeftoverSafetyGuard.HasReparsePointInChain(LogsDirectory);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Öğenin sahibi Administrators veya SYSTEM mi? (Normal kullanıcı bu sahipliği atayamaz.)</summary>
    public static bool IsTrustedOwner(string path)
    {
        try
        {
            SecurityIdentifier? owner;
            if (Directory.Exists(path))
            {
                owner = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            }
            else if (File.Exists(path))
            {
                owner = new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            }
            else
            {
                return false;
            }

            return owner is not null && (owner.Equals(Administrators) || owner.Equals(LocalSystem));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Depodaki bir yedeğe güvenilebilir mi: depo kökü, backup klasörü, yedek klasörü ve manifest'in sahibi
    /// Administrators/SYSTEM, yolda junction yok. (Normal kullanıcının önceden bıraktığı sahte yedekler elenir.)
    /// </summary>
    public bool IsTrustedBackupFolder(string backupFolderPath, Func<string, bool>? isTrustedOwner = null)
    {
        isTrustedOwner ??= IsTrustedOwner;
        if (!Cleanup.CleanupCategory.IsPathSafelyInsideRoot(backupFolderPath, BackupDirectory) ||
            LeftoverSafetyGuard.HasReparsePointInChain(backupFolderPath))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(backupFolderPath).TrimEnd(Path.DirectorySeparatorChar));
        if (!string.Equals(parent, BackupDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return isTrustedOwner(RootDirectory) &&
               isTrustedOwner(BackupDirectory) &&
               isTrustedOwner(backupFolderPath) &&
               isTrustedOwner(Path.Combine(backupFolderPath, "manifest.json"));
    }
}
