using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.Helpers;

public static class FileHelper
{
    private const int MaxMoveAttempts = 10;
    private const int InitialRetryDelayMilliseconds = 100;
    private const int MaxRetryDelayMilliseconds = 1000;

    /// <summary>
    /// Move file and retry, if it's denied or in use. Files just written can briefly be opened by other processes
    /// like antivirus and search indexers, which prevents replacing them on Windows.
    /// Missing source or destination directory isn't retried.
    /// </summary>
    public static async Task Move(string sourcePath, string destinationPath, bool overwrite,
        CancellationToken token)
    {
        var delay = InitialRetryDelayMilliseconds;
        for (var attempt = 1;; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite);
                return;
            }
            catch (Exception e) when (attempt < MaxMoveAttempts && IsRetryable(e))
            {
                await Task.Delay(delay, token);
                delay = Math.Min(delay * 2, MaxRetryDelayMilliseconds);
            }
        }
    }

    private static bool IsRetryable(Exception e) =>
        e is UnauthorizedAccessException ||
        (e is IOException && e is not FileNotFoundException && e is not DirectoryNotFoundException);
}
