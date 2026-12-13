using System.IO;

namespace PS7ScriptDesk.Shell.Features.PowerShellProfiles;

internal static class NativeProfileEditorWorkflow
{
    internal static async Task<bool> OpenOrCreateAsync(
        string path,
        Func<Task<bool>> confirmCreationAsync,
        Func<string, Exception, Task> reportCreationFailureAsync,
        Func<string, Task<bool>> openInEditorAsync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(confirmCreationAsync);
        ArgumentNullException.ThrowIfNull(reportCreationFailureAsync);
        ArgumentNullException.ThrowIfNull(openInEditorAsync);

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            if (!await confirmCreationAsync().ConfigureAwait(false))
                return false;

            try
            {
                EnsureEmptyProfileExists(fullPath);
            }
            catch (Exception ex)
            {
                await reportCreationFailureAsync(fullPath, ex).ConfigureAwait(false);
                return false;
            }
        }

        return await openInEditorAsync(fullPath).ConfigureAwait(false);
    }

    private static void EnsureEmptyProfileExists(string path)
    {
        if (File.Exists(path))
            return;

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException("The native profile path has no parent directory.");

        Directory.CreateDirectory(directory);
        try
        {
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another process created the profile after the existence check; preserve it.
        }
    }
}
