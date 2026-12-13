using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Rootout.Core.Cleanup;
using Rootout.Core.Cleanup.Categories;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class CleanupCategoryTests : IDisposable
{
    private readonly string _sandboxRoot;
    private readonly DateTime _now = DateTime.UtcNow;
    private readonly DateTime _cutoff;

    public CleanupCategoryTests()
    {
        _sandboxRoot = Path.Combine(Path.GetTempPath(), $"Rootout_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandboxRoot);
        _cutoff = _now.AddDays(-7);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandboxRoot))
            {
                foreach (var file in Directory.EnumerateFiles(_sandboxRoot, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(file);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch
                    {
                    }
                }

                Directory.Delete(_sandboxRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string CreateTestRoot(string name)
    {
        var dir = Path.Combine(_sandboxRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string CreateFile(string path, int byteCount, DateTime lastWriteUtc, bool readOnly = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[byteCount]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        if (readOnly)
        {
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }

        return path;
    }

    [Fact]
    public void OldAndNewFiles_OnlyOldFileIsCountedAndDeleted()
    {
        var root = CreateTestRoot("age-filter");
        var oldFile = CreateFile(Path.Combine(root, "old.tmp"), 2048, _now.AddDays(-8));
        var newFile = CreateFile(Path.Combine(root, "new.tmp"), 4096, _now.AddDays(-1));

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);

        var scan = category.Scan(_cutoff);
        Assert.Equal(2048, scan.Bytes);
        Assert.Equal(1, scan.Files);
        Assert.Equal(0, scan.Skipped);

        var clean = category.Clean(_cutoff);
        Assert.Equal(2048, clean.Bytes);
        Assert.Equal(1, clean.Files);
        Assert.Equal(0, clean.Skipped);
        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(newFile));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void ReadOnlyOldFile_IsDeleted()
    {
        var root = CreateTestRoot("readonly");
        var readOnlyFile = CreateFile(Path.Combine(root, "locked_attr.tmp"), 1024, _now.AddDays(-10), readOnly: true);

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);
        var clean = category.Clean(_cutoff);

        Assert.Equal(1024, clean.Bytes);
        Assert.Equal(1, clean.Files);
        Assert.Equal(0, clean.Skipped);
        Assert.False(File.Exists(readOnlyFile));
    }

    [Fact]
    public void LockedOldFile_IsSkippedAndNotAddedToCleanedBytes()
    {
        var root = CreateTestRoot("locked-file");
        var lockedFile = CreateFile(Path.Combine(root, "inuse.tmp"), 3072, _now.AddDays(-9));
        var freeFile = CreateFile(Path.Combine(root, "free.tmp"), 1024, _now.AddDays(-9));

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);

        using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var scan = category.Scan(_cutoff);
        var clean = category.Clean(_cutoff);

        Assert.True(File.Exists(lockedFile));
        Assert.False(File.Exists(freeFile));
        Assert.Equal(1, clean.Files);
        Assert.Equal(1024, clean.Bytes);
        Assert.Equal(1, clean.Skipped);
        Assert.True(clean.Bytes <= scan.Bytes);
    }

    [Fact]
    public void AccessDeniedSubdirectory_IsSilentlySkipped()
    {
        var root = CreateTestRoot("acl-test");
        var deniedDir = Path.Combine(root, "secret");
        Directory.CreateDirectory(deniedDir);
        var hiddenFile = CreateFile(Path.Combine(deniedDir, "secret.tmp"), 2048, _now.AddDays(-9));
        var normalFile = CreateFile(Path.Combine(root, "normal.tmp"), 512, _now.AddDays(-9));

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var denyRule = new FileSystemAccessRule(
            currentUser,
            FileSystemRights.ReadData | FileSystemRights.ListDirectory | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Deny);

        var dirInfo = new DirectoryInfo(deniedDir);
        var deniedSecurity = dirInfo.GetAccessControl();
        deniedSecurity.AddAccessRule(denyRule);
        dirInfo.SetAccessControl(deniedSecurity);

        try
        {
            var category = new UserTempCategory([root], NullCleanupLogger.Instance);

            var scan = category.Scan(_cutoff);
            Assert.Equal(512, scan.Bytes);
            Assert.Equal(1, scan.Files);

            var clean = category.Clean(_cutoff);
            Assert.Equal(512, clean.Bytes);
            Assert.Equal(1, clean.Files);
            Assert.False(File.Exists(normalFile));
        }
        finally
        {
            // Değiştirilmemiş bir güvenlik nesnesi SetAccessControl ile yazılmaz; değiştirilmiş olanı geri yaz
            // (aksi halde reddetme kuralı kalır ve sandbox klasörü silinemez).
            deniedSecurity.RemoveAccessRule(denyRule);
            dirInfo.SetAccessControl(deniedSecurity);
            Assert.True(File.Exists(hiddenFile));
        }
    }

    [Fact]
    public void JunctionDirectory_IsNeverEnteredOrDeleted()
    {
        var root = CreateTestRoot("junction-root");
        var outsideDir = CreateTestRoot("outside-target");
        var outsideFile = CreateFile(Path.Combine(outsideDir, "precious.dat"), 4096, _now.AddDays(-30));
        var insideFile = CreateFile(Path.Combine(root, "inside.tmp"), 512, _now.AddDays(-10));

        var junctionPath = Path.Combine(root, "link-to-outside");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);
        Assert.True((File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0);

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);

        var scan = category.Scan(_cutoff);
        Assert.Equal(512, scan.Bytes);
        Assert.Equal(1, scan.Files);

        var clean = category.Clean(_cutoff);
        Assert.Equal(512, clean.Bytes);
        Assert.Equal(1, clean.Files);
        Assert.False(File.Exists(insideFile));
        Assert.True(File.Exists(outsideFile));

        Directory.Delete(junctionPath);
    }

    [Fact]
    public void RootFolderIsNeverDeleted_AndOutsideRootPathIsRejected()
    {
        var root = CreateTestRoot("root-safety");
        var emptySub = Path.Combine(root, "sub1", "sub2");
        Directory.CreateDirectory(emptySub);
        CreateFile(Path.Combine(emptySub, "old.tmp"), 256, _now.AddDays(-10));

        var outsideFile = CreateFile(Path.Combine(_sandboxRoot, "outside.tmp"), 256, _now.AddDays(-10));
        var traversalPath = Path.Combine(root, "..", "outside.tmp");

        Assert.False(CleanupCategory.IsPathSafelyInsideRoot(root, root));
        Assert.False(CleanupCategory.IsPathSafelyInsideRoot(traversalPath, root));
        Assert.False(CleanupCategory.IsPathSafelyInsideRoot(outsideFile, root));

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);
        var clean = category.Clean(_cutoff);

        Assert.Equal(1, clean.Files);
        Assert.True(Directory.Exists(root));
        Assert.False(Directory.Exists(Path.Combine(root, "sub1")));
        Assert.True(File.Exists(outsideFile));
    }

    [Fact]
    public void ScanAndCleanAreConsistent_CleanedBytesNeverExceedScannedBytes()
    {
        var root = CreateTestRoot("consistency");
        CreateFile(Path.Combine(root, "a.tmp"), 1500, _now.AddDays(-10));
        CreateFile(Path.Combine(root, "b.tmp"), 2500, _now.AddDays(-12));
        var locked = CreateFile(Path.Combine(root, "c.tmp"), 3500, _now.AddDays(-15));

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);

        using var lockStream = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var scan = category.Scan(_cutoff);
        var clean = category.Clean(_cutoff);

        Assert.True(clean.Bytes <= scan.Bytes);
        Assert.Equal(7500, scan.Bytes);
        Assert.Equal(4000, clean.Bytes);
        Assert.Equal(1, clean.Skipped);
    }

    [Fact]
    public void RarDollarFolder_ExcludedFromUserTemp_IncludedInArchiveLeftover()
    {
        var root = CreateTestRoot("rar-separation");
        var normalTempFile = CreateFile(Path.Combine(root, "normal.tmp"), 1000, _now.AddDays(-10));

        var oldRarDir = Path.Combine(root, "Rar$EXa1234.5678");
        var oldRarFile = CreateFile(Path.Combine(oldRarDir, "extracted.bin"), 2000, _now.AddDays(-2));
        Directory.SetLastWriteTimeUtc(oldRarDir, _now.AddDays(-10));

        var newRarDir = Path.Combine(root, "Rar$EXb9999.0001");
        var newRarFile = CreateFile(Path.Combine(newRarDir, "recent.bin"), 3000, _now.AddDays(-10));
        Directory.SetLastWriteTimeUtc(newRarDir, _now.AddDays(-1));

        var userTemp = new UserTempCategory([root], NullCleanupLogger.Instance);
        var archiveLeftover = new ArchiveLeftoverCategory([root], NullCleanupLogger.Instance);

        var tempScan = userTemp.Scan(_cutoff);
        Assert.Equal(1000, tempScan.Bytes);
        Assert.Equal(1, tempScan.Files);

        var rarScan = archiveLeftover.Scan(_cutoff);
        Assert.Equal(2000, rarScan.Bytes);
        Assert.Equal(1, rarScan.Files);

        var tempClean = userTemp.Clean(_cutoff);
        Assert.Equal(1000, tempClean.Bytes);
        Assert.False(File.Exists(normalTempFile));
        Assert.True(File.Exists(oldRarFile));
        Assert.True(File.Exists(newRarFile));

        var rarClean = archiveLeftover.Clean(_cutoff);
        Assert.Equal(2000, rarClean.Bytes);
        Assert.Equal(1, rarClean.Files);
        Assert.False(File.Exists(oldRarFile));
        Assert.False(Directory.Exists(oldRarDir));
        Assert.True(File.Exists(newRarFile));
        Assert.True(Directory.Exists(newRarDir));
    }

    [Fact]
    public void CancellationToken_CancelsScanAndClean()
    {
        var root = CreateTestRoot("cancel");
        for (var i = 0; i < 10; i++)
        {
            CreateFile(Path.Combine(root, $"f{i}.tmp"), 128, _now.AddDays(-10));
        }

        var category = new UserTempCategory([root], NullCleanupLogger.Instance);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => category.Scan(_cutoff, cts.Token));
        Assert.Throws<OperationCanceledException>(() => category.Clean(_cutoff, cts.Token));
    }

    [Fact]
    public void ThumbnailCategory_OnlyMatchesThumbcacheAndIconcacheDbFiles()
    {
        var root = CreateTestRoot("thumbnails");
        var thumb = CreateFile(Path.Combine(root, "thumbcache_256.db"), 1024, _now.AddDays(-10));
        var icon = CreateFile(Path.Combine(root, "iconcache_32.db"), 512, _now.AddDays(-10));
        var other = CreateFile(Path.Combine(root, "other.db"), 2048, _now.AddDays(-10));

        var category = new ThumbnailCategory([root], NullCleanupLogger.Instance);
        var scan = category.Scan(_cutoff);

        Assert.Equal(1536, scan.Bytes);
        Assert.Equal(2, scan.Files);

        var clean = category.Clean(_cutoff);
        Assert.Equal(1536, clean.Bytes);
        Assert.False(File.Exists(thumb));
        Assert.False(File.Exists(icon));
        Assert.True(File.Exists(other));
    }
}
