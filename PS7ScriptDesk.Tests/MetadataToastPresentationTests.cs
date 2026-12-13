using System.Reflection;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Editor;

namespace PS7ScriptDesk.Tests;

public sealed class MetadataToastPresentationTests
{
    private static readonly MethodInfo BuildVisual = typeof(MainWindow).GetMethod(
        "BuildMetadataToastVisual",
        BindingFlags.NonPublic | BindingFlags.Static)!;

    [Theory]
    [InlineData(EditorMetadataWarmupReason.FirstRunBuild)]
    [InlineData(EditorMetadataWarmupReason.CacheRebuild)]
    [InlineData(EditorMetadataWarmupReason.ManualRefresh)]
    public void ProgressPresentationUsesStructuredCountsExactlyOnce(EditorMetadataWarmupReason reason)
    {
        var status = new EditorMetadataWarmupStatus(
            EditorMetadataWarmupPhase.LoadingCommandMetadata,
            "Building first-run editor metadata",
            processedCount: 1615,
            totalCount: 1717,
            detailText: "Completed metadata worker 15 of 16.",
            reason: reason);

        var visual = BuildVisual.Invoke(null, [status])!;
        var phaseText = GetTupleItem<string>(visual, 3);
        var expected = $"Completed metadata worker 15 of 16. Processed {1615:N0} of {1717:N0} commands.";

        Assert.Equal(expected, phaseText);
        Assert.Equal(1, Count(phaseText, "Processed "));
    }

    [Fact]
    public void ProgressWithoutValidCountsKeepsUsefulDetailAndEditorNotice()
    {
        var visual = BuildVisual.Invoke(null,
        [
            new EditorMetadataWarmupStatus(
                EditorMetadataWarmupPhase.LoadingCommandMetadata,
                "Building metadata",
                detailText: "Preparing command catalog.",
                reason: EditorMetadataWarmupReason.FirstRunBuild)
        ])!;

        var phaseText = GetTupleItem<string>(visual, 3);

        Assert.Contains("Preparing command catalog.", phaseText, StringComparison.Ordinal);
        Assert.Contains("You can keep using the editor while this runs.", phaseText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(EditorMetadataWarmupPhase.Warning)]
    [InlineData(EditorMetadataWarmupPhase.Failed)]
    public void WarningAndFailureKeepDetailsWithoutInventingProgress(EditorMetadataWarmupPhase phase)
    {
        var visual = BuildVisual.Invoke(null,
        [
            new EditorMetadataWarmupStatus(phase, "Metadata issue", detailText: "Existing cached metadata remains available.")
        ])!;

        var body = GetTupleItem<string>(visual, 2);
        var phaseText = GetTupleItem<string>(visual, 3);

        Assert.Contains("Existing cached metadata remains available.", phaseText, StringComparison.Ordinal);
        Assert.DoesNotContain("Processed ", phaseText, StringComparison.Ordinal);
        if (phase == EditorMetadataWarmupPhase.Warning)
            Assert.Contains("previous cached metadata is still being used", body, StringComparison.Ordinal);
    }

    [Fact]
    public void CompletedStatusPreservesItsSummaryDetail()
    {
        const string detail = "Parameter metadata loop=12 ms; snapshot write=3 ms.";
        var visual = BuildVisual.Invoke(null,
        [
            new EditorMetadataWarmupStatus(EditorMetadataWarmupPhase.Completed, "Ready", detailText: detail, processedCount: 1717, totalCount: 1717)
        ])!;

        Assert.Equal(detail, GetTupleItem<string>(visual, 3));
    }

    [Fact]
    public void MetadataWorkerDetailLeavesCommandProgressToStructuredCounts()
    {
        var source = File.ReadAllText(TestRepositoryPaths.GetFilePath("PS7ScriptDesk.Shell", "Editor", "EditorMetadataBuilderHost.cs"));

        Assert.Contains("Completed metadata worker {0} of {1}.", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Completed metadata worker {0} of {1}. Processed {2} of {3} commands.", source, StringComparison.Ordinal);
    }

    private static T GetTupleItem<T>(object tuple, int item)
        => (T)tuple.GetType().GetField($"Item{item}")!.GetValue(tuple)!;

    private static int Count(string text, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = text.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }

        return count;
    }
}
