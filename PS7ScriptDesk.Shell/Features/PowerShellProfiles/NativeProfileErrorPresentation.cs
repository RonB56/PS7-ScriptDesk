using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using PS7ScriptDesk.Application.Diagnostics;

namespace PS7ScriptDesk.Shell.Features.PowerShellProfiles;

internal static class NativeProfileErrorPresentation
{
    internal static string FormatFailure(string operation, string? profilePath, Exception exception)
    {
        var title = operation switch
        {
            "resolve the native current-user/current-host profile path" => "ScriptDesk could not retrieve the standard PowerShell profile location from the active session.",
            "create the PowerShell profile" => "ScriptDesk could not create your PowerShell profile at the standard PowerShell location.",
            _ => "ScriptDesk could not open your PowerShell profile in the editor."
        };

        var destination = string.IsNullOrWhiteSpace(profilePath)
            ? "The active PowerShell session did not provide a usable profile path."
            : $"Profile location: {DeveloperDiagnostics.SanitizePath(profilePath)}";

        var guidance = operation switch
        {
            "resolve the native current-user/current-host profile path" => "Check that the selected PowerShell runtime and console session are available, then retry Edit Profile.",
            "create the PowerShell profile" when IsFileSystemFailure(exception) => "Windows permissions or security settings, including Controlled Folder Access, may be preventing access. Check Windows Security or contact your system administrator.",
            "create the PowerShell profile" => "Check the standard profile location and try again.",
            _ when IsFileSystemFailure(exception) => "Check that the profile path is available and that Windows permissions or security settings allow it to be opened.",
            _ => "Check that the profile path is valid and try again."
        };

        var technicalDetails = $"Technical details: {exception.GetType().Name}: {DeveloperDiagnostics.SanitizePreview(exception.Message, 1024)}";
        return $"{title}{Environment.NewLine}{Environment.NewLine}{destination}{Environment.NewLine}{Environment.NewLine}{guidance}{Environment.NewLine}{Environment.NewLine}{technicalDetails}";
    }

    internal static Dictionary<string, object?> CreateDiagnosticProperties(string operation, string? profilePath, Exception exception)
        => new(StringComparer.Ordinal)
        {
            ["operation"] = operation,
            ["profilePath"] = DeveloperDiagnostics.SanitizePath(profilePath),
            ["hResult"] = $"0x{exception.HResult:X8}"
        };

    private static bool IsFileSystemFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or SecurityException;
}
