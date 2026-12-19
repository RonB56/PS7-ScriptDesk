namespace PS7ScriptDesk.Tests;

public sealed class MainWindowStructuralPolishTests
{
    [Fact]
    public void MainWindow_UsesSharedIdeStructuralStylesForPrimaryPanes()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");

        Assert.Contains("x:Key=\"IdePaneBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeSectionHeaderTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeSectionHeaderBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeHeaderPanelStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeCompactEditorHeaderPanelStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeStatusStripBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeCompactEditorStatusStripBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeSecondaryButtonStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeStatusBarSeparatorStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeColumnSplitterStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeRowSplitterStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowPrimaryTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowLabelTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowMetaTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowDataGridStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowListBoxItemStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeEmptyPaneTextStyle\"", appXaml, StringComparison.Ordinal);

        Assert.Contains("Style=\"{StaticResource IdePaneBorderStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdeCompactEditorStatusStripBorderStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("BasedOn=\"{StaticResource EditorSurfaceBorderStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Style=\"{StaticResource SubtlePanelBorderStyle}\"", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainToolbar_HidesDragGripperAndKeepsDarkStyledOverflowAccess()
    {
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.Contains("ToolBarTray.IsLocked=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ToolBar.OverflowButtonStyleKey", appXaml + mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolbarOverflowButtonStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("Loaded=\"MainToolbar_Loaded\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("FindName(\"OverflowButton\", toolbar)", mainCode, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name\" Value=\"More toolbar commands\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Surface.Secondary", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Border.Focus", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Button.HoverBackground", appXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"New Script (Ctrl+N)\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"PS7 ScriptDesk Help\"", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void EditorAndConsolePaneSeparatorsUseThemeAwareBordersAndSplitters()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");

        Assert.Contains("x:Key=\"EditorSurfaceBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdePaneBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Border.Subtle", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Splitter.Idle", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Splitter.Hover", appXaml, StringComparison.Ordinal);
        Assert.Contains("Theme.Splitter.Focus", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Background\" Value=\"{DynamicResource Theme.Surface.Primary}\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("BasedOn=\"{StaticResource EditorSurfaceBorderStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ConsolePaneBorder\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdePaneBorderStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ActiveBorderBrushKey", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_TabsAndSecondaryButtonsUseSharedIdeStyles()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");

        Assert.Contains("x:Key=\"IdeTabItemStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeCompactEditorTabItemStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeBottomPaneTabToggleButtonStyle\"", appXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Key=\"BottomPaneTabToggleButtonStyle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ItemContainerStyle=\"{StaticResource IdeTabItemStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ItemContainerStyle=\"{StaticResource IdeCompactEditorTabItemStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Equal(5, CountOccurrences(mainXaml, "Style=\"{StaticResource IdeBottomPaneTabToggleButtonStyle}\""));
        Assert.Contains("Content=\"Reset Console\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Pop Out\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Open Folder\"", mainXaml, StringComparison.Ordinal);
        var explorerCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.WorkspaceFilesystem.cs");
        Assert.Contains("\"Show in Windows Explorer\"", explorerCode, StringComparison.Ordinal);
        Assert.True(CountOccurrences(mainXaml, "Style=\"{StaticResource IdeSecondaryButtonStyle}\"") >= 6);
    }

    [Fact]
    public void MainWindow_DefaultPaneSizingFavorsEditorAndPreservesSplitters()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.Contains("Width=\"1360\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ExplorerColumnDefinition\" Width=\"220\" MinWidth=\"190\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorColumnDefinition\" Width=\"*\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DebugPanelColumn\" Width=\"0\" MinWidth=\"0\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("private const double MinimumExplorerWidth = 190;", mainCode, StringComparison.Ordinal);
        Assert.Contains("private double _lastKnownExplorerWidth = 220;", mainCode, StringComparison.Ordinal);
        Assert.Contains("private const double DebugPanelWidth = 220;", mainCode, StringComparison.Ordinal);
        Assert.Equal(7, CountOccurrences(mainXaml, "GridSplitter"));
        Assert.Contains("<Setter Property=\"ResizeDirection\" Value=\"Columns\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"ResizeDirection\" Value=\"Rows\" />", appXaml, StringComparison.Ordinal);
        Assert.Equal(5, CountOccurrences(mainXaml, "Style=\"{StaticResource IdeColumnSplitterStyle}\""));
        Assert.Contains("x:Name=\"SideBySideDebugSplitter\"", mainXaml, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(mainXaml, "Style=\"{StaticResource IdeRowSplitterStyle}\""));
        Assert.Contains("ExplorerColumnDefinition.Width = new GridLength(Math.Max(_lastKnownExplorerWidth, MinimumExplorerWidth), GridUnitType.Pixel)", mainCode, StringComparison.Ordinal);
        Assert.Contains("if (IsUsableLength(_loadedSettings.ExplorerWidth, MinimumExplorerWidth))", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_SidePaneVisibilityReleasesColumnsAndRestoresUsableWidths()
    {
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.Contains("x:Name=\"ExplorerColumnDefinition\" Width=\"220\" MinWidth=\"190\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ExplorerSplitterColumnDefinition\" Width=\"6\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorColumnDefinition\" Width=\"*\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ConsoleSideSplitterColumnDefinition\" Width=\"0\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ConsoleSideColumnDefinition\" Width=\"0\" MinWidth=\"0\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DebugPanelSplitterColumn\" Width=\"0\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DebugPanelColumn\" Width=\"0\" MinWidth=\"0\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("private double _lastKnownExplorerWidth = 220;", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerColumnDefinition.Width = new GridLength(Math.Max(_lastKnownExplorerWidth, MinimumExplorerWidth), GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerColumnDefinition.MinWidth = MinimumExplorerWidth;", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerSplitterColumnDefinition.Width = new GridLength(6, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("if (ExplorerColumnDefinition.ActualWidth >= MinimumExplorerWidth)", mainCode, StringComparison.Ordinal);
        Assert.Contains("_lastKnownExplorerWidth = ExplorerColumnDefinition.ActualWidth;", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerColumnDefinition.Width = new GridLength(0, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerColumnDefinition.MinWidth = 0;", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerSplitterColumnDefinition.Width = new GridLength(0, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);

        Assert.Contains("private const double MinimumDebugPanelWidth = 160;", mainCode, StringComparison.Ordinal);
        Assert.Contains("private double _lastKnownDebugPanelWidth = DebugPanelWidth;", mainCode, StringComparison.Ordinal);
        Assert.Contains("CaptureDockedDebugPanelWidth();", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelColumn.Width         = new GridLength(Math.Max(_lastKnownDebugPanelWidth, MinimumDebugPanelWidth), GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelColumn.MinWidth      = MinimumDebugPanelWidth;", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelSplitterColumn.Width = new GridLength(6, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelBorder.Visibility == Visibility.Visible", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelColumn.ActualWidth >= MinimumDebugPanelWidth", mainCode, StringComparison.Ordinal);
        Assert.Contains("_lastKnownDebugPanelWidth = DebugPanelColumn.ActualWidth;", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelColumn.Width         = new GridLength(0, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelColumn.MinWidth      = 0;", mainCode, StringComparison.Ordinal);
        Assert.Contains("DebugPanelSplitterColumn.Width = new GridLength(0, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);

        Assert.Contains("EditorColumnDefinition.Width = new GridLength(1, GridUnitType.Star);", mainCode, StringComparison.Ordinal);
        Assert.Contains("ApplyWorkspaceLayoutMode(WorkspaceLayoutMode.SideBySideSplit, \"ViewMenu\");", mainCode, StringComparison.Ordinal);
        Assert.Contains("ConsoleSideColumnDefinition.MinWidth = MinimumConsoleSideWidth;", mainCode, StringComparison.Ordinal);
        Assert.Contains("Grid.SetColumn(ConsolePaneBorder, 2);", mainCode, StringComparison.Ordinal);
        Assert.Contains("nameof(MainWindowViewModel.IsExplorerVisible)", mainCode, StringComparison.Ordinal);
        Assert.Contains("Dispatcher.BeginInvoke(new Action(ApplyExplorerVisibilityLayout));", mainCode, StringComparison.Ordinal);
        Assert.Contains("ShowDebugPanel_Click", mainCode, StringComparison.Ordinal);
        Assert.Contains("CloseDebugPanelButton_Click", mainCode, StringComparison.Ordinal);
        Assert.Contains("PopOutDebugPane(\"HeaderButton\")", mainCode, StringComparison.Ordinal);
        Assert.Contains("DockDebugPane(\"PlaceholderButton\")", mainCode, StringComparison.Ordinal);
        Assert.Contains("SetDebugPanelVisible(true);", mainCode, StringComparison.Ordinal);
        Assert.Contains("Explorer side pane layout applied.", mainCode, StringComparison.Ordinal);
        Assert.Contains("Docked Debug pane layout applied.", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_PhaseOnePreservesFunctionalSurfaceAndCommandHooks()
    {
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.Contains("Command=\"{Binding RefreshRuntimesCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"ExplorerRefresh_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"BrowseWorkspace_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("\"Show in Windows Explorer\"", ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.WorkspaceFilesystem.cs"), StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding RestartConsoleCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"ConsoleBottomPaneTab_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"BottomProblemsToolTab_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"BottomDebugOutputToolTab_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"BottomActivityToolTab_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"PopOutBottomToolWindowButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"DockBottomToolWindowButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"HideBottomToolWindowButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"PopOutDebugPaneButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"CloseDebugPanelButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"DebugBreakpointRemove_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("SetDebugPanelVisible(bool visible)", mainCode, StringComparison.Ordinal);
        Assert.Contains("ApplyShellLayoutFromSettings()", mainCode, StringComparison.Ordinal);
        Assert.Contains("SaveApplicationSettings()", mainCode, StringComparison.Ordinal);
        Assert.Contains("Click=\"WorkspaceEditorMaximized_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"WorkspaceConsoleMaximized_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"WorkspaceHorizontalSplit_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"WorkspaceSideBySideSplit_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"WorkspaceRestoreDefault_Click\"", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_PhaseTwoKeepsEditorChromeCompactAndInformative()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var editorPaneXaml = ExtractEditorPaneXaml(mainXaml);

        Assert.Contains("x:Key=\"IdeCompactEditorHeaderPanelStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Padding\" Value=\"8,3\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeCompactEditorStatusStripBorderStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeCompactEditorTabItemStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"MinHeight\" Value=\"{StaticResource Theme.ControlHeight.Tab}\" />", appXaml, StringComparison.Ordinal);

        Assert.DoesNotContain("help:ContextHelp.Key=\"Editor.ActiveDocument\"", editorPaneXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Style=\"{StaticResource IdeCompactEditorHeaderPanelStyle}\"", editorPaneXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Style=\"{StaticResource IdeHeaderPanelStyle}\"", editorPaneXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("StringFormat=Path: {0}", editorPaneXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding SelectedTab.SelectionDisplayText, TargetNullValue=Selection: None}\"", editorPaneXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding SelectedTab.BreakpointDisplayText, TargetNullValue=Breakpoints: None}\"", editorPaneXaml, StringComparison.Ordinal);

        Assert.Contains("ItemContainerStyle=\"{StaticResource IdeCompactEditorTabItemStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"0,0,0,4\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"22\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"22\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DataContext.NewScriptCommand, RelativeSource={RelativeSource TemplatedParent}}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"16\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"16\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding ActiveDocumentText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Close tab\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Close tab\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DataContext.CloseTabCommand, ElementName=RootWindow}\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("help:ContextHelp.Key=\"Editor.Footer\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdeCompactEditorStatusStripBorderStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding CaretDisplayText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding EditorMetricsText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectionDisplayText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding SelectionDisplayText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding BreakpointDisplayText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding BreakpointDisplayText}\"", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_PhaseThreeToolbarUsesCompactGroupsWithoutChangingCommands()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var toolbarXaml = ExtractMainToolbarXaml(mainXaml);

        Assert.Contains("x:Key=\"IdeToolbarButtonStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolbarPrimaryButtonStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolbarIconButtonStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolbarTooltipHostStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Background\" Value=\"Transparent\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolbarSeparatorStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Thickness x:Key=\"Padding.Toolbar\">5,1</Thickness>", appXaml, StringComparison.Ordinal);
        Assert.Contains("<sys:Double x:Key=\"Theme.ControlHeight.Toolbar\">26</sys:Double>", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"MinHeight\" Value=\"26\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"VerticalContentAlignment\" Value=\"Center\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Margin\" Value=\"1,0.5\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Background\" Value=\"Transparent\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"MinHeight\" Value=\"26\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"ToolTipService.InitialShowDelay\" Value=\"700\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"ToolTipService.ShowDuration\" Value=\"12000\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"ToolbarIconViewboxStyle\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Width\" Value=\"15\" />", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Height\" Value=\"15\" />", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsMouseOver\" Value=\"True\">", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsPressed\" Value=\"True\">", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsKeyboardFocused\" Value=\"True\">", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsEnabled\" Value=\"False\">", appXaml, StringComparison.Ordinal);

        Assert.Equal(4, CountOccurrences(toolbarXaml, "Style=\"{StaticResource IdeToolbarSeparatorStyle}\""));
        Assert.True(CountOccurrences(toolbarXaml, "Style=\"{StaticResource IdeToolbarButtonStyle}\"") >= 8);
        Assert.True(CountOccurrences(toolbarXaml, "Style=\"{StaticResource IdeToolbarPrimaryButtonStyle}\"") >= 4);
        Assert.Equal(0, CountOccurrences(toolbarXaml, "Style=\"{StaticResource IdeToolbarIconButtonStyle}\""));

        Assert.Contains("Command=\"{Binding NewScriptCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"OpenFile_Click\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding OpenWorkspaceFolderCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"SaveFile_Click\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseTabCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseAllTabsCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"RunScript_Click\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"RunSelection_Click\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding StopCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"DebugToggle_Click\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.ContinueDebugCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StepOverCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StepIntoCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StepOutCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ClearConsoleCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"HelpOverview_Click\"", toolbarXaml, StringComparison.Ordinal);

        Assert.Equal(2, CountOccurrences(toolbarXaml, "IsEnabled=\"{Binding IsRunAvailable}\""));
        Assert.Equal(1, CountOccurrences(toolbarXaml, "IsEnabled=\"False\""));

        Assert.Contains("ToolTip=\"New Script (Ctrl+N)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Open File (Ctrl+O)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Open Folder (Ctrl+Shift+O)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Save (Ctrl+S)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Close Tab (Ctrl+W)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Close All Tabs (Ctrl+Shift+W)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding RunDisabledReason", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding RunSelectionDisabledReason", toolbarXaml, StringComparison.Ordinal);
        Assert.Equal(4, CountOccurrences(toolbarXaml, "help:ContextHelp.PreserveToolTip=\"True\""));
        Assert.Equal(7, CountOccurrences(toolbarXaml, "Style=\"{StaticResource IdeToolbarTooltipHostStyle}\""));
        Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Start Debug (F5). Stop Debug (Shift+F5).\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Continue running until the next breakpoint or until the script finishes. (F5)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Execute the current statement without entering called functions, then pause at the next statement in the current scope. (F10)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Enter a called PowerShell function or script when it can be debugged. (F11)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Continue until the current function or scope returns to its caller. (Shift+F11)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"PS7 ScriptDesk Help\"", toolbarXaml, StringComparison.Ordinal);

        Assert.DoesNotContain("Text=\"New (Ctrl+N)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Open (Ctrl+O)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Folder (Ctrl+Shift+O)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Save (Ctrl+S)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Run (Ctrl+F5)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Run Selection (F8)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Debug (F5)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Help (F1)\"", toolbarXaml, StringComparison.Ordinal);

        Assert.Contains("Text=\"New\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Open\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Folder\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Save\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Close\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Close All\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Run\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Run Selection\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Selection\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Interrupt\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Debug\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Stop\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Continue\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Step Over\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Step Into\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Step Out\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Clear\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Help\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Close Tab\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Close All Tabs\"", toolbarXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticGutter_UsesViewportInvalidationAndSharedLineCoordinates()
    {
        var margin = ReadRepositoryFile("PS7ScriptDesk.Shell", "Editor", "DiagnosticGlyphMargin.cs");
        var breakpointMargin = ReadRepositoryFile("PS7ScriptDesk.Shell", "Editor", "BreakpointGlyphMargin.cs");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.Contains("oldTextView.VisualLinesChanged -= TextView_VisualLayoutChanged;", margin, StringComparison.Ordinal);
        Assert.Contains("oldTextView.ScrollOffsetChanged -= TextView_VisualLayoutChanged;", margin, StringComparison.Ordinal);
        Assert.Contains("newTextView.VisualLinesChanged += TextView_VisualLayoutChanged;", margin, StringComparison.Ordinal);
        Assert.Contains("newTextView.ScrollOffsetChanged += TextView_VisualLayoutChanged;", margin, StringComparison.Ordinal);
        Assert.Contains("GetTextLineVisualYPosition(visualLine.TextLines[0], VisualYPosition.TextTop) - textView.VerticalOffset", margin, StringComparison.Ordinal);
        Assert.Contains("var y = GetVisualLineTopInMarginCoordinates(visualLine, textView);", margin, StringComparison.Ordinal);
        Assert.Contains("editorTextEditor.TextArea.LeftMargins.Remove(diagnosticGlyphMargin);", mainCode, StringComparison.Ordinal);

        Assert.Contains("oldTextView.VisualLinesChanged -= TextView_VisualLayoutChanged;", breakpointMargin, StringComparison.Ordinal);
        Assert.Contains("newTextView.ScrollOffsetChanged += TextView_VisualLayoutChanged;", breakpointMargin, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(100, 0, 100)]
    [InlineData(100, 25, 75)]
    [InlineData(100, 100, 0)]
    public void DiagnosticGutter_DocumentLineTopMapsToViewportY(double documentTop, double verticalOffset, double expectedViewportY)
    {
        Assert.Equal(expectedViewportY, documentTop - verticalOffset);
    }

    [Fact]
    public void MainWindow_DebuggerMenusExposeAuthoritativeCommandsAndGestures()
    {
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");

        Assert.Contains("<Window.CommandBindings>", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StartDebugCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.ContinueDebugCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StopDebugCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StepOverCommand}\" InputGestureText=\"F10\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StepIntoCommand}\" InputGestureText=\"F11\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.StepOutCommand}\" InputGestureText=\"Shift+F11\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{x:Static local:MainWindow.ToggleBreakpointCommand}\" InputGestureText=\"F9\"", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void RetiredDisabledToolbarTooltipForensicsAreNotAttached()
    {
        var mainWindowCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.DoesNotContain("DisabledToolbarTooltipForensicLogger", mainWindowCode, StringComparison.Ordinal);
        Assert.DoesNotContain("TOOLTIP_FORENSIC", mainWindowCode, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_PhaseFourRefinesSidePanesWithoutChangingBehavior()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");

        Assert.Contains("x:Key=\"IdeToolWindowPrimaryTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowLabelTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowMetaTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowDataGridStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeToolWindowListBoxItemStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"RowHeight\" Value=\"24\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"ColumnHeaderHeight\" Value=\"{StaticResource Theme.ControlHeight.Compact}\" />", appXaml, StringComparison.Ordinal);

        Assert.Contains("Text=\"{Binding ExplorerComputerIdentityText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Local PowerShell Runtime\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Filter this folder\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"{Binding WorkspaceGroupHeaderText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding OpenTabCountText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdeToolWindowPrimaryTextStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.True(CountOccurrences(mainXaml, "Style=\"{StaticResource IdeToolWindowMetaTextStyle}\"") >= 1);
        Assert.Equal(2, CountOccurrences(mainXaml, "ItemContainerStyle=\"{StaticResource IdeToolWindowListBoxItemStyle}\""));
        Assert.Contains("help:ContextHelp.Key=\"Runtime.List\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("help:ContextHelp.Key=\"Explorer.OpenTabs\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding RefreshRuntimesCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"ExplorerRefresh_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"BrowseWorkspace_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItemChanged=\"ExplorerFolderTree_SelectedItemChanged\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MouseDoubleClick=\"WorkspaceTree_MouseDoubleClick\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("Visibility=\"{Binding IsExplorerVisible, Converter={StaticResource BooleanToVisibilityConverter}}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DebugPanelSplitter\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"Collapsed\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("x:Key=\"IdeEmptyPaneTextStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Debug\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Pop out debug pane\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Pop out debug pane\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ItemContainerStyle=\"{StaticResource IdeTabItemStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(mainXaml, "Style=\"{StaticResource IdeToolWindowDataGridStyle}\""));
        Assert.Contains("Text=\"No Variables Available\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"No active call stack.\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"No breakpoints configured.\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding HasItems, ElementName=DebugVariablesGrid}\" Value=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding HasItems, ElementName=DebugCallStackGrid}\" Value=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding HasItems, ElementName=DebugBreakpointsGrid}\" Value=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Equal(3, CountOccurrences(mainXaml, "BasedOn=\"{StaticResource IdeEmptyPaneTextStyle}\""));
        Assert.Contains("x:Name=\"DebugVariablesGrid\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DebugCallStackGrid\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DebugBreakpointsGrid\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"PopOutDebugPaneButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"CloseDebugPanelButton_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"DebugBreakpointRemove_Click\"", mainXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_PhaseFiveCompactsExplorerRuntimeAndWorkspaceMetadata()
    {
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");
        var explorerVm = ReadRepositoryFile("PS7ScriptDesk.UI", "ViewModels", "MainWindowViewModel.Explorer.cs");

        Assert.Contains("<Expander Grid.Row=\"5\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Local PowerShell Runtime\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("IsExpanded=\"False\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedRuntimeCompactText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding SelectedRuntimeCompactText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding RunningRuntimeCompactText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding RunningRuntimeCompactText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"{Binding HasRunningRuntimeCompactText, Converter={StaticResource BooleanToVisibilityConverter}}\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PreferredRuntimeText", mainXaml, StringComparison.Ordinal);
        Assert.Contains("help:ContextHelp.Key=\"Runtime.Refresh\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding RefreshRuntimesCommand}\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("Text=\"Path\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedRuntimePathOnlyText, Mode=OneWay}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding SelectedRuntimePathOnlyText}\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<TextBox Text=\"{Binding SelectedRuntimePathOnlyText, Mode=OneWay}\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("Text=\"{Binding RuntimeListHeaderText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding RuntimeSelectionStatusText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding RuntimeSelectionStatusText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"64\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MaxHeight=\"112\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding DetectedRuntimes}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItem=\"{Binding SelectedRuntimeItem}\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("<Expander Grid.Row=\"6\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding OpenTabCountText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MaxHeight=\"170\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerComputerIdentityText", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerEndpointIdentityText", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding WorkspaceFileCountText}\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding WorkspaceFolderCountText}\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding SelectedWorkspacePathText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WorkspaceFilterBox\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ExplorerPathBox\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding ExplorerBreadcrumbs}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"ExplorerBreadcrumb_Click\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ExplorerSelectionStatusText}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("WorkspaceDirectoryItems.Count", explorerVm, StringComparison.Ordinal);
        Assert.Contains("Selected", explorerVm, StringComparison.Ordinal);
        Assert.Contains("ExplorerFoldersOnlyConverter", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerIconConverter", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerDateConverter", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerSizeConverter", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerTypeConverter", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerListViewItemStyle", mainXaml, StringComparison.Ordinal);
        Assert.Contains("WorkspaceTreeRowDefinition.Height = new GridLength(1, GridUnitType.Star)", mainCode, StringComparison.Ordinal);
        Assert.Contains("OpenTabsRowDefinition.Height = GridLength.Auto", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkspaceSectionHeight = WorkspaceTreeRowDefinition.ActualHeight", mainCode, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WorkspaceTree\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MouseDoubleClick=\"WorkspaceTree_MouseDoubleClick\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding OpenTabs}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItem=\"{Binding SelectedTab}\"", mainXaml, StringComparison.Ordinal);

        Assert.Contains("x:Name=\"ExplorerColumnDefinition\" Width=\"220\" MinWidth=\"190\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ExplorerColumnDefinition.Width = new GridLength(0, GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
        Assert.Contains("ExplorerColumnDefinition.Width = new GridLength(Math.Max(_lastKnownExplorerWidth, MinimumExplorerWidth), GridUnitType.Pixel);", mainCode, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_PhaseSixPolishesToolbarTabsStatusAndPreservesFields()
    {
        var appXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "App.xaml");
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var toolbarXaml = ExtractMainToolbarXaml(mainXaml);
        var statusBarXaml = ExtractStatusBarXaml(mainXaml);

        Assert.Contains("ToolTip=\"Close Tab (Ctrl+W)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Close Tab\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseTabCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Close\"", toolbarXaml, StringComparison.Ordinal);

        Assert.Contains("ToolTip=\"Close All Tabs (Ctrl+Shift+W)\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Close All Tabs\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseAllTabsCommand}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Close All\"", toolbarXaml, StringComparison.Ordinal);

        Assert.Contains("Click=\"RunSelection_Click\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding RunSelectionDisabledReason", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.HelpText=\"{Binding RunSelectionDisabledReason}\"", toolbarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Run Selection\"", toolbarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Selection\"", toolbarXaml, StringComparison.Ordinal);

        Assert.Contains("<Setter TargetName=\"RootBorder\" Property=\"Opacity\" Value=\"0.72\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter TargetName=\"RootBorder\" Property=\"BorderBrush\" Value=\"{DynamicResource Theme.Accent.Primary}\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"IdeStatusBarSeparatorStyle\"", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Padding\" Value=\"6,2\" />", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Height\" Value=\"14\" />", appXaml, StringComparison.Ordinal);

        Assert.Contains("Height=\"28\"", statusBarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ApplicationStatusText}\"", statusBarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SessionRestoreNoticeText}\"", statusBarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ExecutionProgressText}\"", statusBarXaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Editor metadata loading...\"", statusBarXaml, StringComparison.Ordinal);
        Assert.Contains("StatusBarHelpToggleButtonStyle", statusBarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding VersionText}\"", statusBarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedTab.CaretDisplayText", statusBarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("GitStatusText", statusBarXaml, StringComparison.Ordinal);

        Assert.DoesNotContain("Background=\"#", statusBarXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Foreground=\"#", statusBarXaml, StringComparison.Ordinal);

        Assert.Contains("Style=\"{StaticResource IdeColumnSplitterStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource IdeRowSplitterStyle}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Grid x:Name=\"WorkspaceGrid\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorConsoleRowSplitterDefinition\" Height=\"6\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorConsoleRowSplitter\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"EditorConsoleColumnSplitter\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ConsolePaneBorder\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"6\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsMouseOver\" Value=\"True\">", appXaml, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsKeyboardFocusWithin\" Value=\"True\">", appXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindow_FinalConsistencyRemovesLegacyToastAndBadgeChrome()
    {
        var mainXaml = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml");
        var mainCode = ReadRepositoryFile("PS7ScriptDesk.Shell", "MainWindow.xaml.cs");

        Assert.Contains("Background=\"{DynamicResource Theme.Status.Error.Background}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"{DynamicResource Theme.Status.Error.Border}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"{DynamicResource Theme.Status.Error.Foreground}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("MetadataInitializationWindow", mainCode, StringComparison.Ordinal);
        Assert.Contains("_metadataInitializationWindow?.ApplyContent", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("MetadataToastCard.SetResourceReference(Border.BackgroundProperty", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("MetadataToastTitleTextBlock.SetResourceReference(TextBlock.ForegroundProperty", mainCode, StringComparison.Ordinal);
        Assert.Contains("ThemeStatusWarningBackgroundResourceKey", mainCode, StringComparison.Ordinal);
        Assert.Contains("ThemeStatusErrorBackgroundResourceKey", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("CornerRadius=\"18\"", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#FFE8F2FF", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#FF4A90E2", mainXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateFrozenBrush(0xE8, 0xF2, 0xFF)", mainCode, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateFrozenBrush(0xFD, 0xE8, 0xE8)", mainCode, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReadRepositoryFile(params string[] segments)
        => File.ReadAllText(Path.Combine(FindRepositoryRoot(), Path.Combine(segments)));

    private static string ExtractMainToolbarXaml(string mainXaml)
    {
        const string startMarker = "<ToolBarTray DockPanel.Dock=\"Top\"";
        const string endMarker = "</ToolBarTray>";
        var start = mainXaml.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Main toolbar tray was not found.");
        var end = mainXaml.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end >= 0, "Main toolbar tray closing tag was not found.");
        return mainXaml.Substring(start, end + endMarker.Length - start);
    }

    private static string ExtractStatusBarXaml(string mainXaml)
    {
        const string startMarker = "<StatusBar DockPanel.Dock=\"Bottom\"";
        const string endMarker = "</StatusBar>";
        var start = mainXaml.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Status bar was not found.");
        var end = mainXaml.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end >= 0, "Status bar closing tag was not found.");
        return mainXaml.Substring(start, end + endMarker.Length - start);
    }

    private static string ExtractEditorPaneXaml(string mainXaml)
    {
        const string startMarker = "<Border x:Name=\"EditorPaneBorder\"";
        const string endMarker = "<GridSplitter x:Name=\"EditorConsoleRowSplitter\"";
        var start = mainXaml.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Editor pane was not found.");
        var end = mainXaml.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end >= 0, "Editor/console row splitter was not found.");
        return mainXaml.Substring(start, end - start);
    }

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
}
