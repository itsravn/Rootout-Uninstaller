using System.Security;

namespace Rootout.Core.Cleanup;

public abstract class CleanupCategory
{
    private static readonly EnumerationOptions DefaultEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private readonly ICleanupLogger _logger;

    protected CleanupCategory(ICleanupLogger? logger = null)
    {
        _logger = logger ?? new FileCleanupLogger();
    }

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }

    public abstract IReadOnlyList<string> Roots();

    protected virtual bool ShouldInclude(FileInfo file, DateTime cutoff)
    {
        return file.LastWriteTimeUtc < cutoff.ToUniversalTime();
    }

    protected virtual bool ShouldIncludePath(string fullPath, string normalizedRoot, DateTime cutoff)
    {
        return true;
    }

    protected virtual bool ShouldDeleteEmptyDirectory(string directoryPath, string normalizedRoot, DateTime cutoff)
    {
        return true;
    }

    protected virtual void OnBeforeCleanRoot(string normalizedRoot, DateTime cutoff)
    {
    }

    protected virtual void OnAfterCleanRoot(string normalizedRoot)
    {
    }

    public ScanResult Scan(DateTime cutoff, CancellationToken cancellationToken = default)
    {
        long totalBytes = 0;
        int totalFiles = 0;
        int skipped = 0;

        foreach (var normalizedRoot in GetValidNormalizedRoots())
        {
            cancellationToken.ThrowIfCancellationRequested();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(normalizedRoot, "*", DefaultEnumerationOptions);
            }
            catch (Exception ex) when (IsSkippableException(ex))
            {
                skipped++;
                _logger.LogSkipped(Name, "Scan", normalizedRoot, ex.GetType().Name);
                continue;
            }

            foreach (var filePath in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (!IsPathSafelyInsideRoot(filePath, normalizedRoot))
                    {
                        skipped++;
                        _logger.LogSkipped(Name, "Scan", filePath, "OutsideRootOrReparsePoint");
                        continue;
                    }

                    if (!ShouldIncludePath(filePath, normalizedRoot, cutoff))
                    {
                        continue;
                    }

                    var fileInfo = new FileInfo(filePath);
                    if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        skipped++;
                        _logger.LogSkipped(Name, "Scan", filePath, "ReparsePoint");
                        continue;
                    }

                    if (!ShouldInclude(fileInfo, cutoff))
                    {
                        continue;
                    }

                    var length = fileInfo.Length;
                    totalBytes += length;
                    totalFiles++;
                }
                catch (Exception ex) when (IsSkippableException(ex))
                {
                    skipped++;
                    _logger.LogSkipped(Name, "Scan", filePath, ex.GetType().Name);
                }
            }
        }

        return new ScanResult(totalBytes, totalFiles, skipped);
    }

    public ScanResult Clean(DateTime cutoff, CancellationToken cancellationToken = default)
    {
        long cleanedBytes = 0;
        int cleanedFiles = 0;
        int skipped = 0;

        foreach (var normalizedRoot in GetValidNormalizedRoots())
        {
            cancellationToken.ThrowIfCancellationRequested();

            OnBeforeCleanRoot(normalizedRoot, cutoff);
            try
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(normalizedRoot, "*", DefaultEnumerationOptions);
                }
                catch (Exception ex) when (IsSkippableException(ex))
                {
                    skipped++;
                    _logger.LogSkipped(Name, "Clean", normalizedRoot, ex.GetType().Name);
                    continue;
                }

                foreach (var filePath in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    try
                    {
                        if (!IsPathSafelyInsideRoot(filePath, normalizedRoot))
                        {
                            skipped++;
                            _logger.LogSkipped(Name, "Clean", filePath, "OutsideRootOrReparsePoint");
                            continue;
                        }

                        if (!ShouldIncludePath(filePath, normalizedRoot, cutoff))
                        {
                            continue;
                        }

                        var fileInfo = new FileInfo(filePath);
                        if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            skipped++;
                            _logger.LogSkipped(Name, "Clean", filePath, "ReparsePoint");
                            continue;
                        }

                        if (!ShouldInclude(fileInfo, cutoff))
                        {
                            continue;
                        }

                        var length = fileInfo.Length;

                        if ((fileInfo.Attributes & FileAttributes.ReadOnly) != 0)
                        {
                            fileInfo.Attributes &= ~FileAttributes.ReadOnly;
                        }

                        File.Delete(fileInfo.FullName);

                        cleanedBytes += length;
                        cleanedFiles++;
                    }
                    catch (Exception ex) when (IsSkippableException(ex))
                    {
                        skipped++;
                        _logger.LogSkipped(Name, "Clean", filePath, ex.GetType().Name);
                    }
                }

                TryDeleteEmptySubdirectories(normalizedRoot, cutoff, cancellationToken);
            }
            finally
            {
                OnAfterCleanRoot(normalizedRoot);
            }
        }

        return new ScanResult(cleanedBytes, cleanedFiles, skipped);
    }

    private void TryDeleteEmptySubdirectories(string normalizedRoot, DateTime cutoff, CancellationToken cancellationToken)
    {
        List<string> directories;
        try
        {
            directories = Directory
                .EnumerateDirectories(normalizedRoot, "*", DefaultEnumerationOptions)
                .OrderByDescending(d => d.Length)
                .ToList();
        }
        catch (Exception ex) when (IsSkippableException(ex))
        {
            _logger.LogSkipped(Name, "CleanDir", normalizedRoot, ex.GetType().Name);
            return;
        }

        foreach (var dirPath in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!IsPathSafelyInsideRoot(dirPath, normalizedRoot))
                {
                    continue;
                }

                if (!ShouldDeleteEmptyDirectory(dirPath, normalizedRoot, cutoff))
                {
                    continue;
                }

                var dirInfo = new DirectoryInfo(dirPath);
                if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (Directory.EnumerateFileSystemEntries(dirPath).Any())
                {
                    continue;
                }

                if ((dirInfo.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    dirInfo.Attributes &= ~FileAttributes.ReadOnly;
                }

                Directory.Delete(dirPath, recursive: false);
            }
            catch (Exception ex) when (IsSkippableException(ex))
            {
                _logger.LogSkipped(Name, "CleanDir", dirPath, ex.GetType().Name);
            }
        }
    }

    private IEnumerable<string> GetValidNormalizedRoots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawRoot in Roots())
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
            {
                continue;
            }

            string fullRoot;
            try
            {
                fullRoot = NormalizeDirectoryPath(rawRoot);
            }
            catch
            {
                continue;
            }

            if (!seen.Add(fullRoot) || !Directory.Exists(fullRoot))
            {
                continue;
            }

            try
            {
                var rootInfo = new DirectoryInfo(fullRoot);
                if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    _logger.LogSkipped(Name, "Root", fullRoot, "ReparsePointRoot");
                    continue;
                }
            }
            catch (Exception ex) when (IsSkippableException(ex))
            {
                _logger.LogSkipped(Name, "Root", fullRoot, ex.GetType().Name);
                continue;
            }

            yield return fullRoot;
        }
    }

    public static bool IsPathSafelyInsideRoot(string candidatePath, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootPath))
        {
            return false;
        }

        string normalizedRoot;
        string normalizedCandidate;
        try
        {
            normalizedRoot = NormalizeDirectoryPath(rootPath);
            normalizedCandidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return false;
        }

        // Kök klasörün kendisi asla silinmez.
        if (string.Equals(normalizedCandidate, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rootWithSeparator = normalizedRoot + Path.DirectorySeparatorChar;
        if (!normalizedCandidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Kök ile hedef arasındaki hiçbir ara klasör ReparsePoint (junction/symlink) olmamalı.
        var current = Path.GetDirectoryName(normalizedCandidate);
        while (!string.IsNullOrEmpty(current) &&
               current.Length > normalizedRoot.Length &&
               current.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            current = Path.GetDirectoryName(current);
        }

        return true;
    }

    protected static string NormalizeDirectoryPath(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsSkippableException(Exception ex)
    {
        return ex is UnauthorizedAccessException
            or IOException
            or FileNotFoundException
            or DirectoryNotFoundException
            or SecurityException;
    }
}
