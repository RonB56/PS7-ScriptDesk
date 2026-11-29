using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Utilities;

namespace PS7ScriptDesk.PowerShell.Services
{
    // Removes stale execution snapshots left by retired editor execution and console routes.
    public static class RetiredExecutionSnapshotCleanup
    {
        private static readonly Regex LegacySnapshotFileNamePattern = new(@"^\d{8}_\d{6}_\d{3}_.+\.ps1$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly string[] TerminalSnapshotFilePrefixes =
        [
            "psstudio-terminal-",
            "pss-",
            "psd-",
            "psi-",
            "psh-"
        ];
        private static readonly string[] ExecutionSnapshotFilePrefixes = ["psstudio-exec-"];
        private static readonly string[] SnapshotStorageAreas = ["ExecutionSnapshots", "TerminalSnapshots"];

        public static void CleanupStaleExecutionSnapshots()
        {
            CleanupStaleExecutionSnapshots(
                (storageArea, _) => GetSnapshotRootDirectory(storageArea, createIfMissing: false),
                rootDirectory => Directory.Exists(rootDirectory)
                    ? Directory.EnumerateFiles(rootDirectory, "*.ps1", SearchOption.TopDirectoryOnly)
                    : null,
                (storageArea, rootDirectory, path) => TryValidateManagedSnapshotPath(storageArea, rootDirectory, path),
                File.Delete);
        }

        internal static void CleanupStaleExecutionSnapshots(
            Func<string, bool, string> resolveRootDirectory,
            Func<string, IEnumerable<string>?> enumerateFiles,
            Func<string, string, string, string?> validateManagedPath,
            Action<string> deleteFile)
        {
            foreach (var storageArea in SnapshotStorageAreas)
            {
                try
                {
                    var rootDirectory = resolveRootDirectory(storageArea, false);
                    var files = enumerateFiles(rootDirectory);
                    if (files is null)
                    {
                        continue;
                    }

                    AppLogger.Info("ScriptExecution", $"Cleaning stale execution snapshots from '{rootDirectory}'.");
                    foreach (var file in files)
                    {
                        try
                        {
                            var normalizedSnapshotPath = validateManagedPath(storageArea, rootDirectory, file);
                            if (normalizedSnapshotPath is null || !IsManagedSnapshotFileName(storageArea, Path.GetFileName(file)))
                            {
                                continue;
                            }

                            deleteFile(normalizedSnapshotPath);
                            AppLogger.Info("ScriptExecution", $"Deleted stale execution snapshot '{Path.GetFileName(normalizedSnapshotPath)}'.");
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warning("ScriptExecution", $"Failed to delete stale execution snapshot '{file}'. {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warning("ScriptExecution", $"Stale execution snapshot cleanup failed for '{storageArea}'. {ex.Message}");
                }
            }
        }

        private static string GetSnapshotRootDirectory(string storageArea, bool createIfMissing)
        {
            if (!AppTemporaryStorage.TryGetManagedRootDirectory(storageArea, createIfMissing, out var rootDirectory, out var failureReason))
            {
                throw new IOException($"{storageArea} storage is unavailable. {failureReason}");
            }

            return rootDirectory;
        }

        private static bool IsManagedSnapshotFileName(string storageArea, string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            var eligiblePrefixes = storageArea switch
            {
                "ExecutionSnapshots" => ExecutionSnapshotFilePrefixes,
                "TerminalSnapshots" => TerminalSnapshotFilePrefixes,
                _ => Array.Empty<string>()
            };

            return Array.Exists(eligiblePrefixes, prefix => fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                   LegacySnapshotFileNamePattern.IsMatch(fileName);
        }

        private static string? TryValidateManagedSnapshotPath(string storageArea, string rootDirectory, string snapshotPath)
        {
            try
            {
                if (!AppTemporaryStorage.TryValidateManagedPath(rootDirectory, snapshotPath, out _, out var normalizedSnapshotPath, out var failureReason))
                {
                    AppLogger.Warning("ScriptExecution", $"Skipped execution snapshot deletion outside the managed temp root. Path='{snapshotPath}'. {failureReason}");
                    return null;
                }

                return normalizedSnapshotPath;
            }
            catch (Exception ex)
            {
                AppLogger.Warning("ScriptExecution", $"Skipped execution snapshot deletion because the managed temp root could not be resolved. Path='{snapshotPath}'. {ex.Message}");
                return null;
            }
        }
    }
}
