using System.Collections.Generic;

namespace PS7ScriptDesk.Domain.Models
{
    public class ApplicationSettings
    {
        public double? WindowWidth { get; set; }

        public double? WindowHeight { get; set; }

        public double? WindowLeft { get; set; }

        public double? WindowTop { get; set; }

        public bool StartMaximized { get; set; }

        public bool IsExplorerVisible { get; set; }

        public List<RemoteComputer> RemoteComputers { get; set; } = new();

        /// <summary>Whether new interactive PSES sessions load native PowerShell profiles.</summary>
        public bool LoadProfilesAtStartup { get; set; }

        public double? ExplorerWidth { get; set; }

        public double? ConsoleHeight { get; set; }

        public double? ConsoleSideWidth { get; set; }

        public string? WorkspaceLayoutMode { get; set; } = "HorizontalSplit";

        public bool IsBottomToolWindowVisible { get; set; }

        public bool IsBottomToolWindowFloating { get; set; }

        public string? SelectedBottomToolTab { get; set; } = "Problems";

        public double? DockedBottomToolWindowHeight { get; set; }

        public double? BottomToolWindowWidth { get; set; }

        public double? BottomToolWindowHeight { get; set; }

        public double? BottomToolWindowLeft { get; set; }

        public double? BottomToolWindowTop { get; set; }

        public bool? IsSourceControlVisible { get; set; }

        public bool? IsSourceControlFloating { get; set; }

        public double? SourceControlWindowWidth { get; set; }

        public double? SourceControlWindowHeight { get; set; }

        public double? SourceControlWindowLeft { get; set; }

        public double? SourceControlWindowTop { get; set; }

        public double? WorkspaceSectionHeight { get; set; }

        public double? OpenTabsSectionHeight { get; set; }

        public bool IsExplorerFloating { get; set; }
        public double? ExplorerWindowWidth { get; set; }
        public double? ExplorerWindowHeight { get; set; }
        public double? ExplorerWindowLeft { get; set; }
        public double? ExplorerWindowTop { get; set; }

        public double? DebugPaneWindowWidth { get; set; }

        public double? DebugPaneWindowHeight { get; set; }

        public double? DebugPaneWindowLeft { get; set; }

        public double? DebugPaneWindowTop { get; set; }

        public bool IsDebugPanelVisible { get; set; }

        public double? DockedDebugPanelWidth { get; set; }

        public string? LastWorkspaceFolderPath { get; set; }

        /// <summary>Last successfully browsed local Explorer directory, independent of workspace admission.</summary>
        public string? LastLocalExplorerPath { get; set; }

        /// <summary>Last successfully browsed Explorer directory for each authenticated remote endpoint/principal.</summary>
        public List<RemoteDocumentIdentity> RemoteExplorerLocations { get; set; } = new();

        public string? SelectedRuntimeExecutablePath { get; set; }

        /// <summary>Whether the manual PSScriptAnalyzer command is enabled.</summary>
        public bool PSScriptAnalyzerEnabled { get; set; } = true;

        /// <summary>Severity filter passed to the bundled PSScriptAnalyzer worker.</summary>
        public string PSScriptAnalyzerSeverityFilter { get; set; } = "All";

        /// <summary>Whether PSScriptAnalyzer runs automatically after suitable edit pauses.</summary>
        public bool PSScriptAnalyzerAnalyzeWhileEditing { get; set; } = true;

        /// <summary>Whether PowerShell editors automatically indent on Enter. Null (unset) defaults to Off.</summary>
        public bool? AutomaticIndentationEnabled { get; set; }

        public string? SelectedTabFilePath { get; set; }

        public List<string> RecentFilePaths { get; set; } = new();
        public List<RemoteDocumentIdentity> RemoteRecentFiles { get; set; } = new();
        public List<RemoteDocumentIdentity> RemoteOpenDocuments { get; set; } = new();
        public RemoteDocumentIdentity? RemoteWorkspace { get; set; }

        public List<string> ReopenFilePaths { get; set; } = new();

        /// <summary>
        /// Rich restore information for the editor tabs that were open during the previous session.
        /// ReopenFilePaths is kept for backward compatibility with settings written by older versions.
        /// </summary>
        public List<OpenDocumentState> ReopenDocuments { get; set; } = new();

        /// <summary>Name of the active UI theme ("Dark", "Light", "IseBlue"). Null = default Dark.</summary>
        public string? Theme { get; set; } = "Dark";

        /// <summary>Editor font-size zoom level in points.  Null = default (13 pt).</summary>
        public double? EditorZoomLevel { get; set; }

        /// <summary>Application-wide interface scale percentage. Null = default (100%).</summary>
        public int? UiScalePercent { get; set; }

        /// <summary>Optional editor text-selection background color as a #RRGGBB value. Null = active theme default.</summary>
        public string? EditorSelectionBackgroundHex { get; set; }

        /// <summary>Optional editor current-line background color as a #RRGGBB value. Null = active theme default.</summary>
        public string? EditorCurrentLineBackgroundHex { get; set; }

        /// <summary>Whether selected editor text should force a high-contrast foreground instead of preserving syntax colors.</summary>
        public bool ForceHighContrastSelectedText { get; set; } = true;

        /// <summary>Whether Find/Replace text history may be persisted in application settings.</summary>
        public bool RememberFindReplaceHistory { get; set; }

        public List<string> FindReplaceFindHistory { get; set; } = new();

        public List<string> FindReplaceReplacementHistory { get; set; } = new();

        public bool FindReplaceMatchCase { get; set; }

        public bool FindReplaceWholeWord { get; set; }

        public bool FindReplaceUseRegex { get; set; }

        public bool FindReplaceWrapAround { get; set; } = true;

        public bool FindReplaceHighlightAll { get; set; }

        /// <summary>Whether Find/Replace is also available as an owned taskbar window.</summary>
        public bool FindReplacePinned { get; set; }

        public double? FindReplaceWindowWidth { get; set; }

        public double? FindReplaceWindowHeight { get; set; }

        public double? FindReplaceWindowLeft { get; set; }

        public double? FindReplaceWindowTop { get; set; }

        /// <summary>Whether contextual help UI is enabled across the shell.</summary>
        public bool IsContextHelpEnabled { get; set; }

        public bool IsDeveloperDiagnosticsEnabled { get; set; }

        public bool IsDeveloperDiagnosticsVerboseUiEnabled { get; set; } = true;

        public bool IsDeveloperDiagnosticsVerboseDebuggerEnabled { get; set; } = true;

        public bool IsDeveloperDiagnosticsVerboseTerminalEnabled { get; set; } = true;

        public bool IsDeveloperDiagnosticsVerboseEditorEnabled { get; set; } = true;

        public bool IsDeveloperDiagnosticsVerbosePowerShellExecutionEnabled { get; set; } = true;

        public int DeveloperDiagnosticsPreviewCharacterLimit { get; set; } = 300;

        public int DeveloperDiagnosticsRetentionHours { get; set; } = 72;

        public bool DeveloperDiagnosticsWriteJsonLines { get; set; } = true;

        public bool DeveloperDiagnosticsWriteReadableLog { get; set; } = true;

        /// <summary>Last stable Export as EXE choices. Script text and temporary paths are never stored here.</summary>
        public ExeExportConfiguration? LastExeExportConfiguration { get; set; }
    }
}
