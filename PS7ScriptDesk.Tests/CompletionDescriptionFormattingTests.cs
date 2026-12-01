using System.Reflection;
using PS7ScriptDesk.Shell.Editor;

namespace PS7ScriptDesk.Tests;

public sealed class CompletionDescriptionFormattingTests
{
    [Fact]
    public void Description_RemovesOnlyExactStandaloneNameAndDuplicateClassification()
    {
        const string rawDescription = "get-item\r\n\r\nCMDLET / FUNCTION\r\n\r\nGet-Item [-Path] <string>\r\nGet-Item -LiteralPath <string>\r\n\r\nUse Get-Item to read an item.";
        var completion = new PowerShellCompletionData(
            "Get-Item", "Get-Item", rawDescription, 0, 0, CompletionItemKind.Command);

        var text = GetDescriptionText(completion);

        Assert.Equal(rawDescription, completion.RawDescription);
        Assert.Equal(4, CountOccurrences(text, "Get-Item"));
        Assert.Equal(1, CountOccurrences(text, "cmdlet / function"));
        Assert.Contains("Get-Item [-Path] <string>\nGet-Item -LiteralPath <string>", text, StringComparison.Ordinal);
        Assert.Contains("Use Get-Item to read an item.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Description_PreservesSpecificLocalClassificationAndModuleWithoutGenericCommandLabel()
    {
        const string rawDescription = "Cmdlet • Module: Microsoft.PowerShell.Management\n\nGets an item.";
        var completion = new PowerShellCompletionData(
            "Get-Item", "Get-Item", rawDescription, 0, 0, CompletionItemKind.Command);

        var text = GetDescriptionText(completion);

        Assert.Contains("Cmdlet • Module: Microsoft.PowerShell.Management", text, StringComparison.Ordinal);
        Assert.Contains("Gets an item.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("cmdlet / function", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CachedDescription_PreservesClassificationModuleAndAliasMappingButSuppressesNameOnlyText()
    {
        var regular = BuildCachedDescription(
            new PowerShellCommandReference("Get-Item", "Cmdlet", "Microsoft.PowerShell.Management", false, "Get-Item"),
            new PowerShellQuickInfo("Get-Item", "Cmdlet", "Microsoft.PowerShell.Management", " get-item ", "Get-Item", Array.Empty<PowerShellParameterQuickInfo>()));
        var alias = BuildCachedDescription(
            new PowerShellCommandReference("gci", "Alias", "Microsoft.PowerShell.Management", true, "Get-ChildItem"),
            new PowerShellQuickInfo("Get-ChildItem", "Cmdlet", "Microsoft.PowerShell.Management", " Get-ChildItem ", "Get-ChildItem", Array.Empty<PowerShellParameterQuickInfo>()));

        Assert.Equal("Cmdlet • Module: Microsoft.PowerShell.Management", regular);
        Assert.Contains("PowerShell alias -> Get-ChildItem", alias, StringComparison.Ordinal);
        Assert.Contains("Module: Microsoft.PowerShell.Management", alias, StringComparison.Ordinal);
        Assert.DoesNotContain("gci", alias, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Get-ChildItem\n", alias, StringComparison.Ordinal);
    }

    [Fact]
    public void CachedDescription_PreservesMeaningfulSynopsisAndSyntax()
    {
        var synopsis = BuildCachedDescription(
            new PowerShellCommandReference("Get-Item", "Cmdlet", "Microsoft.PowerShell.Management", false, "Get-Item"),
            new PowerShellQuickInfo("Get-Item", "Cmdlet", "Microsoft.PowerShell.Management", "Gets an item.", "Get-Item", Array.Empty<PowerShellParameterQuickInfo>()));
        var syntax = BuildCachedDescription(
            new PowerShellCommandReference("Get-Item", "Cmdlet", "Microsoft.PowerShell.Management", false, "Get-Item"),
            new PowerShellQuickInfo("Get-Item", "Cmdlet", "Microsoft.PowerShell.Management", "", "Get-Item\nGet-Item [-Path] <string>\nGet-Item -LiteralPath <string>", Array.Empty<PowerShellParameterQuickInfo>()));

        Assert.Contains("Gets an item.", synopsis, StringComparison.Ordinal);
        Assert.Contains("Get-Item [-Path] <string>", syntax, StringComparison.Ordinal);
        Assert.Contains("Get-Item -LiteralPath <string>", syntax, StringComparison.Ordinal);
        Assert.DoesNotContain("\nGet-Item\n", syntax, StringComparison.Ordinal);
    }

    private static string GetDescriptionText(PowerShellCompletionData completion)
        => Assert.IsType<PowerShellCompletionDescription>(completion.Description).Text;

    private static string BuildCachedDescription(PowerShellCommandReference commandReference, PowerShellQuickInfo quickInfo)
    {
        var serviceType = typeof(PowerShellCompletionData).Assembly.GetType("PS7ScriptDesk.Shell.Editor.PowerShellIntelliSenseService", throwOnError: true)!;
        var method = serviceType.GetMethod("BuildCachedCommandDescription", BindingFlags.NonPublic | BindingFlags.Static)!;
        return Assert.IsType<string>(method.Invoke(null, new object[] { commandReference, quickInfo }));
    }

    private static int CountOccurrences(string value, string fragment)
    {
        var count = 0;
        var offset = 0;
        while ((offset = value.IndexOf(fragment, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            offset += fragment.Length;
        }

        return count;
    }
}
