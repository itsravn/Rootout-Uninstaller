using Rootout.Core.Cleanup;
using Rootout.Core.Cleanup.Categories;
using Xunit;

namespace Rootout.Core.Tests;

public sealed class Faz6Tests : IDisposable
{
    private readonly string _sandbox;

    public Faz6Tests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), $"Rootout_Faz6_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sandbox);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_sandbox))
            {
                Directory.Delete(_sandbox, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void UserTempCategory_ExcludesSingleFileSelfExtractFolder()
    {
        var fakeTemp = Path.Combine(_sandbox, "Temp");
        var selfExtractDir = Path.Combine(fakeTemp, ".net", "Rootout", "abc123");
        Directory.CreateDirectory(selfExtractDir);

        var extractedDll = Path.Combine(selfExtractDir, "Microsoft.UI.Xaml.dll");
        var normalOldFile = Path.Combine(fakeTemp, "old_cache.tmp");

        File.WriteAllBytes(extractedDll, new byte[4096]);
        File.WriteAllBytes(normalOldFile, new byte[1024]);

        var oldTime = DateTime.UtcNow.AddDays(-30);
        File.SetLastWriteTimeUtc(extractedDll, oldTime);
        File.SetLastWriteTimeUtc(normalOldFile, oldTime);

        var category = new UserTempCategory([fakeTemp], NullCleanupLogger.Instance);
        var cutoff = DateTime.UtcNow.AddDays(-7);

        var scan = category.Scan(cutoff);
        Assert.Equal(1, scan.Files);
        Assert.Equal(1024, scan.Bytes);

        var clean = category.Clean(cutoff);
        Assert.Equal(1, clean.Files);
        Assert.Equal(1024, clean.Bytes);
        Assert.False(File.Exists(normalOldFile));
        Assert.True(File.Exists(extractedDll));
        Assert.True(Directory.Exists(selfExtractDir));
    }

    [Fact]
    public void FileCleanupLogger_RotatesAndPrunesOldLogs()
    {
        var logDir = Path.Combine(_sandbox, "logs");
        var logger = new FileCleanupLogger(logDir, maxFileBytes: 1024, maxLogFiles: 3);

        for (var i = 0; i < 60; i++)
        {
            logger.LogSkipped("TestCat", "Clean", $@"C:\Temp\some_long_file_name_for_rotation_test_{i:D3}.tmp", "IOException");
            Thread.Sleep(2);
        }

        var files = Directory.GetFiles(logDir, "cleanup-*.log");
        Assert.InRange(files.Length, 1, 3);
    }
}
