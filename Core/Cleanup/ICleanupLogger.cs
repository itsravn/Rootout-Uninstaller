namespace Rootout.Core.Cleanup;

public interface ICleanupLogger
{
    void LogSkipped(string categoryName, string operation, string path, string reason);
}

public sealed class NullCleanupLogger : ICleanupLogger
{
    public static NullCleanupLogger Instance { get; } = new();

    public void LogSkipped(string categoryName, string operation, string path, string reason)
    {
    }
}

public sealed class FileCleanupLogger : ICleanupLogger
{
    public const long DefaultMaxFileBytes = 2L * 1024 * 1024; // 2 MB
    public const int DefaultMaxLogFiles = 5;

    private static readonly object SyncRoot = new();
    private readonly string _logDirectory;
    private readonly long _maxFileBytes;
    private readonly int _maxLogFiles;

    public FileCleanupLogger(
        string? logDirectory = null,
        long maxFileBytes = DefaultMaxFileBytes,
        int maxLogFiles = DefaultMaxLogFiles)
    {
        _logDirectory = string.IsNullOrWhiteSpace(logDirectory)
            ? AppInfo.LogsDirectory
            : logDirectory;
        _maxFileBytes = Math.Max(1024, maxFileBytes);
        _maxLogFiles = Math.Max(1, maxLogFiles);
    }

    public void LogSkipped(string categoryName, string operation, string path, string reason)
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            var logFile = Path.Combine(_logDirectory, $"cleanup-{DateTime.Now:yyyyMMdd}.log");
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{categoryName}] [{operation}] SKIPPED: {path} ({reason}){Environment.NewLine}";

            lock (SyncRoot)
            {
                RotateIfNeeded(logFile);
                File.AppendAllText(logFile, line);
                PruneOldLogs();
            }
        }
        catch
        {
            // Günlük yazma hataları temizlik akışını durdurmaz.
        }
    }

    private void RotateIfNeeded(string currentLogFile)
    {
        if (!File.Exists(currentLogFile))
        {
            return;
        }

        var fi = new FileInfo(currentLogFile);
        if (fi.Length < _maxFileBytes)
        {
            return;
        }

        var archiveName = $"cleanup-{DateTime.Now:yyyyMMdd-HHmmssfff}.log";
        var archivePath = Path.Combine(_logDirectory, archiveName);
        if (!File.Exists(archivePath))
        {
            File.Move(currentLogFile, archivePath);
        }
    }

    private void PruneOldLogs()
    {
        var logFiles = Directory
            .EnumerateFiles(_logDirectory, "cleanup-*.log")
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        for (var i = _maxLogFiles; i < logFiles.Count; i++)
        {
            try
            {
                logFiles[i].Delete();
            }
            catch
            {
            }
        }
    }
}
