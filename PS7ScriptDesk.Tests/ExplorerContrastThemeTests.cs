using System.Globalization;
using System.Xml.Linq;

namespace PS7ScriptDesk.Tests;

public sealed class ExplorerContrastThemeTests
{
    private static readonly string[] ThemeFiles =
    {
        "LightTheme.xaml",
        "DarkTheme.xaml",
        "IseBlueTheme.xaml"
    };

    [Fact]
    public void ExplorerTree_UsesExplicitThemeContainerAndTextStates()
    {
        var mainXaml = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "MainWindow.xaml"));

        Assert.Contains("x:Key=\"ExplorerTreeItemStyle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"ExplorerTreeItemTextStyle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("BasedOn=\"{StaticResource ExplorerTreeItemStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Text.Primary", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Text.Secondary", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Selection.Background", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"{DynamicResource Theme.Surface.Secondary}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"{DynamicResource Theme.Border.Subtle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"ExplorerTreeViewStyle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"ExplorerListViewItemStyle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"IsKeyboardFocusWithin\" Value=\"False\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"{DynamicResource Theme.Text.Primary}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"IsSelected\" Value=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Condition Property=\"IsSelected\" Value=\"True\" />", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"IsKeyboardFocusWithin\" Value=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Condition Property=\"IsKeyboardFocusWithin\" Value=\"False\" />", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"IsEnabled\" Value=\"False\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource ExplorerTreeItemTextStyle}\"", mainXaml, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ThemeFileNames))]
    public void ExplorerSelectedForeground_RemainsReadableAcrossThemes(string themeFile)
    {
        var colors = LoadBrushColors(Path.Combine("PS7ScriptDesk.Shell", "Themes", themeFile));

        Assert.True(GetContrastRatio(colors["Theme.Selection.Background"], colors["Theme.Text.Primary"]) >= 4.5,
            $"{themeFile} Explorer selected text contrast is too low.");
        Assert.True(GetContrastRatio(colors["Theme.Surface.Primary"], colors["Theme.Text.Primary"]) >= 4.5,
            $"{themeFile} Explorer normal text contrast is too low.");
        Assert.True(GetContrastRatio(colors["Theme.Surface.Secondary"], colors["Theme.Text.Primary"]) >= 4.5,
            $"{themeFile} Explorer tree and details text contrast is too low.");
        Assert.True(GetContrastRatio(colors["Theme.Surface.Tertiary"], colors["Theme.Text.Primary"]) >= 4.5,
            $"{themeFile} inactive Explorer selection contrast is too low.");
        Assert.True(GetContrastRatio(colors["Theme.Input.Background"], colors["Theme.Input.Foreground"]) >= 4.5,
            $"{themeFile} Explorer input contrast is too low.");
        Assert.True(GetContrastRatio(colors["Theme.Menu.Background"], colors["Theme.Menu.Foreground"]) >= 4.5,
            $"{themeFile} Explorer context menu contrast is too low.");
        Assert.Contains("Theme.ScrollBar.Track", colors.Keys);
        Assert.Contains("Theme.ScrollBar.Thumb", colors.Keys);
        Assert.Contains("Theme.ScrollBar.ThumbHover", colors.Keys);
        Assert.NotEqual(colors["Theme.Text.Primary"], colors["Theme.Text.Secondary"]);
    }

    [Fact]
    public void ExplorerControlsUseThemeResourcesForMenusScrollbarsAndInputs()
    {
        var appXaml = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "App.xaml"));
        var mainXaml = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "MainWindow.xaml"));

        Assert.Contains("Style TargetType=\"ScrollBar\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("MenuPopupContextMenuStyle", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Menu.Background", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Menu.Foreground", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Input.Background", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Input.Foreground", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Input.FocusBorder", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.ScrollBar.ThumbHover", appXaml, StringComparison.Ordinal);
        Assert.Contains("GridViewColumnHeader", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Selection.Background", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerTreeViewStyle", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplorerNavigationAndDockBackStayInsideTheSharedPane()
    {
        var mainXaml = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "MainWindow.xaml"));
        var floatingWindow = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "ExplorerPaneWindow.cs"));
        var navigation = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.UI", "ViewModels", "ExplorerNavigationController.cs"));
        var viewModelNavigation = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.UI", "ViewModels", "MainWindowViewModel.ExplorerNavigation.cs"));
        var shellNavigation = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "MainWindow.WorkspaceFilesystem.cs"));

        Assert.Contains("ExplorerNavigationRoots", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ExplorerQuickLocation", mainXaml, StringComparison.Ordinal);
        Assert.Contains("DockBackExplorerButton", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Binding IsExpanded, Mode=TwoWay", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Binding IsSelected, Mode=TwoWay", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("var dock = new Button", floatingWindow, StringComparison.Ordinal);
        Assert.Contains("DriveInfo.GetDrives()", navigation, StringComparison.Ordinal);
        Assert.Contains("VolumeLabel", navigation, StringComparison.Ordinal);
        Assert.Contains("remote.Roots", navigation, StringComparison.Ordinal);
        Assert.Contains("IsMeaningfulUnixStorageRoot", navigation, StringComparison.Ordinal);
        Assert.Contains("file.Length", navigation, StringComparison.Ordinal);
        Assert.Contains("root.IsExpanded = true", navigation, StringComparison.Ordinal);
        Assert.Contains("RemoteFilesystemAsync", viewModelNavigation, StringComparison.Ordinal);
        Assert.Contains("SelectedExplorerNavigationLocation", viewModelNavigation, StringComparison.Ordinal);
        Assert.Contains("ExplorerFolderColumn.ActualWidth", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("_lastExplorerFolderWidth = ExplorerFolderColumn.ActualWidth", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("ExplorerFolderSplitter_DragCompleted", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("!_explorerFolderWidthUserSized", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("_explorerFolderWidthUserSized = true", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("IsSynchronizingExplorerNavigationSelection: false", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("ExplorerNavigationTree_Collapsed", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("pendingLoad.WaitAsync(token)", navigation, StringComparison.Ordinal);
        Assert.Contains("SetLoadFailed", navigation, StringComparison.Ordinal);
        Assert.DoesNotContain("ExplorerQuickLocationDisplayText", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding DisplayName}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("_explorerNameColumnUserSized", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("ExplorerPaneBorder.ActualWidth >= 420", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("ExplorerPaneBorder.ActualWidth >= 680", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("calculatedNameWidth, 360", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("_explorerModifiedColumnWidth", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Auto\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("CanExplorerPaste => CanPasteWorkspaceItem && IsExplorerListingCurrent && IsExplorerBrowsePathWithinWorkspace", File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.UI", "ViewModels", "MainWindowViewModel.Explorer.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void ExplorerSizeMetadataRemainsTypedAndUnknownValuesStayExplicit()
    {
        var shellNavigation = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.Shell", "MainWindow.WorkspaceFilesystem.cs"));
        var controller = File.ReadAllText(GetRepositoryPath("PS7ScriptDesk.UI", "ViewModels", "ExplorerNavigationController.cs"));
        var converter = new PS7ScriptDesk.Shell.Features.Explorer.ExplorerSizeConverter();

        Assert.Contains("nameof(PS7ScriptDesk.Application.Interfaces.FilesystemItem.Length)", shellNavigation, StringComparison.Ordinal);
        Assert.Contains("entry is FileInfo file && file.Exists ? file.Length : null", controller, StringComparison.Ordinal);
        Assert.Equal("—", converter.Convert(
            new PS7ScriptDesk.Application.Interfaces.FilesystemItem("unknown.bin", "unknown.bin", false, null, null, null, null),
            typeof(string), null!, CultureInfo.InvariantCulture));
    }

    public static IEnumerable<object[]> ThemeFileNames() => ThemeFiles.Select(themeFile => new object[] { themeFile });

    private static Dictionary<string, Rgb> LoadBrushColors(string relativePath)
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var document = XDocument.Load(GetRepositoryPath(relativePath));

        return document
            .Descendants(presentation + "SolidColorBrush")
            .Select(element => new
            {
                Key = (string?)element.Attribute(xaml + "Key"),
                Color = (string?)element.Attribute("Color")
            })
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && IsHexColor(entry.Color))
            .ToDictionary(entry => entry.Key!, entry => ParseColor(entry.Color!), StringComparer.Ordinal);
    }

    private static bool IsHexColor(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), "^#[0-9A-Fa-f]{6}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static Rgb ParseColor(string value)
    {
        var color = value.TrimStart('#');
        Assert.Equal(6, color.Length);
        return new Rgb(
            byte.Parse(color[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(color[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(color[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private static double GetContrastRatio(Rgb left, Rgb right)
    {
        var leftLuminance = GetRelativeLuminance(left);
        var rightLuminance = GetRelativeLuminance(right);
        var lighter = Math.Max(leftLuminance, rightLuminance);
        var darker = Math.Min(leftLuminance, rightLuminance);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double GetRelativeLuminance(Rgb color)
    {
        static double Convert(byte channel)
        {
            var normalized = channel / 255d;
            return normalized <= 0.03928
                ? normalized / 12.92
                : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Convert(color.Red) + 0.7152 * Convert(color.Green) + 0.0722 * Convert(color.Blue);
    }

    private static string GetRepositoryPath(params string[] pathParts) => Path.Combine(FindRepositoryRoot(), Path.Combine(pathParts));

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PS7ScriptDesk.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the PowerShellStudio repository root.");
    }

    private readonly record struct Rgb(byte Red, byte Green, byte Blue);
}
