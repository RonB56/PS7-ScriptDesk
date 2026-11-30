using PS7ScriptDesk.Shell.Editor;

namespace PS7ScriptDesk.Tests;

public sealed class FindReplaceHistoryTests
{
    [Fact]
    public void HistoryDeduplicatesMovesToFrontAndStaysBounded()
    {
        var history = new FindReplaceHistory();
        for (var index = 0; index < FindReplaceHistory.MaximumEntries + 5; index++)
            history.Remember($"query-{index}", $"replacement-{index}");
        history.Remember("query-7", "replacement-7");

        Assert.Equal(FindReplaceHistory.MaximumEntries, history.Find.Count);
        Assert.Equal("query-7", history.Find[0]);
        Assert.Equal(1, history.Find.Count(value => value == "query-7"));
        Assert.DoesNotContain("query-0", history.Find);
        Assert.Equal("replacement-7", history.Replacement[0]);
    }

    [Fact]
    public void HistoryLoadNormalizesDuplicatesAndClearRemovesBothFields()
    {
        var history = new FindReplaceHistory(["one", "two", "one", " "], ["a", "b", "a"]);

        Assert.Equal(new[] { "one", "two" }, history.Find);
        Assert.Equal(new[] { "a", "b" }, history.Replacement);
        history.Clear();
        Assert.Empty(history.Find);
        Assert.Empty(history.Replacement);
    }

    [Fact]
    public void SelectionSeedCanBeUsedWithoutAddingItsTextToFindHistory()
    {
        var history = new FindReplaceHistory();

        history.Remember("$privateSelection", "explicit replacement", rememberFind: false);

        Assert.Empty(history.Find);
        Assert.Equal("explicit replacement", Assert.Single(history.Replacement));
    }
}
