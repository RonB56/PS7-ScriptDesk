namespace PS7ScriptDesk.Tests;

public sealed class Phase4ReliabilityPolicyTests
{
    [Fact]
    public void ClipboardFailurePolicy_UsesIndependentPrivacySafeWarningEpisodes()
    {
        var source = ReadRepositoryFile(
            "PS7ScriptDesk.Shell",
            "Controls",
            "TerminalControl.xaml.cs");
        var policyStart = source.IndexOf("private void LogClipboardFailure", StringComparison.Ordinal);
        var policyEnd = source.IndexOf("private void FlushOutputQueue", policyStart, StringComparison.Ordinal);
        Assert.True(policyStart >= 0 && policyEnd > policyStart);
        var policySource = source[policyStart..policyEnd];

        Assert.Contains("ClipboardCopy", source, StringComparison.Ordinal);
        Assert.Contains("ClipboardPasteRead", source, StringComparison.Ordinal);
        Assert.Contains("_clipboardCopyFailureEpisodeActive", source, StringComparison.Ordinal);
        Assert.Contains("_clipboardPasteReadFailureEpisodeActive", source, StringComparison.Ordinal);
        Assert.Contains("ResetClipboardFailureEpisode(ClipboardCopyOperation)", source, StringComparison.Ordinal);
        Assert.Contains("ResetClipboardFailureEpisode(ClipboardPasteReadOperation)", source, StringComparison.Ordinal);
        Assert.Contains("AppLogger.Warning(\"Terminal\", message)", policySource, StringComparison.Ordinal);
        Assert.Contains("DeveloperDiagnostics.LogWarning(\"Terminal\", message, metadata)", policySource, StringComparison.Ordinal);
        Assert.Contains("[\"exceptionType\"]", policySource, StringComparison.Ordinal);
        Assert.Contains("[\"hResult\"]", policySource, StringComparison.Ordinal);
        Assert.Contains("[\"contentOmitted\"] = true", policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("exception.Message", policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("LogException", policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("MessageBox", policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("Focus", policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("Retry", policySource, StringComparison.Ordinal);
    }

    private static string ReadRepositoryFile(params string[] relativeSegments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "PS7ScriptDesk.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var path = Path.Combine([directory.FullName, .. relativeSegments]);
        Assert.True(File.Exists(path), $"Expected repository file was not found: {path}");
        return File.ReadAllText(path);
    }
}
