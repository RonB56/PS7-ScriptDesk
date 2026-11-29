using PS7ScriptDesk.Application.Diagnostics;

namespace PS7ScriptDesk.Tests;

public sealed class TerminalInputClassifierTests
{
    [Theory]
    [InlineData("\u001b[I", "FocusIn")]
    [InlineData("\u001b[O", "FocusOut")]
    [InlineData("\u001b", "Escape")]
    [InlineData("\u001b[M!!!", "MouseProtocol")]
    [InlineData("\u001b[<0;10;4M", "MouseProtocol")]
    [InlineData("\u001b[<0;10;4m", "MouseProtocol")]
    [InlineData("Get-Date", "PrintableText")]
    [InlineData("\u001b[A", "ArrowUp")]
    [InlineData("\u001bOA", "ArrowUp")]
    [InlineData("\u001b[B", "ArrowDown")]
    [InlineData("\u001bOB", "ArrowDown")]
    [InlineData("\u001b[C", "ArrowRight")]
    [InlineData("\u001bOC", "ArrowRight")]
    [InlineData("\u001b[D", "ArrowLeft")]
    [InlineData("\u001bOD", "ArrowLeft")]
    [InlineData("\u001b[19~", "FunctionKeyF8")]
    [InlineData("\u001b[3~", "OtherControlSequence")]
    [InlineData("\u001b[H", "Home")]
    [InlineData("\u001b[1~", "Home")]
    [InlineData("\u001b[F", "End")]
    [InlineData("\u001b[4~", "End")]
    public void ClassifierUsesExplicitSemanticCategories(string input, string expected)
    {
        Assert.Equal(expected, TerminalInputClassifier.Classify(input));
    }

    [Theory]
    [InlineData("FocusIn")]
    [InlineData("FocusOut")]
    [InlineData("Escape")]
    [InlineData("MouseProtocol")]
    public void NonEditingControlInput_DoesNotClaimCommandEditOwnership(string inputClass)
    {
        Assert.False(TerminalInputClassifier.EstablishesUserEditOwnership(inputClass));
    }

    [Theory]
    [InlineData("PrintableText")]
    [InlineData("Backspace")]
    [InlineData("ArrowUp")]
    [InlineData("OtherControlSequence")]
    [InlineData("FunctionKeyF8")]
    public void ExistingCommandLineInputClasses_KeepEditOwnership(string inputClass)
    {
        Assert.True(TerminalInputClassifier.EstablishesUserEditOwnership(inputClass));
    }
}
