using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Utilities;
using PS7ScriptDesk.Domain.Models;

namespace PS7ScriptDesk.Infrastructure.Services
{
    public class ApplicationSettingsService : IApplicationSettingsService
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly string _settingsFilePath;
        private readonly object _stateGate = new();
        private ApplicationSettings? _lastLoadedSettings;
        // Private production-default delegate allows deterministic read-failure testing without a filesystem abstraction.
        private static Func<string, string> _readAllText = File.ReadAllText;

        public ApplicationSettingsService()
        {
            _settingsFilePath = Path.Combine(ApplicationBranding.LocalApplicationDataRoot, "appsettings.json");
        }

        public string SettingsFilePath => _settingsFilePath;

        public ApplicationSettings LoadSettings()
        {
            DeveloperDiagnostics.LogOperationStart(
                "Settings",
                "LoadSettings",
                $"Loading application settings from '{_settingsFilePath}'.",
                additionalProperties: new Dictionary<string, object?> { ["settingsPath"] = _settingsFilePath });

            try
            {
                if (!File.Exists(_settingsFilePath))
                {
                    var defaults = new ApplicationSettings();
                    RememberLoadedSettings(defaults);
                    DeveloperDiagnostics.ConfigureFromSettings(defaults, "Settings file missing; defaults applied");
                    DeveloperDiagnostics.LogDecision(
                        "Settings",
                        "LoadSettings",
                        "Settings file was missing; defaults were used.",
                        decision: "DefaultsUsed",
                        additionalProperties: new Dictionary<string, object?> { ["settingsPath"] = _settingsFilePath });
                    DeveloperDiagnostics.LogOperationStop("Settings", "LoadSettings", "Application settings loaded from defaults.");
                    return defaults;
                }

                var json = _readAllText(_settingsFilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    var defaults = new ApplicationSettings();
                    RememberLoadedSettings(defaults);
                    DeveloperDiagnostics.ConfigureFromSettings(defaults, "Settings file empty; defaults applied");
                    DeveloperDiagnostics.LogDecision(
                        "Settings",
                        "LoadSettings",
                        "Settings file was empty; defaults were used.",
                        decision: "DefaultsUsed",
                        additionalProperties: new Dictionary<string, object?> { ["settingsPath"] = _settingsFilePath });
                    DeveloperDiagnostics.LogOperationStop("Settings", "LoadSettings", "Application settings loaded from defaults.");
                    return defaults;
                }

                var settings = JsonSerializer.Deserialize<ApplicationSettings>(json, SerializerOptions) ?? new ApplicationSettings();
                RememberLoadedSettings(settings);
                DeveloperDiagnostics.ConfigureFromSettings(settings, "Settings loaded from disk");
                DeveloperDiagnostics.LogOperationStop(
                    "Settings",
                    "LoadSettings",
                    "Application settings loaded from disk.",
                    additionalProperties: new Dictionary<string, object?>
                    {
                        ["settingsPath"] = _settingsFilePath,
                        ["developerDiagnosticsEnabled"] = settings.IsDeveloperDiagnosticsEnabled
                    });
                return settings;
            }
            catch (Exception ex)
            {
                var defaults = new ApplicationSettings();
                RememberLoadedSettings(defaults);
                AppLogger.Error(
                    "Settings",
                    "Application settings could not be loaded; safe defaults are being used. SettingsFile=appsettings.json.",
                    ex);
                DeveloperDiagnostics.ConfigureFromSettings(defaults, "Settings load failed; defaults applied");
                DeveloperDiagnostics.LogOperationFailure(
                    "Settings",
                    "LoadSettings",
                    $"Application settings load failed for '{_settingsFilePath}'.",
                    ex,
                    additionalProperties: new Dictionary<string, object?> { ["settingsPath"] = _settingsFilePath });
                return defaults;
            }
        }

        public void SaveSettings(ApplicationSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            DeveloperDiagnostics.LogOperationStart(
                "Settings",
                "SaveSettings",
                $"Saving application settings to '{_settingsFilePath}'.",
                additionalProperties: new Dictionary<string, object?> { ["settingsPath"] = _settingsFilePath });

            var directoryPath = Path.GetDirectoryName(_settingsFilePath);
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                throw new InvalidOperationException("Unable to resolve the settings storage directory.");
            }

            string? temporaryFilePath = null;
            try
            {
                Directory.CreateDirectory(directoryPath);
                using var settingsLock = AcquireSettingsLock(Path.Combine(directoryPath, ".appsettings.lock"));
                var latest = ReadCurrentSettingsForSave();
                ApplicationSettings merged;
                lock (_stateGate)
                {
                    var baseline = _lastLoadedSettings ?? Clone(latest);
                    merged = MergeChangedProperties(baseline, settings, latest);
                }

                var json = JsonSerializer.Serialize(merged, SerializerOptions);
                temporaryFilePath = Path.Combine(directoryPath, $".appsettings.{Guid.NewGuid():N}.tmp");
                using (var stream = new FileStream(temporaryFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream))
                {
                    writer.Write(json);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporaryFilePath, _settingsFilePath, overwrite: true);
                temporaryFilePath = null;
                lock (_stateGate)
                {
                    _lastLoadedSettings = Clone(merged);
                    // The caller retains its own snapshot. Keep its remote baseline so
                    // subsequent saves cannot delete records added by another instance.
                    _lastLoadedSettings.RemoteComputers = (settings.RemoteComputers ?? new()).ToList();
                }

                DeveloperDiagnostics.ConfigureFromSettings(merged, "Settings saved");
                DeveloperDiagnostics.LogOperationStop(
                    "Settings",
                    "SaveSettings",
                    "Application settings saved.",
                    additionalProperties: new Dictionary<string, object?>
                    {
                        ["settingsPath"] = _settingsFilePath,
                        ["developerDiagnosticsEnabled"] = merged.IsDeveloperDiagnosticsEnabled
                    });
            }
            catch (Exception ex)
            {
                DeveloperDiagnostics.LogOperationFailure(
                    "Settings",
                    "SaveSettings",
                    $"Application settings save failed for '{_settingsFilePath}'.",
                    ex,
                    additionalProperties: new Dictionary<string, object?> { ["settingsPath"] = _settingsFilePath });
                throw;
            }
            finally
            {
                if (temporaryFilePath is not null)
                {
                    try { File.Delete(temporaryFilePath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private void RememberLoadedSettings(ApplicationSettings settings)
        {
            lock (_stateGate) _lastLoadedSettings = Clone(settings);
        }

        private ApplicationSettings ReadCurrentSettingsForSave()
        {
            if (!File.Exists(_settingsFilePath)) return new ApplicationSettings();
            var json = _readAllText(_settingsFilePath);
            return string.IsNullOrWhiteSpace(json)
                ? new ApplicationSettings()
                : JsonSerializer.Deserialize<ApplicationSettings>(json, SerializerOptions) ?? new ApplicationSettings();
        }

        private static ApplicationSettings MergeChangedProperties(
            ApplicationSettings baseline,
            ApplicationSettings requested,
            ApplicationSettings latest)
        {
            var merged = Clone(latest);
            merged.RemoteComputers = PS7ScriptDesk.Application.Services.RemoteComputerPolicy.Merge(
                baseline.RemoteComputers ?? new(), requested.RemoteComputers ?? new(), latest.RemoteComputers ?? new());
            foreach (var property in typeof(ApplicationSettings).GetProperties(BindingFlags.Instance | BindingFlags.Public)
                         .Where(static property => property.CanRead && property.CanWrite && property.Name != nameof(ApplicationSettings.RemoteComputers)))
            {
                var baselineJson = JsonSerializer.Serialize(property.GetValue(baseline), property.PropertyType, SerializerOptions);
                var requestedJson = JsonSerializer.Serialize(property.GetValue(requested), property.PropertyType, SerializerOptions);
                if (!string.Equals(baselineJson, requestedJson, StringComparison.Ordinal))
                    property.SetValue(merged, property.GetValue(requested));
            }
            return merged;
        }

        private static ApplicationSettings Clone(ApplicationSettings settings)
            => JsonSerializer.Deserialize<ApplicationSettings>(JsonSerializer.Serialize(settings, SerializerOptions), SerializerOptions)
               ?? new ApplicationSettings();

        private static FileStream AcquireSettingsLock(string lockPath)
        {
            var deadline = Environment.TickCount64 + 2000;
            while (true)
            {
                try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (Environment.TickCount64 < deadline) { Thread.Sleep(25); }
                if (Environment.TickCount64 >= deadline)
                    throw new IOException("Timed out waiting for another ScriptDesk instance to save application settings.");
            }
        }
    }
}
