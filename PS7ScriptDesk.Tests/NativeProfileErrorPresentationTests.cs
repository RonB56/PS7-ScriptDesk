using System.IO;
using PS7ScriptDesk.Shell.Features.PowerShellProfiles;

namespace PS7ScriptDesk.Tests;

public sealed class NativeProfileErrorPresentationTests
{
    [Fact]
    public void CreateFailureExplainsOperationDestinationAndPossibleWindowsSecurityRestriction()
    {
        const string path = @"C:\Users\sample\Documents\PowerShell\Microsoft.PS7ScriptDesk_profile.ps1";
        var exception = new UnauthorizedAccessException("Access denied.");

        var message = NativeProfileErrorPresentation.FormatFailure("create the PowerShell profile", path, exception);

        Assert.Contains("could not create your PowerShell profile", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(path, message, StringComparison.Ordinal);
        Assert.Contains("Windows permissions", message, StringComparison.Ordinal);
        Assert.Contains("Controlled Folder Access", message, StringComparison.Ordinal);
        Assert.Contains("UnauthorizedAccessException: Access denied.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("disable", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiagnosticPropertiesCaptureOperationPathAndHResultWithoutProfileContents()
    {
        const string path = @"C:\Profiles\Microsoft.PS7ScriptDesk_profile.ps1";
        var exception = new IOException("Filesystem detail.");

        var properties = NativeProfileErrorPresentation.CreateDiagnosticProperties("create the PowerShell profile", path, exception);

        Assert.Equal("create the PowerShell profile", properties["operation"]);
        Assert.Equal(path, properties["profilePath"]);
        Assert.Equal($"0x{exception.HResult:X8}", properties["hResult"]);
        Assert.DoesNotContain("contents", string.Join(" ", properties.Values), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PathResolutionFailureExplainsMissingActiveSessionPathWithoutAssumingDefenderCause()
    {
        var message = NativeProfileErrorPresentation.FormatFailure(
            "resolve the native current-user/current-host profile path",
            null,
            new InvalidOperationException("PSES did not return the path."));

        Assert.Contains("standard PowerShell profile location", message, StringComparison.Ordinal);
        Assert.Contains("active PowerShell session did not provide", message, StringComparison.Ordinal);
        Assert.Contains("did not return the path", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Controlled Folder Access", message, StringComparison.Ordinal);
    }
}
