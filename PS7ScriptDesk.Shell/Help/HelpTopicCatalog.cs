using System;
using System.Collections.Generic;
using System.Linq;
using PS7ScriptDesk.Application.Diagnostics;
using PS7ScriptDesk.Application.Utilities;

namespace PS7ScriptDesk.Shell.Help
{
    public static class HelpTopicCatalog
    {
        public const string OverviewKey = "App.Overview";

        private static readonly IReadOnlyList<HelpCategory> Categories = new[]
        {
            new HelpCategory("GettingStarted", "Getting Started", "Learn the main areas, context Help, and the first editing and run workflow."),
            new HelpCategory("FilesSaving", "Files & Saving", "Create, open, organize, save, and export scripts."),
            new HelpCategory("Editing", "Editing", "Use the editor, document tabs, diagnostics, and status information."),
            new HelpCategory("RunningScripts", "Running Scripts & Terminal", "Run code, work in the shared terminal session, and recover it when needed."),
            new HelpCategory("Debugging", "Debugging", "Set breakpoints, start debugging, and inspect paused state."),
            new HelpCategory("SearchNavigation", "Search & Navigation", "Find, replace, and move through the active document."),
            new HelpCategory("RuntimeIntelliSense", "Runtime & IntelliSense", "Select PowerShell, manage metadata, and understand completion."),
            new HelpCategory("SettingsAppearance", "Settings & Appearance", "Control layout, themes, zoom, and persisted shell state."),
            new HelpCategory("TroubleshootingSupport", "Troubleshooting & Support", "Find recovery guidance, logs, and support information."),
            new HelpCategory("Packaging", "Packaging & Version", "Understand EXE export, version display, and packaging-facing behavior.")
        };

        private static readonly IReadOnlyDictionary<string, HelpTopic> Topics = BuildTopics();
        private static readonly HashSet<string> LoggedMissingKeys = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> LoggedBrokenRelationships = new(StringComparer.OrdinalIgnoreCase);

        static HelpTopicCatalog()
        {
            ValidateTopicRelationships();
        }

        public static bool TryGet(string? key, out HelpTopic topic)
        {
            if (!string.IsNullOrWhiteSpace(key) && Topics.TryGetValue(key, out var resolvedTopic))
            {
                topic = resolvedTopic;
                return true;
            }

            topic = Topics[OverviewKey];
            return false;
        }

        public static HelpTopic Get(string? key, string? source = null)
        {
            if (TryGet(key, out var topic))
            {
                return topic;
            }

            LogMissingKey(key, source);
            return CreateMissingTopic(key);
        }

        public static IReadOnlyList<HelpTopic> GetRelatedTopics(HelpTopic topic)
        {
            if (topic.RelatedTopicKeys.Count == 0)
            {
                return Array.Empty<HelpTopic>();
            }

            var relatedTopics = new List<HelpTopic>();
            foreach (var key in topic.RelatedTopicKeys)
            {
                if (Topics.TryGetValue(key, out var relatedTopic))
                {
                    relatedTopics.Add(relatedTopic);
                }
            }

            return relatedTopics;
        }

        public static IReadOnlyList<HelpTopic> GetAllTopics()
        {
            return Topics.Values
                .OrderBy(static topic => topic.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static IReadOnlyList<HelpCategory> GetCategories()
        {
            return Categories;
        }

        public static IReadOnlyList<HelpTopic> GetTopicsForCategory(string? categoryKey)
        {
            return Topics.Values
                .Where(topic => string.Equals(topic.CategoryKey, categoryKey, StringComparison.OrdinalIgnoreCase))
                .OrderBy(static topic => topic.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static IReadOnlyList<HelpTopic> Search(string? searchText)
        {
            return Topics.Values
                .Where(topic => topic.MatchesSearch(searchText))
                .OrderBy(static topic => topic.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static IReadOnlyList<string> ValidateKeys(IEnumerable<string>? keys, string source)
        {
            if (keys is null)
            {
                return Array.Empty<string>();
            }

            var missingKeys = keys
                .Where(static key => !string.IsNullOrWhiteSpace(key))
                .Select(static key => key.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(static key => !Topics.ContainsKey(key))
                .ToArray();

            foreach (var key in missingKeys)
            {
                LogMissingKey(key, source);
            }

            return missingKeys;
        }

        private static IReadOnlyDictionary<string, HelpTopic> BuildTopics()
        {
            var topics = new Dictionary<string, HelpTopic>(StringComparer.OrdinalIgnoreCase)
            {
                ["App.Overview"] = Topic(
                    "App.Overview",
                    $"{ApplicationBranding.PublicName} help overview",
                    $"{ApplicationBranding.PublicName} is a Windows-only WPF PowerShell editor and live ConPTY terminal host with workspace browsing, diagnostics, runtime discovery, metadata-backed IntelliSense, and breakpoint-driven debugging.",
                    "Use this overview when you want the current app-level workflow before drilling into a specific panel or command.",
                    "The app keeps one shared interactive PowerShell session for terminal work, Run, and Run Selection. Session state carries forward until you interrupt or reset that console.",
                    Section("Suggested first workflow", true,
                        "Wait for runtime discovery to finish, then confirm the selected PowerShell runtime in the Explorer pane.",
                        "Open a folder if you want workspace navigation, or open one file if you only need a single script tab.",
                        "Edit in the AvalonEdit editor and watch the diagnostics panel and footer update as you type.",
                        "Use Ctrl+Space for manual completion and watch the metadata status badge if command metadata is still warming up.",
                        "Use Run to send the whole visible editor buffer to the shared live console, or Run Selection to send only highlighted text in the current scope.",
                        "Use Interrupt for Ctrl+C behavior or Reset Console when you need a fresh interactive session.",
                        "Use Debug when you want breakpoint pauses, stepping, variables, and call stack inspection."),
                    Section("Deep help discovery", false,
                        "Hover many controls to see quick help.",
                        "Press F1 for focused help. In the editor, F1 first tries command quick info at the caret and falls back to editor help when no quick-info topic is available.",
                        "Right-click many controls and choose 'What does this do?' for context help.",
                        "Use Help > Context Help or the toolbar Help button if you prefer an explicit command."),
                    Section("Main areas", false,
                        "Explorer: runtime picker, workspace filter, workspace tree, and the open-tabs list.",
                        "Editor: tab strip, document summary, code editor, diagnostics panel, and document footer.",
                        "Console: embedded xterm.js surface backed by a real PowerShell process through Windows ConPTY.",
                        "Debug: variables, call stack, and breakpoint management when the debug panel is shown."),
                    Section("Important behavior notes", false,
                        "Run and Run Selection do not require clean diagnostics. Diagnostics are advisory unless a different command explicitly blocks execution.",
                        "If a saved tab no longer matches the file on disk, Run and Debug use the visible editor content instead of silently executing stale disk content.",
                        "PowerShell command metadata loads in the background per runtime and can be refreshed or deleted from the Run menu.",
                        "There is no dedicated Settings dialog today. Layout, theme, zoom, selected runtime, reopened tabs, workspace path, and context-help enablement are persisted automatically."),
                    related: new[] { "Help.GettingStarted", "Explorer.Area", "Editor.Area", "Console.Area", "Debug.Area", "Editor.Metadata", "App.AdministratorMode", "Help.Troubleshooting", "Help.Packaging" }),

                ["Help.GettingStarted"] = Topic(
                    "Help.GettingStarted",
                    "Getting Started",
                    "A practical first-session guide to opening, editing, saving, running, and getting help for a PowerShell script.",
                    "Use it when you are new to PS7 ScriptDesk or want a quick route through the core workflow.",
                    "Run and Run Selection share the interactive Console session, while debugger-specific output is shown separately in Debug Output.",
                    Section("First session", true,
                        "Create a blank tab with New Script or open an existing script with File > Open.",
                        "Edit the script in the editor, then save it with Save or Save As when you want a file on disk.",
                        "Use Run Script to send the whole visible editor buffer to the shared PowerShell Console.",
                        "Use Run Selection to run highlighted text, or the current line when nothing is selected.",
                        "Read normal script output and prompts in Console. Debug sessions use the separate Debug Output bottom tab.",
                        "Use Interrupt for a running command that should stop; use Reset Console when you need a fresh PowerShell session."),
                    Section("Finding Help", false,
                        "Open Help Home from the Help menu or toolbar to browse categories and search every topic.",
                        "Press F1 outside the terminal for focused Help; the editor first tries command quick info at the caret.",
                        "Hover supported controls for quick guidance, or right-click many controls and choose What does this do?."),
                    Section("If something seems stuck", false,
                        "A GUI script, long startup task, or command waiting for input can run without new Console output. Check for its window or input request before interrupting it.",
                        "When the terminal owns keyboard focus, use Ctrl+Shift+F6 to return to the editor, or use the Help menu to open Help."),
                    Section("Administrator banner", false,
                        "If the Administrator Mode banner is visible, scripts launched from this elevated app session may have elevated rights. Use File > Open if Windows blocks drag-and-drop from ordinary File Explorer."),
                    related: new[] { "App.Overview", "Command.NewScript", "Command.OpenFile", "Command.Save", "Command.RunScript", "Command.RunSelection", "Console.FocusAndRecovery", "Debug.OutputAndSessions", "App.AdministratorMode" },
                    keywords: new[] { "first run", "beginner", "onboarding", "new user" }),

                ["App.AdministratorMode"] = Topic(
                    "App.AdministratorMode",
                    "Administrator Mode",
                    "Explains what it means when PS7 ScriptDesk is running elevated and why Windows can restrict some interactions.",
                    "Open this topic when the Administrator Mode banner is visible or an elevated script workflow behaves differently from a normal session.",
                    "Elevation is powerful but not a workaround for Windows security boundaries. Do not rely on drag-and-drop across different integrity levels.",
                    Section("What the banner means", false,
                        "When the Administrator Mode banner is visible, PS7 ScriptDesk itself is running elevated.",
                        "Scripts and child processes launched from that elevated context may inherit elevated rights, depending on how they are launched.",
                        "This increases the consequence of script mistakes because protected files, services, system-wide configuration, and other normally restricted resources may be affected."),
                    Section("Drag and drop", false,
                        "Windows can block dragging files from ordinary, non-elevated File Explorer into elevated PS7 ScriptDesk because of its integrity policy (UIPI).",
                        "That restriction is enforced by Windows rather than a PS7 ScriptDesk file-open failure.",
                        "Use File > Open as the normal alternative when a cross-integrity drag operation is blocked."),
                    Section("Mapped drives", false,
                        "Elevated and non-elevated Windows contexts can have different visible mapped-drive state. A drive that is available in one context might not appear in the other."),
                    related: new[] { "Editor.DragDrop", "Command.OpenFile", "Console.Area", "Command.RunScript", "Help.Troubleshooting" },
                    keywords: new[] { "admin", "elevated", "elevation", "UAC", "drag drop", "UIPI", "mapped drive" }),

                ["App.StoreUpdate"] = Topic(
                    "App.StoreUpdate",
                    "Updating PS7 ScriptDesk",
                    "Explains the Microsoft Store update window and the choices it presents for Store-managed installations.",
                    "Use it when PS7 ScriptDesk shows an automatic update notification or when you choose Help > Check for Updates.",
                    "The window can start a Microsoft Store update request or open the Store update page, but it does not replace Windows or Microsoft Store package management.",
                    Section("Automatic startup checks", false,
                        "After startup, PS7 ScriptDesk shows the inline banner only when it confirms an installable Store-managed update.",
                        "Startup stays quiet for no-update results, unpackaged or local builds, sideloaded or test packages, and routine manual Store instructions."),
                    Section("Manual checks", false,
                        "Help > Check for Updates runs the same safe update detection service on demand and opens this window with the result.",
                        "For Microsoft Store-managed installations, the result can be an available update, no available update, manual Store instructions, or an unavailable check.",
                        "For unpackaged/local builds and sideloaded or test packages, Store-managed installation is not available; the window explains the current build state and manual options instead."),
                    Section("Your choices", false,
                        "Install Update Now asks the Microsoft Store update service to download and install the confirmed update packages, then shows the returned status.",
                        "Open Microsoft Store opens the Store updates page and provides the Library > Get updates route.",
                        "Open Logs Folder and Copy Logs Path help collect support information if update checking or installation reports a problem."),
                    Section("Close and restart", false,
                        "Close dismisses the inline banner and you can keep working. Store updates are optional by default; ScriptDesk does not block startup for a detected update."),
                    related: new[] { "Help.Packaging", "Help.About", "Status.Version", "Help.Logs", "Help.Troubleshooting" },
                    keywords: new[] { "update", "Microsoft Store", "Store update", "install update", "package" }),

                ["Menu.File"] = Topic(
                    "Menu.File",
                    "File menu",
                    "The File menu is where you create, open, save, close, reopen, publish, export, and exit.",
                    "Use it when you are managing script tabs, saved files, and recent scripts.",
                    "Saving affects the active tab only. Closing a tab removes it from the editor, not from disk.",
                    Section("Typical uses", false,
                        "Create a new blank script tab.",
                        "Close the current tab or close every open tab.",
                        "Open a script or text file from disk.",
                        "Open a folder into the workspace explorer.",
                        "Reopen a recent script from the Recent Scripts section.",
                        "Save the active tab or save it under a different name.",
                        "Open the REST API publishing wizard for the active saved script.",
                        "Export the active saved script as a Windows EXE wrapper."),
                    related: new[] { "Command.NewScript", "Command.CloseTab", "Command.CloseAll", "Command.OpenFile", "Command.Save", "Menu.RecentScripts", "Command.PublishRestApi", "Command.ExportAsExe", "Explorer.WorkspaceTree" }),

                ["Command.NewScript"] = Topic(
                    "Command.NewScript",
                    "New Script",
                    "Creates a new blank editor tab.",
                    "Use it when you want to start from scratch without leaving the current session.",
                    "A new tab starts as an unsaved document until you save it to disk.",
                    Section("What happens", false,
                        "A new tab is added to the tab strip.",
                        "The editor focuses that new tab.",
                        "The tab stays in memory until you close it or exit the app."),
                    Section("Shortcut", false, "Ctrl+N"),
                    related: new[] { "Editor.TabStrip", "Editor.PlusTab", "Command.Save" }),

                ["Command.CloseTab"] = Topic(
                    "Command.CloseTab",
                    "Close Tab",
                    "Closes the current document tab.",
                    "Use it when you are done with a tab and want to reduce clutter.",
                    "Closing a tab is not the same as saving it. Unsaved content can be lost if you close carelessly.",
                    Section("What to watch", false,
                        "Make sure important edits are saved first.",
                        "The active tab changes after the current one closes."),
                    Section("Shortcut", false, "Ctrl+W"),
                    related: new[] { "Command.CloseAll", "Editor.TabStrip", "Command.Save" }),

                ["Command.CloseAll"] = Topic(
                    "Command.CloseAll",
                    "Close All",
                    "Closes every open editor tab after handling unsaved changes one tab at a time.",
                    "Use it when you want to clear the current workspace without exiting PS7 ScriptDesk.",
                    "If any tab has unsaved changes, the app asks whether to save, discard, or cancel. Cancel stops the Close All operation and leaves the remaining tabs open.",
                    Section("What to expect", false,
                        "Saved and unchanged tabs close immediately.",
                        "Unsaved tabs prompt before they close.",
                        "If all tabs close successfully, the app opens a fresh untitled tab so the editor stays usable."),
                    Section("Shortcut", false, "Ctrl+Shift+W"),
                    related: new[] { "Command.CloseTab", "Command.Save", "Editor.TabStrip" }),

                ["Menu.RecentScripts"] = Topic(
                    "Menu.RecentScripts",
                    "Recent Scripts",
                    "Shows recently opened script files in the File menu.",
                    "Use it when you want to reopen a script without browsing for it again.",
                    "This list tracks file paths the app has opened before. If a file was moved or deleted, opening that entry can fail and the status/output areas report the problem.",
                    related: new[] { "Menu.File", "Command.OpenFile" }),

                ["Menu.Tools"] = Topic(
                    "Menu.Tools",
                    "Tools menu",
                    "The Tools menu holds diagnostics and support actions instead of day-to-day editing commands.",
                    "Use it when you need logs, packaged support output, or developer-diagnostics controls.",
                    "Most normal scripting work does not require this menu, but it is useful when you are troubleshooting or preparing a bug report.",
                    related: new[] { "Help.Logs", "Help.Troubleshooting" }),

                ["Command.OpenFile"] = Topic(
                    "Command.OpenFile",
                    "Open File",
                    "Opens an existing file into an editor tab.",
                    "Use it when you want to work on one file from disk without loading a workspace folder.",
                    "The Open dialog is filtered to `.ps1`, `.txt`, and all files. Drag-and-drop can also open other readable text-like files, but opening one file does not automatically load sibling files into the workspace tree.",
                    Section("Shortcut", false, "Ctrl+O"),
                    Section("Related behavior", false,
                        "If the file is already open, the app switches to that existing tab instead of opening a duplicate.",
                        "You can also drag supported files onto the editor surface to open them.",
                        "The workspace explorer can open files by double-clicking them in the tree."),
                    related: new[] { "Editor.Surface", "Explorer.WorkspaceTree", "Editor.DragDrop", "App.AdministratorMode" }),

                ["Command.OpenFolder"] = Topic(
                    "Command.OpenFolder",
                    "Open Folder / Workspace",
                    "Loads a folder into the workspace explorer so you can browse it inside the app.",
                    "Use it when you want project-style navigation, a workspace tree, and a stable startup directory for the shared console.",
                    "Workspace loading is file-system browsing, not project parsing. The tree loads top-level items first and expands child folders on demand.",
                    Section("Shortcut", false, "Ctrl+Shift+O"),
                    Section("What to expect", false,
                        "Top-level entries appear first.",
                        "Subfolders load as you expand them.",
                        "The workspace filter narrows the already loaded workspace view instead of rescanning the whole drive on each keystroke.",
                        "The workspace path becomes the preferred startup directory for the shared console when possible."),
                    related: new[] { "Explorer.Area", "Explorer.WorkspaceTree", "Explorer.WorkspaceFilter" }),

                ["Command.Save"] = Topic(
                    "Command.Save",
                    "Save",
                    "Writes the active tab back to disk.",
                    "Use it after editing a file you want to keep.",
                    "If the tab has never been saved before, Save routes to Save As because there is no existing file path yet.",
                    Section("Shortcut", false, "Ctrl+S"),
                    Section("Related topics", false,
                        "Use Save As when you want a new file name or location.",
                        "If the file changed outside PS7 ScriptDesk, Save asks whether to reload the disk version, overwrite it, save the editor content elsewhere, or cancel.",
                        "Document saves are completed through a same-folder temporary file so a failed write does not first truncate the previous disk version.",
                        "If a clean tab's disk file changed behind the editor, the tab is marked stale so Run and Debug use the visible editor content instead of stale disk text.",
                        "Save failures are surfaced in the status/output areas and logged."),
                    related: new[] { "Command.SaveAs", "Files.ExternalChanges", "Command.StartDebug" }),

                ["Command.SaveAs"] = Topic(
                    "Command.SaveAs",
                    "Save As",
                    "Saves the active document under a new path.",
                    "Use it for new tabs, copies, renamed files, or alternate versions.",
                    "If you omit a file extension, the app adds `.ps1`. After a successful Save As, the active tab is rebound to the new path.",
                    Section("Shortcut", false, "Ctrl+Shift+S"),
                    related: new[] { "Command.Save", "Files.ExternalChanges", "Editor.ActiveDocument" }),

                ["Command.ExportAsExe"] = Topic(
                    "Command.ExportAsExe",
                    "Export as EXE",
                    "Builds a Windows executable wrapper for the active saved PowerShell script.",
                    "Use it when you want one clickable EXE that launches the current script through PowerShell 7.",
                    "This V1 export is not native PowerShell compilation. It creates a local .NET wrapper executable that still depends on PowerShell 7 being available when the EXE runs, and it also depends on the local .NET SDK at export time.",
                    Section("What the command does", true,
                        "Verifies that the active tab has script content.",
                        "Requires the active script to be saved first.",
                        "Prompts for the destination .exe path.",
                        "Uses the currently selected PowerShell 7 runtime as the preferred runtime path embedded into the wrapper.",
                        "Runs a local dotnet publish step to generate the launcher executable."),
                    Section("Important limitations", false,
                        "The exported file is a launcher EXE, not a native compile of the script language itself.",
                        "PowerShell 7 must still be installed when the EXE runs.",
                        "The export step requires the local .NET SDK because the IDE builds a small wrapper executable on demand.",
                        "Scripts that depend on $PSScriptRoot pointing at a real on-disk project folder may need extra care because the embedded script is extracted to a temporary file at runtime."),
                    related: new[] { "Menu.File", "Command.Save", "Runtime.List" }),

                ["Command.PublishRestApi"] = Topic(
                    "Command.PublishRestApi",
                    "Publish as REST API",
                    "Opens the REST API publishing wizard for the active saved PowerShell script.",
                    "Use it when you want to review detected functions, save an API companion configuration, and run a localhost REST API test host.",
                    "The local test host runs outside the PS7 ScriptDesk WPF process and listens only on localhost by default.",
                    Section("What the command does", true,
                        "Verifies that the active tab has script content.",
                        "Requires the active script to be saved first.",
                        "Analyzes publishable PowerShell functions and creates a starter REST endpoint list.",
                        "Saves a `.ps7api.json` companion configuration beside the script.",
                        "Can start, restart, and stop a local REST API test host from the wizard."),
                    Section("Local testing", false,
                        "The local test host uses the generated API project and polls a readiness endpoint before reporting the API as running.",
                        "The wizard shows localhost URLs for the API, OpenAPI document, and Swagger UI when enabled.",
                        "Closing the wizard stops the local test host it started."),
                    related: new[] { "Menu.File", "Command.Save", "Help.Packaging" }),

                ["Command.Find"] = Topic(
                    "Command.Find",
                    "Find",
                    "Searches inside the active editor tab.",
                    "Use it to jump to the next occurrence of text in the current document.",
                    "Find only works on the active editor tab, not across all open files or the whole workspace.",
                    Section("Shortcut", false, "Ctrl+F"),
                    Section("Workflow", true,
                        "Open Find.",
                        "Enter the text you want.",
                        "Choose match-case if needed.",
                        "Run Find again to move to the next match."),
                    related: new[] { "Command.Replace", "Command.GoToLine", "Editor.Surface" }),

                ["Command.Replace"] = Topic(
                    "Command.Replace",
                    "Replace",
                    "Replaces text in the active editor tab.",
                    "Use it when you want to change one match at a time or replace all matches in the active document.",
                    "Replace does not work across every tab at once.",
                    Section("Shortcut", false, "Ctrl+H"),
                    related: new[] { "Command.Find", "Editor.Surface" }),

                ["FindReplace.Dialog"] = Topic(
                    "FindReplace.Dialog",
                    "Find / Replace window",
                    "Search and replace in the current script, a captured selection, or all open scripts.",
                    "Use it for a quick find, cross-tab review, or previewed replacement workflow.",
                    "All-open search covers supported open PowerShell scripts only. Files are never opened or saved automatically.",
                    Section("Shortcuts", false, "Ctrl+F — Find", "Ctrl+H — Replace", "F3 / Shift+F3 — Next / previous", "F1 — Help", "Escape — Hide the window"),
                    related: new[] { "Command.Find", "Command.Replace" }),

                ["FindReplace.FindText"] = Topic(
                    "FindReplace.FindText",
                    "Find text box",
                    "Type literal text or, when regex is enabled, a .NET regular expression.",
                    "Use it with Current script, Selected text, or All open scripts scope.",
                    "Selected text bounds the regex input: lookaround cannot read outside that range. Empty text produces no matches; invalid expressions and timed-out searches show an explanation.",
                    related: new[] { "FindReplace.Dialog", "FindReplace.FindNext" }),

                ["FindReplace.ReplaceText"] = Topic(
                    "FindReplace.ReplaceText",
                    "Replace text box",
                    "Type the replacement text. In regex mode, capture references such as $1 insert captured text.",
                    "Use Preview all to inspect the actual changes before applying selected or all replacements.",
                    "An empty replacement removes matched text. Changes are undoable per document and are not saved automatically.",
                    related: new[] { "FindReplace.Dialog", "FindReplace.ReplaceOne", "FindReplace.ReplaceAll" }),

                ["FindReplace.MatchCase"] = Topic(
                    "FindReplace.MatchCase",
                    "Match case",
                    "Makes search and replace care about upper-case and lower-case differences.",
                    "Use it when capitalization matters.",
                    "Leaving it off gives a broader search.",
                    related: new[] { "FindReplace.FindText" }),

                ["FindReplace.WholeWord"] = Topic(
                    "FindReplace.WholeWord",
                    "Whole word",
                    "Limits matches to complete words instead of partial text fragments.",
                    "Use it when you want `Get-Item` to match `Get-Item` but not `Get-ItemProperty`.",
                    "Whole-word matching narrows the result set and can skip text that only contains the search term as part of a larger token.",
                    related: new[] { "FindReplace.FindText" }),

                ["FindReplace.Regex"] = Topic(
                    "FindReplace.Regex",
                    "Use regex",
                    "Treats Find as a bounded .NET regular expression and enables capture-group replacements.",
                    "Use regex for structured patterns; turn it off for literal text.",
                    "Malformed patterns show parser details. Search stops safely on timeout and rejects zero-length matches.",
                    Section("Common patterns", false,
                        @"\d+ — one or more digits",
                        @"\$(\w+) — a PowerShell variable name in capture group 1",
                        @"^(\w+)\s*=\s*'([^']*)'$ — an assignment with name/value capture groups",
                        @"(?m)^(\$\w+) = '(\w+)'(?=\r?$) — multiline assignment pattern for LF or CRLF files"),
                    Section("Line boundaries", false,
                        "The default .NET regex mode is not multiline: ^ and $ refer to the input boundaries. Add inline (?m) when ^ and $ should match each line.",
                        "CRLF uses a carriage return before the line feed; (?=\\r?$) accepts that optional carriage return as well as LF-only line endings."),
                    Section("Capture replacements", false,
                        @"$1 — inserts capture group 1",
                        @"$2 — inserts capture group 2",
                        "Use Preview all to check the actual .NET replacement output before applying it."),
                    related: new[] { "FindReplace.FindText" }),

                ["FindReplace.FindNext"] = Topic(
                    "FindReplace.FindNext",
                    "Find Next",
                    "Moves to the next or previous validated result in the selected scope.",
                    "Use it to review matches and navigate across open scripts.",
                    "Wrap can be disabled. Results from changed or closed documents are rejected.",
                    related: new[] { "FindReplace.FindText", "Command.Find" }),

                ["FindReplace.ReplaceOne"] = Topic(
                    "FindReplace.ReplaceOne",
                    "Replace current match",
                    "Replaces the current match in the active script.",
                    "Use it for one-at-a-time editing in Current script scope.",
                    "For selected or all-open scopes, review the preview and apply selected replacements instead.",
                    related: new[] { "FindReplace.ReplaceAll", "Command.Replace" }),

                ["FindReplace.ReplaceAll"] = Topic(
                    "FindReplace.ReplaceAll",
                    "Replace All",
                    "Builds a preview for matches in the selected scope and applies all selected rows after confirmation.",
                    "Use it after checking the count, affected documents, and replacement text.",
                    "Each document is grouped for Undo, but a failure can leave earlier documents changed. Refresh stale previews; files are not saved automatically.",
                    related: new[] { "FindReplace.ReplaceOne", "Command.Replace" }),

                ["Command.GoToLine"] = Topic(
                    "Command.GoToLine",
                    "Go To Line",
                    "Moves the caret directly to a line number in the active document.",
                    "Use it when a message, error, or teammate refers to a specific line.",
                    "The line number must exist in the current document.",
                    Section("Shortcut", false, "Ctrl+G"),
                    related: new[] { "Editor.Surface", "Status.Caret" }),

                ["GoToLine.Dialog"] = Topic(
                    "GoToLine.Dialog",
                    "Go To Line dialog",
                    "This dialog moves the caret directly to a chosen line in the active editor tab.",
                    "Use it when you want precise navigation to a known line number.",
                    "You must enter a valid line that exists in the current document.",
                    related: new[] { "Command.GoToLine", "GoToLine.LineNumber", "GoToLine.Go" }),

                ["GoToLine.LineNumber"] = Topic(
                    "GoToLine.LineNumber",
                    "Line number box",
                    "Type the target line number here.",
                    "Use it when you know exactly where you want the caret to move.",
                    "The number must fall inside the shown valid range.",
                    related: new[] { "GoToLine.Dialog", "GoToLine.Go" }),

                ["GoToLine.Go"] = Topic(
                    "GoToLine.Go",
                    "Go button",
                    "Moves the editor caret to the valid line number you entered.",
                    "Use it after entering a valid number.",
                    "The button stays disabled until the dialog sees a valid line.",
                    related: new[] { "GoToLine.LineNumber", "Command.GoToLine" }),

                ["Command.ClearOutput"] = Topic(
                    "Command.ClearOutput",
                    "Clear Output",
                    "Clears the visible console area.",
                    "Use it when the console becomes cluttered and you want a cleaner view before the next run.",
                    "If a live PowerShell session is running, the app sends `cls` through that session so PowerShell and PSReadLine redraw their own prompt cleanly. If no session exists yet, the app falls back to a display-only clear.",
                    related: new[] { "Console.Output", "Console.Area" }),

                ["View.Menu"] = Topic(
                    "View.Menu",
                    "View menu",
                    "The View menu controls layout choices such as the explorer, debug panels, UI Scale, editor zoom, and theme.",
                    "Use it when you want to change how the shell looks or how much information is shown.",
                    "View settings affect the shell layout and readability, but do not change your script logic.",
                    related: new[] { "View.Explorer", "View.DebugPanels", "View.UiScale", "View.Zoom", "View.ThemeMenu" }),

                ["View.Explorer"] = Topic(
                    "View.Explorer",
                    "Show Explorer",
                    "Shows or hides the entire Explorer pane on the left.",
                    "Use it when you need more space for the editor and console or when you need runtime and workspace navigation.",
                    "Hiding the Explorer does not unload your tabs or workspace. It only changes visibility.",
                    related: new[] { "Explorer.Area", "Explorer.WorkspaceTree" }),

                ["View.DebugPanels"] = Topic(
                    "View.DebugPanels",
                    "Show Debug Panels",
                    "Shows or hides the right-side debug panel area.",
                    "Use it when you want to inspect variables, call stack entries, or breakpoint rows during debugging.",
                    "The panel can be visible even when you are not currently paused in the debugger.",
                    related: new[] { "Debug.Area", "Debug.Variables", "Debug.CallStack", "Debug.Breakpoints" }),

                ["View.Zoom"] = Topic(
                    "View.Zoom",
                    "Zoom controls",
                    "Zoom changes the editor text size for readability.",
                    "Use it when code looks too small or too large.",
                    "Zoom changes the editor font size, not the console font and not the saved file contents.",
                    Section("Shortcuts", false,
                        "Zoom In: Ctrl+=",
                        "Zoom Out: Ctrl+-",
                        "Reset Zoom: Ctrl+0",
                        "You can also hold Ctrl and use the mouse wheel over the editor."),
                    related: new[] { "Status.Zoom", "Editor.Surface" }),

                ["View.UiScale"] = Topic(
                    "View.UiScale",
                    "UI Scale",
                    "UI Scale changes the size of the ScriptDesk interface, including its windows, menus, toolbars, panes, and dialogs.",
                    "Use it when the overall application interface is difficult to read without changing Windows display scaling.",
                    "UI Scale is independent of editor font-size zoom and terminal font-size preferences. It ranges from 75% to 200% and applies immediately.",
                    Section("Shortcuts", false,
                        "Increase UI Scale: Ctrl+Alt+=",
                        "Decrease UI Scale: Ctrl+Alt+-",
                        "Reset UI Scale: Ctrl+Alt+0"),
                    related: new[] { "Status.UiScale", "View.Zoom", "App.Settings" }),

                ["View.ThemeMenu"] = Topic(
                    "View.ThemeMenu",
                    "Theme menu",
                    "Theme changes the shell appearance.",
                    "Use it when you want a different visual style or contrast level.",
                    "Theme changes the app chrome and editor presentation, but not your code or terminal state.",
                    Section("Available choices", false,
                        "Dark",
                        "Light",
                        "ISE Blue"),
                    related: new[] { "Theme.Dark", "Theme.Light", "Theme.IseBlue" }),

                ["Theme.Dark"] = SimpleThemeTopic("Theme.Dark", "Dark theme", "Dark"),
                ["Theme.Light"] = SimpleThemeTopic("Theme.Light", "Light theme", "Light"),
                ["Theme.IseBlue"] = SimpleThemeTopic("Theme.IseBlue", "ISE Blue theme", "ISE Blue"),

                ["Command.RunScript"] = Topic(
                    "Command.RunScript",
                    "Run Script",
                    "Sends the active editor buffer to the shared live PowerShell console.",
                    "Use it when you want the whole visible script to execute inside the app's current interactive PowerShell session.",
                    "Run shares state with the terminal. Variables, location changes, imports, and functions can carry into later commands. While execution is active, Run stays disabled so the same session is not dispatched twice at once.",
                    Section("Shortcut", false, "Ctrl+F5"),
                    Section("Expected result", false,
                        "PowerShell output appears in the embedded console pane.",
                        "If the current saved `.ps1` exactly matches the visible editor text, the run can preserve that file identity. Otherwise the app runs the visible buffer from a temporary snapshot so it never executes stale disk content.",
                        "Enabled breakpoints do not change Run behavior. Choose Start Debug when you want the debugger to stop at breakpoints.",
                        "The shared terminal session stays alive after the run unless the script itself exits it."),
                    related: new[] { "Command.RunSelection", "Console.Area", "Console.FocusAndRecovery", "Command.StartDebug", "Help.Troubleshooting" }),

                ["Command.RunSelection"] = Topic(
                    "Command.RunSelection",
                    "Run Selection",
                    "Runs the current editor selection in the shared terminal session. If nothing is selected, it runs the current line.",
                    "Use it for quick experiments, one-off commands, or executing one part of a script without running the whole file.",
                    "Run Selection executes in the current session scope. The code can depend on variables, functions, modules, and location changes already present in that shared session.",
                    Section("Shortcut", false, "F8"),
                    Section("Workflow", true,
                        "Highlight the code you want to run, or place the caret on the line you want to run.",
                        "Choose Run Selection.",
                        "Watch the console for output and errors.",
                        "Clear or reset the console if the shared state becomes confusing.",
                        "If no text is selected, PS7 ScriptDesk falls back to the current line to match the ISE-style F8 workflow."),
                    related: new[] { "Command.RunScript", "Console.Area", "Editor.Surface", "Help.Troubleshooting" }),

                ["Command.Interrupt"] = Topic(
                    "Command.Interrupt",
                    "Interrupt",
                    "Tries to stop the current command or script and return control to the console.",
                    "Use it when a run hangs, takes too long, or you started the wrong command.",
                    "Interrupt first sends the normal Ctrl+C-style stop path into the live terminal session. If the running PowerShell session does not respond, PS7 ScriptDesk can restart only the PowerShell session it owns and then reopen a fresh prompt automatically.",
                    Section("Best use", false,
                        "Long loops",
                        "Accidental full-script runs",
                        "Commands waiting for input or taking too long",
                        "Recovering from a stuck interactive session without closing the whole app"),
                    Section("What to expect", false,
                        "A normal interrupt tries to preserve the current session.",
                        "If the command does not stop in time, the app can forcibly restart its own PowerShell session.",
                        "Open editor tabs and unsaved text stay in the app while the console session is recovered."),
                    related: new[] { "Console.Reset", "Console.FocusAndRecovery", "Command.RunScript", "Help.Troubleshooting" }),

                ["Command.ToggleBreakpoint"] = Topic(
                    "Command.ToggleBreakpoint",
                    "Toggle Breakpoint",
                    "Adds or removes a breakpoint on the current line.",
                    "Use it when you want the debugger to pause at a specific line.",
                    "Breakpoints affect explicit debugging. Normal Run and Run Selection execute without stopping at breakpoint markers, and they preserve the breakpoint definitions.",
                    Section("Shortcuts and gestures", false,
                        "F9 toggles the breakpoint on the current line.",
                        "Click the editor gutter near a line number to toggle a breakpoint with the mouse."),
                    related: new[] { "Editor.Surface", "Debug.Breakpoints", "Command.StartDebug" }),

                ["Command.StartDebug"] = Topic(
                    "Command.StartDebug",
                    "Start Debug",
                    "Starts a debugging session for the active tab.",
                    "Use it when you want breakpoint pauses, stepping, variable inspection, and call-stack visibility.",
                    "If the current tab is unsaved or has unsaved changes, the shell may create a temporary script snapshot so the debugger has a real launch target.",
                    Section("Shortcut", false, "F5"),
                    Section("Typical flow", true,
                        "Set one or more breakpoints.",
                        "Start Debug.",
                        "When execution pauses, inspect Variables, Call Stack, and Breakpoints.",
                        "Use Continue or a step command to move forward.",
                        "Stop Debug when you are done."),
                    Section("Current-behavior note", false,
                        "Debugging follows the current app debug pipeline and PowerShell debug prompt handling. That means it is powerful, but still more implementation-sensitive than simple Run."),
                    related: new[] { "Command.ToggleBreakpoint", "Debug.Area", "Debug.OutputAndSessions", "Debug.Variables", "Debug.CallStack", "Debug.Breakpoints" }),

                ["Command.StepInto"] = Topic(
                    "Command.StepInto",
                    "Step Into",
                    "Moves to the next executable statement and enters called code when possible.",
                    "Use it when you want the most detailed debugging path.",
                    "Step commands only make sense while the debugger is currently paused.",
                    Section("Shortcut", false, "F11"),
                    related: new[] { "Command.StartDebug", "Command.StepOver", "Command.StepOut", "Command.ContinueDebug" }),

                ["Command.StepOver"] = Topic(
                    "Command.StepOver",
                    "Step Over",
                    "Moves to the next statement without stepping into every nested call.",
                    "Use it when you want progress through a script without entering each helper command in detail.",
                    "Step commands work only while paused in the debugger.",
                    Section("Shortcut", false, "F10"),
                    related: new[] { "Command.StepInto", "Command.StepOut", "Command.ContinueDebug" }),

                ["Command.StepOut"] = Topic(
                    "Command.StepOut",
                    "Step Out",
                    "Continues until the current scope returns to its caller.",
                    "Use it when you stepped in too far and want to back out to the calling level.",
                    "Step Out only works while paused inside a valid debug scope.",
                    Section("Shortcut", false, "Shift+F11"),
                    related: new[] { "Command.StepInto", "Command.StepOver", "Debug.CallStack" }),

                ["Command.ContinueDebug"] = Topic(
                    "Command.ContinueDebug",
                    "Continue",
                    "Resumes execution until the next breakpoint or the end of the session.",
                    "Use it after inspecting the current paused state.",
                    "Continue only applies while paused.",
                    Section("Shortcut", false, "F5 while already paused"),
                    related: new[] { "Command.StartDebug", "Command.StopDebug" }),

                ["Command.StopDebug"] = Topic(
                    "Command.StopDebug",
                    "Stop Debug",
                    "Ends the current debug session.",
                    "Use it when you no longer need the debugger attached.",
                    "Stopping debug is not the same as Interrupt for the shared console run path.",
                    Section("Shortcut", false, "Shift+F5"),
                    related: new[] { "Command.Interrupt", "Command.StartDebug", "Debug.OutputAndSessions" }),

                ["Help.Menu"] = Topic(
                    "Help.Menu",
                    "Help menu",
                    "The Help menu is the central place for overview help, focused help, and About information.",
                    "Use it when you want guidance without guessing where to click.",
                    "Context Help works best when the control you care about currently has focus.",
                    related: new[] { "Help.Context", "Help.GettingStarted", "Help.Shortcuts", "App.Overview", "Help.About" }),

                ["Help.Context"] = Topic(
                    "Help.Context",
                    "Context Help",
                    "Opens detailed help for the focused control or area.",
                    "Use it when quick hover help is not enough or you want to verify how the current control maps to the app's real behavior.",
                    "If a focused control does not have a matching help topic, the app now shows a visible fallback topic that includes the missing help key and logs the problem instead of failing silently.",
                    Section("Shortcut and editor behavior", false,
                        "F1 opens context help for most controls.",
                        "When the editor has focus, F1 first tries PowerShell quick info at the caret.",
                        "If the editor caret does not resolve to quick info, F1 falls back to the editor help topic instead of doing nothing."),
                    related: new[] { "App.Overview", "Help.Shortcuts", "Console.FocusAndRecovery" }),

                ["Help.About"] = Topic(
                    "Help.About",
                    "About",
                    "Opens an About window with the running PS7 ScriptDesk version and a concise product description.",
                    "Use it when you want to confirm the running build or identify the application.",
                    "Package metadata can be unavailable; the running shell version is always the primary version shown.",
                    related: new[] { "App.Overview", "Help.Packaging", "App.Settings" }),

                ["Help.Logs"] = Topic(
                    "Help.Logs",
                    "Logs and support output",
                    "PS7 ScriptDesk can open its diagnostic log folder, copy that path, or package support logs into a ZIP file.",
                    "Use these commands when you are troubleshooting or preparing a bug report.",
                    $"Standard app logs are stored under {AppLogger.CurrentLogDirectory}. Developer-diagnostics logs are stored separately when that optional feature is enabled.",
                    Section("Useful support details", false,
                        "Include the app version and PowerShell version.",
                        "Describe what you clicked and what happened.",
                        "Attach a short script snippet if it is safe to share.",
                        "Include screenshots and the packaged logs when possible."),
                    related: new[] { "Menu.Tools", "Help.Troubleshooting", "Help.About" }),

                ["Explorer.Area"] = Topic(
                    "Explorer.Area",
                    "Explorer pane",
                    "The Explorer pane combines runtime selection, workspace browsing, and the open-tabs list.",
                    "Use it when you need navigation and environment control instead of just raw editing space.",
                    "You can hide the Explorer to make more room, but that does not unload the data it already holds.",
                    Section("What lives here", false,
                        "Runtime controls",
                        "Workspace summary and filter",
                        "Workspace tree",
                        "Open tabs list"),
                    related: new[] { "Runtime.Area", "Explorer.WorkspaceTree", "Explorer.WorkspaceFilter", "Explorer.OpenTabs" }),

                ["Runtime.Area"] = Topic(
                    "Runtime.Area",
                    "PowerShell Runtime section",
                    "This section shows the preferred runtime, the selected runtime, the executable path, and the discovered runtime list.",
                    "Use it when you want to confirm or change which PowerShell the editor, terminal, Run, and debugging features should use.",
                    "The app requires a validated PowerShell 7.x runtime and only treats `pwsh.exe` from PowerShell Core 7.0 or newer as usable.",
                    Section("Recommended use", true,
                        "Refresh runtimes if the list looks stale.",
                        "Prefer the newest PowerShell 7.x entry for normal work.",
                        "Check the executable path if you are not sure which host you selected.",
                        "If no runtime is detected, Run, Reset Console, and command execution stay unavailable until discovery succeeds."),
                    Section("How discovery works today", false,
                        "The app probes known `Program Files\\PowerShell` locations first.",
                        "On Windows it also checks PowerShell registry entries, `PATH`, and `where.exe` results when needed.",
                        "Only candidates that resolve to a launchable `pwsh.exe` and report PowerShell Core 7.0 or newer are accepted.",
                        "Candidate metadata is validated before a runtime is accepted."),
                    related: new[] { "Runtime.Resolver", "Runtime.Refresh", "Runtime.Path", "Runtime.List", "Editor.Metadata", "Help.Troubleshooting" }),

                ["Runtime.Resolver"] = Topic(
                    "Runtime.Resolver",
                    "PowerShell Runtime Resolver",
                    "Explains the startup window shown when PS7 ScriptDesk cannot find a usable PowerShell 7 runtime automatically.",
                    "Use it when startup stops at the PowerShell 7 Required window or when you need to choose a valid pwsh.exe manually.",
                    "PS7 ScriptDesk requires a validated PowerShell Core 7.0-or-newer `pwsh.exe`; Windows PowerShell `powershell.exe` is not a supported substitute.",
                    Section("Why it appears", false,
                        "The startup runtime check did not find a valid PowerShell 7 runtime, including any previously saved runtime path that could be trusted.",
                        "Without a valid runtime, PS7 ScriptDesk exits before opening the main shell."),
                    Section("Resolver choices", false,
                        "Try Automatic Search Again runs runtime discovery with launch validation. If it finds a valid runtime, that runtime is accepted and startup continues.",
                        "Browse for pwsh.exe lets you select a candidate executable. The resolver validates it and continues only after accepting a valid PowerShell 7 runtime.",
                        "Open Logs Folder, Copy Logs Path, and Copy Setup Help Text help collect or share recovery information. Exit closes the resolver without a runtime, so startup exits."),
                    Section("After recovery", false,
                        "The accepted runtime becomes the runtime used for the app's subsequent terminal, Run, Debug, and editor metadata work. You can refresh runtime discovery later from the main shell."),
                    related: new[] { "Runtime.Area", "Runtime.Refresh", "Runtime.Path", "Runtime.List", "Help.Logs", "Help.Troubleshooting" },
                    keywords: new[] { "resolver", "PowerShell 7 required", "pwsh.exe", "runtime not found", "startup" }),

                ["Runtime.Refresh"] = Topic(
                    "Runtime.Refresh",
                    "Refresh runtimes",
                    "Rescans the machine for installed PowerShell runtimes.",
                    "Use it after installing or removing a PowerShell version, or if the runtime list looks wrong.",
                    "Refresh temporarily disables runtime-changing actions while discovery is in progress. It does not modify script tabs, console history, or file contents.",
                    related: new[] { "Runtime.Area", "Runtime.Resolver", "Runtime.List", "Help.Troubleshooting" }),

                ["Runtime.Path"] = Topic(
                    "Runtime.Path",
                    "Selected runtime path",
                    "Shows the executable path of the currently selected runtime.",
                    "Use it when you want to verify exactly which `pwsh.exe` executable the shell is targeting.",
                    "A readable display name can still be misleading if two runtimes have similar names, so the path is the real source of truth.",
                    related: new[] { "Runtime.Area", "Runtime.List" }),

                ["Runtime.List"] = Topic(
                    "Runtime.List",
                    "Detected runtimes list",
                    "Lists the PowerShell runtimes the app found on the machine.",
                    "Use it to choose the runtime you want the editor and live console to use next.",
                    "Changing the selection affects future console startup and editor metadata work for that runtime. If the current console is restarted, it comes back under the newly selected runtime.",
                    related: new[] { "Runtime.Area", "Runtime.Path", "Editor.Metadata" }),

                ["Explorer.WorkspaceSummary"] = Topic(
                    "Explorer.WorkspaceSummary",
                    "Workspace summary text",
                    "These summary lines show tab count, workspace counts, current workspace path, and the selected workspace item path.",
                    "Use them for quick orientation without drilling into the tree.",
                    "Counts and paths describe what the app currently knows about the loaded workspace view; they do not replace the actual tree.",
                    related: new[] { "Explorer.WorkspaceTree", "Explorer.WorkspaceFilter", "Command.OpenFolder" }),

                ["Explorer.WorkspaceFilter"] = Topic(
                    "Explorer.WorkspaceFilter",
                    "Workspace Filter",
                    "Narrows the visible workspace view so you can find files and folders faster.",
                    "Use it when the workspace tree is large and you want a quicker view of matching items.",
                    "Filtering is based on the workspace data the app currently loaded. It is not a full-text code search engine.",
                    Section("Practical tip", false,
                        "Use short file or folder name fragments first.",
                        "Refresh the workspace if you changed files on disk and the tree needs a fresh view."),
                    related: new[] { "Explorer.WorkspaceTree", "Command.OpenFolder" }),

                ["Explorer.WorkspaceRefresh"] = Topic(
                    "Explorer.WorkspaceRefresh",
                    "Refresh Workspace",
                    "Reloads the current workspace view.",
                    "Use it when files changed on disk, the filter feels stale, or you want a fresh explorer view.",
                    "Refresh affects the workspace pane, not the live terminal state.",
                    related: new[] { "Explorer.WorkspaceTree", "Explorer.WorkspaceFilter" }),

                ["Explorer.ShowInExplorer"] = Topic(
                    "Explorer.ShowInExplorer",
                    "Show in Explorer",
                    "Opens the current workspace or selected file in Windows Explorer.",
                    "Use it when you want the Windows shell view for copying, moving, or inspecting files outside the app.",
                    "This opens Windows Explorer; it does not create a new tab in PS7 ScriptDesk.",
                    related: new[] { "Explorer.WorkspaceTree", "Command.OpenFolder" }),

                ["Explorer.WorkspaceTree"] = Topic(
                    "Explorer.WorkspaceTree",
                    "Workspace tree",
                    "The workspace tree shows folders and files from the loaded workspace.",
                    "Use it to browse, expand folders, and open files into tabs.",
                    "The tree is designed to load top-level items first and expand children on demand, so what you see grows as you open folders.",
                    Section("How to use it", true,
                        "Open a folder into the workspace.",
                        "Expand folders as needed.",
                        "Double-click a file to open it in a tab.",
                        "Use the filter box if the tree is large."),
                    related: new[] { "Explorer.WorkspaceFilter", "Command.OpenFile", "Explorer.ShowInExplorer" }),

                ["Explorer.OpenTabs"] = Topic(
                    "Explorer.OpenTabs",
                    "Open Tabs list",
                    "Shows all currently open document tabs in one list.",
                    "Use it when many tabs are open and the tab strip becomes crowded.",
                    "The list is a navigation aid. It does not replace the main editor tab strip.",
                    related: new[] { "Editor.TabStrip", "Editor.CloseTabButton" }),

                ["Editor.Area"] = Topic(
                    "Editor.Area",
                    "Editor area",
                    "This is the main code-writing surface, including the tab strip, document header, editor, diagnostics panel, and footer.",
                    "Use it for writing, reading, selecting, navigating, and breakpointing PowerShell scripts.",
                    "The editor is separate from the terminal. Editor IntelliSense and quick info stay in the editor and are deliberately suppressed when terminal input becomes active.",
                    Section("Key parts", false,
                        "Tab strip for multiple files",
                        "Document summary header",
                        "AvalonEdit code surface with line numbers",
                        "Diagnostics panel",
                        "Footer with caret, line, selection, breakpoint, and syntax summary text"),
                    related: new[] { "Editor.TabStrip", "Editor.Surface", "Editor.SyntaxPanel", "Editor.Footer", "Editor.Metadata", "Help.Troubleshooting" }),

                ["Editor.ActiveDocument"] = Topic(
                    "Editor.ActiveDocument",
                    "Active document summary",
                    "Shows which file or unsaved tab is active, where it lives, the current selection summary, and breakpoint summary.",
                    "Use it when you want quick context before running or debugging.",
                    "An unsaved tab can still run or debug, but debugging may use a temporary snapshot path under the hood.",
                    related: new[] { "Command.StartDebug", "Editor.TabStrip" }),

                ["Editor.TabStrip"] = Topic(
                    "Editor.TabStrip",
                    "Tab strip",
                    "Holds the open document tabs across the top of the editor.",
                    "Use it to switch between open files quickly.",
                    "A crowded tab strip is normal when many files are open; the Open Tabs list in the Explorer can help when the strip feels tight.",
                    related: new[] { "Explorer.OpenTabs", "Command.NewScript", "Editor.CloseTabButton", "Editor.PlusTab" }),

                ["Editor.CloseTabButton"] = Topic(
                    "Editor.CloseTabButton",
                    "Tab close button",
                    "Closes the tab next to the title in the tab strip.",
                    "Use it when you want to close one specific tab without changing menus.",
                    "Closing a tab affects only that tab. Save first if you care about the changes.",
                    related: new[] { "Command.CloseTab", "Editor.TabStrip" }),

                ["Editor.Surface"] = Topic(
                    "Editor.Surface",
                    "Editor surface, line numbers, and breakpoint gutter",
                    "This is where you type code, select text, use find/replace, inspect diagnostics, and set breakpoints.",
                    "Use it for everyday script editing and PowerShell authoring.",
                    "The left gutter includes line numbers and the breakpoint click zone. The editor supports syntax coloring, command quick info, metadata-backed completion, and drag-and-drop opening for supported files.",
                    Section("Helpful gestures", false,
                        "Click in the left gutter to toggle a breakpoint on that line.",
                        "Press F9 to toggle a breakpoint on the current line.",
                        "Press Ctrl+Space for IntelliSense suggestions when available.",
                        "Command and parameter completion come from cached and live PowerShell metadata. If metadata is still loading or failed, completion can be reduced until the background metadata work finishes.",
                        "Press F1 on a command or parameter for quick info at the caret, with fallback to editor help when no quick info is available.",
                        "Use Ctrl+mouse wheel to zoom the editor."),
                    Section("Context menu", false,
                        "Run Selection",
                        "Toggle Breakpoint",
                        "Find",
                        "Replace",
                        "What does this do?"),
                    related: new[] { "Command.RunSelection", "Command.ToggleBreakpoint", "Command.Find", "Command.Replace", "View.Zoom", "Editor.Metadata", "Editor.DragDrop" }),

                ["Editor.SyntaxPanel"] = Topic(
                    "Editor.SyntaxPanel",
                    "Problems pane",
                    "Shows parser and authoring diagnostics for the current tab.",
                    "Use it when the editor highlights syntax or PowerShell-authoring issues such as parse errors, suspicious commands, or invalid parameters.",
                    "This pane is for editor diagnostics, not for live PowerShell runtime output. Runtime errors from a script still appear in the Console.",
                    Section("How to read it", false,
                        "Use the Problems tab at the bottom of the window to switch from Console output to editor diagnostics.",
                        "The summary line tells you whether diagnostics look okay or how many issues were found.",
                        "Each listed message gives line/column context when available.",
                        "Click a diagnostic row to navigate to that location in the active editor.",
                        "Fix the script and watch the pane update after the background parse completes."),
                    related: new[] { "Console.Area", "Editor.Footer", "Editor.Surface", "Help.Troubleshooting" }),

                ["Editor.Footer"] = Topic(
                    "Editor.Footer",
                    "Editor footer and status strip",
                    "Shows caret position, line counts, selection size, breakpoint count, and syntax summary for the active tab.",
                    "Use it when you want quick document-state information without leaving the editor.",
                    "This footer describes the current tab only, not every open tab at once.",
                    related: new[] { "Status.Caret", "Status.Selection", "Status.Breakpoints" }),

                ["Editor.PlusTab"] = Topic(
                    "Editor.PlusTab",
                    "New tab plus button",
                    "Opens a new blank tab from the tab area.",
                    "Use it when you want a quick mouse-driven way to create a new script.",
                    "It creates a new unsaved tab, just like New Script.",
                    related: new[] { "Command.NewScript", "Editor.TabStrip" }),

                ["Editor.DragDrop"] = Topic(
                    "Editor.DragDrop",
                    "Drag and drop file open",
                    "You can drag one or more files from Windows Explorer and drop them onto the editor area to open them as tabs.",
                    "Use it when you already have File Explorer open and want a fast way to bring files into the app.",
                    "Only real file paths can be opened this way, and dropping folders does not turn them into a workspace by itself. When PS7 ScriptDesk runs elevated, Windows can block a drop from ordinary File Explorer because of cross-integrity policy.",
                    Section("Administrator Mode", false,
                        "If the Administrator Mode banner is visible and a drop is blocked, use File > Open instead.",
                        "Windows enforces that cross-integrity restriction; it is not a PS7 ScriptDesk drag-and-drop workaround scenario."),
                    related: new[] { "Command.OpenFile", "Command.OpenFolder", "App.AdministratorMode" }),

                ["Console.Area"] = Topic(
                    "Console.Area",
                    "Console area",
                    "The console hosts a real interactive PowerShell terminal session through Windows ConPTY and xterm.js.",
                    "Use it when you want live command execution, script output, prompt-driven interaction, or the shared session used by Run and Run Selection.",
                    "This is not an editor-owned command box. You type directly into the embedded terminal, and the prompt is produced by PowerShell/PSReadLine. Editor IntelliSense does not attach to terminal typing.",
                    Section("Main parts", false,
                        "Embedded terminal surface for both output and direct typing",
                        "Console and Problems bottom tabs",
                        "Session status text",
                        "Reset Console button",
                        "Shared session state used by Run, Run Selection, and manual commands"),
                    related: new[] { "Console.Output", "Console.FocusAndRecovery", "Console.Reset", "Command.RunScript", "Command.RunSelection", "Help.Troubleshooting" }),

                ["Console.Output"] = Topic(
                    "Console.Output",
                    "Interactive terminal surface",
                    "Shows normal PowerShell prompt text, manual commands, script output, and script errors from the shared interactive Console session.",
                    "Use it to read results and to type directly into the live PowerShell session.",
                    "The terminal surface is interactive. A PowerShell error from a normal run appears here, and a broken script should not be confused with an app crash. If the prompt or cursor looks confusing after a command, use Interrupt or Reset Console instead of editing the visible terminal text.",
                    Section("Output locations", false,
                        "Console is the embedded interactive PowerShell terminal used by manual commands, Run Script, and Run Selection.",
                        "Activity shows application messages and operation details. It is not the PowerShell terminal and should not be confused with script output.",
                        "Debug Output is a separate bottom pane for output from the debugger-specific session; debugger output does not indicate that the normal Console session produced it."),
                    Section("Clear and Reset", false,
                        "Clear Output clears the visible Console. With a live session it sends `cls` so PowerShell and PSReadLine redraw the prompt; without a session it clears only the display.",
                        "Reset Console replaces the current PowerShell session with a fresh one. It discards Console session state but leaves open editor tabs in place."),
                    related: new[] { "Command.ClearOutput", "Console.Area", "Console.FocusAndRecovery", "Console.Reset", "Debug.OutputAndSessions", "Help.Troubleshooting" }),

                ["Console.Reset"] = Topic(
                    "Console.Reset",
                    "Reset Console",
                    "Rebuilds the live terminal session.",
                    "Use it when the session state becomes confusing or you want a fresh PowerShell host.",
                    "Reset Console is stronger than Interrupt. It discards the old interactive session state and starts a new PowerShell process under the currently selected runtime, while keeping your open editor tabs in place.",
                    related: new[] { "Command.Interrupt", "Console.Area", "Console.FocusAndRecovery" }),

                ["Console.PowerShellProfiles"] = Topic(
                    "Console.PowerShellProfiles",
                    "PowerShell profiles",
                    "A PowerShell profile is an ordinary script that PowerShell can run when a session starts. It can define functions, aliases, modules, variables, prompts, and other shell customizations. ScriptDesk follows Microsoft's standard PowerShell profile architecture and uses the same interactive session as Console, Run, and Run Selection.",
                    "Use PowerShell Profiles > Load Profiles at Startup to opt in to automatic loading. The preference is off by default and is saved for later sessions. Editing or saving a profile does not execute it in the current session.",
                    "PowerShell resolves the standard profile locations for the selected runtime. `$PROFILE` is the ScriptDesk current-user/current-host path; the native profile object also exposes AllUsersAllHosts, AllUsersCurrentHost, CurrentUserAllHosts, and CurrentUserCurrentHost. The all-host profiles are shared with other PowerShell hosts, while current-host profiles are specific to the host. Windows Documents folder redirection can change the resolved user profile path. ScriptDesk does not offer a custom profile directory because PowerShell owns path resolution, scope, and execution order. Other host-specific profiles are not automatically loaded by ScriptDesk. Native execution policies still apply.",
                    Section("The four profiles and execution order", false,
                        "PowerShell supports AllUsersAllHosts, AllUsersCurrentHost, CurrentUserAllHosts, and CurrentUserCurrentHost profiles. The first two apply to every user or this host respectively; current-user profiles apply only to your account. All-host profiles are shared across compatible hosts, while a host-specific profile belongs to one host.",
                        "PowerShell processes existing profiles in this order: AllUsersAllHosts, AllUsersCurrentHost, CurrentUserAllHosts, then CurrentUserCurrentHost. ScriptDesk uses its own native host-specific filename; it does not automatically run another editor's host-specific profile.",
                        "ScriptDesk host-specific profiles use `PS7ScriptDesk_profile.ps1`; all-host profiles keep the standard `profile.ps1` name. Earlier ScriptDesk profiles named `Microsoft.PS7ScriptDesk_profile.ps1` are left untouched and are not loaded automatically. To reuse one, open the old file with File > Open, copy its contents in the ordinary editor, then paste and save them in the profile opened by Edit Profile. No profile content is moved or executed twice. The old identifier was used for ScriptDesk in this codebase; no shared use by another host is recorded.",
                        "PowerShell resolves each path from the Windows user and system locations. If Windows redirects Documents, the resolved user profile paths can be under the redirected Documents folder."),
                    Section("Open, edit, and reuse profile content", false,
                        "Choose PowerShell Profiles > Edit Profile to open the native ScriptDesk profile in the ordinary editor. If it does not exist, ScriptDesk asks before creating an empty file at PowerShell's standard location. Creating, editing, and saving the file do not execute its contents.",
                        "To reuse content from an existing profile, open that script with File > Open, select and copy the desired text, then paste it into the ScriptDesk profile. ScriptDesk does not clone or import profiles.",
                        "Experienced users can keep shared functions in another script and load it from a profile with native PowerShell dot-sourcing, for example `. 'C:\\Scripts\\SharedFunctions.ps1'`. Use a path and file you trust.",
                        "PSES also provides the native `psEdit $PROFILE` editor command. To run edited code immediately, use `. $PROFILE` in Console; saving alone does not reload it."),
                    Section("Enable loading and recover", false,
                        "Choose PowerShell Profiles > Load Profiles at Startup to enable or disable automatic loading for new console sessions. Changing this preference does not execute profiles in the current session.",
                        "If a profile prevents startup from settling, choose PowerShell Profiles > Restart Console Without Profiles for one profile-free recovery session. The preference and files remain unchanged; the next normal console session returns to the configured behavior.",
                        "Native execution policies continue to authorize or block profile scripts. ScriptDesk does not relax those policies. Windows permissions or security settings, including Controlled Folder Access, may prevent profile creation; check Windows Security or contact your administrator rather than disabling ransomware protection."),
                    Section("Microsoft documentation", false,
                        "Read Microsoft's about_Profiles documentation for PowerShell profile behavior and native locations: https://learn.microsoft.com/powershell/module/microsoft.powershell.core/about/about_profiles?view=powershell-7"),
                    related: new[] { "Console.Area", "Console.Reset", "Console.FocusAndRecovery", "Command.RunScript", "Command.RunSelection", "Debug.OutputAndSessions" },
                    keywords: new[] { "$PROFILE", "profile path", "PowerShell Profiles", "psEdit", "dot-source", "autoload", "execution policy", "prompt", "Run Selection" }),

                ["Console.FocusAndRecovery"] = Topic(
                    "Console.FocusAndRecovery",
                    "Terminal Focus and Recovery",
                    "Explains terminal keyboard ownership, the F1 exception, and practical recovery when a Console command or script appears stuck.",
                    "Use it when a terminal shortcut does not reach the app, the prompt does not return as expected, or a script is still running without visible Console output.",
                    "The embedded terminal intentionally prioritizes PowerShell and xterm input. Do not assume that a missing prompt or output means the app has stopped responding.",
                    Section("Keyboard focus", false,
                        "When the embedded terminal has keyboard focus, most keys are delivered to PowerShell/xterm instead of PS7 ScriptDesk shortcuts.",
                        "F1 while the terminal has focus does not open PS7 ScriptDesk contextual Help. Use the Help menu or toolbar, or use hover/right-click Help with the pointer instead.",
                        "Press Ctrl+Shift+F6 in the terminal to return keyboard focus to the active editor."),
                    Section("Interrupt and Reset", false,
                        "Use Interrupt first when a tracked command or script should stop. It sends the normal Ctrl+C-style interruption path and may restart the app-owned PowerShell session if the command does not recover in time.",
                        "Use Reset Console when you deliberately want a fresh terminal session or the existing session state remains confusing. Reset replaces the session and discards its variables, functions, location, and other interactive state."),
                    Section("GUI and no-output scripts", false,
                        "A script can remain running without writing new Console output while it opens a GUI, waits on a dialog, performs long startup work, or waits for input.",
                        "If PS7 ScriptDesk reports that a PowerShell-owned window is open, use or close that window as appropriate. If the work is genuinely stuck, use Interrupt; use Reset Console if recovery still requires a fresh session."),
                    Section("Prompt recovery", false,
                        "After normal completion or a successful interruption, the Console is expected to return to an interactive prompt. If it does not recover cleanly, Reset Console is the reliable replacement-session recovery path."),
                    related: new[] { "Console.Area", "Console.Output", "Console.Reset", "Command.Interrupt", "Command.RunScript", "Help.Troubleshooting", "Help.Shortcuts" },
                    keywords: new[] { "stuck", "cursor", "prompt", "focus", "reset", "interrupt", "GUI", "terminal" }),

                ["Debug.OutputAndSessions"] = Topic(
                    "Debug.OutputAndSessions",
                    "Debug Output and Sessions",
                    "Explains where debugger output appears and how the debugger-specific session differs from the normal Console session.",
                    "Use it when you are debugging, cannot find debug output, or need to distinguish a debug action from normal Console execution.",
                    "Debugger output is not ordinary terminal output. A line in Debug Output does not mean the shared Console session produced it.",
                    Section("Where to look", false,
                        "Debug Output is the dedicated bottom pane for output from the separate PowerShell debugger process/session.",
                        "Console remains the interactive PowerShell terminal for manual commands, Run Script, and Run Selection.",
                        "Activity contains application messages and operation details rather than script output or debugger-session output."),
                    Section("Debugger state", false,
                        "Variables, Call Stack, and Breakpoints describe debugger state and are most useful while the session is paused.",
                        "Start Debug begins the debugger-specific execution path. Stop Debug ends that debug session; it is different from Interrupt, which targets normal shared-Console execution."),
                    Section("When output seems missing", false,
                        "Select the Debug Output bottom tab after starting a debug session. Also check the current debug state and the Variables, Call Stack, and Breakpoints panels when a breakpoint is expected to pause execution.",
                        "For a normal Run Script or Run Selection, look in Console instead. Use Troubleshooting if the status or output still does not explain the state."),
                    related: new[] { "Debug.Area", "Command.StartDebug", "Command.StopDebug", "Debug.Variables", "Debug.CallStack", "Console.Output", "Console.FocusAndRecovery", "Help.Troubleshooting" },
                    keywords: new[] { "debug output", "debugger output", "output pane", "debug session", "activity" }),

                ["Files.ExternalChanges"] = Topic(
                    "Files.ExternalChanges",
                    "Files Changed Outside ScriptDesk",
                    "Explains what to do when a file changed, was deleted, moved, locked, or became inaccessible after ScriptDesk opened it.",
                    "Use it when Save warns that the disk version no longer matches the editor tab.",
                    "Saving after an external change can overwrite someone else's disk version. Read the conflict choice before confirming it.",
                    Section("What triggers a conflict", false,
                        "A conflict is raised when the disk file was changed after the tab loaded or last saved, was deleted or moved, or its current state cannot be safely verified.",
                        "A clean tab whose disk file changed is marked stale, so Run and Debug continue using the visible editor content rather than silently running stale disk text."),
                    Section("Conflict choices", false,
                        "Reload from Disk discards the editor tab's current content and loads the version now on disk.",
                        "Overwrite Disk replaces the disk version with the editor content after you confirm that choice.",
                        "Save As keeps the changed disk version and saves the editor content to another path.",
                        "Cancel writes nothing and leaves the editor content available for you to review."),
                    Section("Safe recovery", false,
                        "If you need to preserve both versions, use Save As before making further changes. If the file was moved or deleted, choose a new destination with Save As or locate the intended file before reloading."),
                    related: new[] { "Command.Save", "Command.SaveAs", "Command.OpenFile", "Help.Troubleshooting" },
                    keywords: new[] { "changed outside", "external", "deleted", "moved", "conflict", "reload", "overwrite", "save as" }),

                ["Help.Shortcuts"] = Topic(
                    "Help.Shortcuts",
                    "Keyboard Shortcuts",
                    "A verified reference for the core PS7 ScriptDesk shortcuts and the contexts where they apply.",
                    "Use it when you want a faster workflow or need to know why a shortcut is not active in the terminal or debugger state.",
                    "The embedded terminal keeps most keys for PowerShell/xterm. Terminal focus is an important exception to main-window shortcuts.",
                    Section("Files and tabs", false,
                        "Ctrl+N: New Script; Ctrl+O: Open File; Ctrl+Shift+O: Open Folder/Workspace.",
                        "Ctrl+S: Save; Ctrl+Shift+S: Save As; Ctrl+W: Close Tab; Ctrl+Shift+W: Close All.",
                        "Ctrl+Tab and Ctrl+Shift+Tab: move to the next or previous editor tab."),
                    Section("Editing and search", false,
                        "Ctrl+F: Find; Ctrl+H: Replace; Ctrl+G: Go To Line; F3 and Shift+F3: next and previous search result.",
                        "Ctrl+Space: request editor completion; Ctrl+/: toggle editor comments; Alt+Up and Alt+Down: move the current editor line.",
                        "Ctrl+mouse wheel over the editor: zoom the editor text."),
                    Section("Running and debugging", false,
                        "Ctrl+F5: Run Script; F8 in the editor: Run Selection, or the current line when nothing is selected.",
                        "F9: toggle the editor breakpoint. F5: Start Debug, or Continue when a debug session is paused. Shift+F5: Stop Debug.",
                        "F10: Step Over; F11: Step Into; Shift+F11: Step Out. Debug step commands require a paused debug session."),
                    Section("Help and terminal focus", false,
                        "F1: focused Help outside the terminal. In the editor it first tries command or parameter quick info.",
                        "Ctrl+Shift+F6: move keyboard focus from the embedded terminal back to the active editor. F1 while terminal-focused does not open PS7 ScriptDesk contextual Help."),
                    related: new[] { "Help.Context", "Help.GettingStarted", "Editor.Area", "Console.FocusAndRecovery", "Debug.Area", "Command.RunScript" },
                    keywords: new[] { "keyboard", "hotkey", "hotkeys", "shortcut", "Ctrl+F5", "F8", "F1" }),

                ["Editor.Metadata"] = Topic(
                    "Editor.Metadata",
                    "PowerShell editor metadata and IntelliSense cache",
                    "PS7 ScriptDesk loads command, parameter, syntax, and help metadata in the background for the selected runtime and saves reusable caches for later launches.",
                    "Use this help when completion looks incomplete, the metadata badge is visible, or you are using the Run-menu metadata refresh and cache-delete commands.",
                    "Metadata problems reduce IntelliSense quality, but they do not stop the visible editor text from running. Missing or failed metadata states are logged so they can be diagnosed later.",
                    Section("Metadata states you can see", false,
                        "Loading or scheduled: the app is still preparing metadata in the background.",
                        "Ready: a healthy full cache is available for the current runtime.",
                        "Warning or failed refresh: the app kept using an older healthy cache while a rebuild failed.",
                        "Failed: no healthy cache could be prepared for the current runtime, so completions may be limited."),
                    Section("Where metadata shows up", false,
                        "Ctrl+Space for completion suggestions in the editor",
                        "F1 quick info in the editor when the caret is on a known command or parameter",
                        "The metadata status badge in the shell footer while warmup or refresh is still running"),
                    Section("What the Run menu metadata commands do", false,
                        "Refresh PowerShell Editor Metadata starts a background rebuild for the selected runtime.",
                        "Delete Current Runtime Metadata Cache removes the saved cache for the selected runtime, then rebuilds it in the background.",
                        "Delete All PowerShell Metadata Caches removes every saved metadata cache so each runtime will rebuild when used again."),
                    Section("Troubleshooting hints", true,
                        "If completion is sparse right after switching runtimes, wait for the metadata badge to clear or finish rebuilding.",
                        "If metadata failed, use the cache refresh commands and check the app log for `EditorMetadata` and `EditorCompletion` entries.",
                        "If a runtime never reaches a healthy cache, verify that the selected PowerShell executable starts correctly outside the app."),
                    related: new[] { "Editor.Surface", "Runtime.Area", "Runtime.List", "Help.Troubleshooting" }),

                ["Debug.Area"] = Topic(
                    "Debug.Area",
                    "Debug panel area",
                    "The Debug panel holds Variables, Call Stack, and Breakpoints tabs.",
                    "Use it while debugging to inspect the current paused state.",
                    "These views are most meaningful when a debug session is active and paused. Use Start Debug, Continue, Step Into, Step Over, Step Out, and Stop Debug from the Debug menu or toolbar.",
                    related: new[] { "Debug.OutputAndSessions", "Debug.Variables", "Debug.CallStack", "Debug.Breakpoints", "Command.StartDebug", "Command.ContinueDebug", "Command.StepInto", "Command.StepOver", "Command.StepOut", "Command.StopDebug" }),

                ["Debug.Variables"] = Topic(
                    "Debug.Variables",
                    "Variables panel",
                    "Shows variable names, types, and values captured from the current debug pause.",
                    "Use it to inspect state without sprinkling Write-Host lines through the script.",
                    "Variable visibility depends on what the debugger can retrieve from the current paused scope.",
                    related: new[] { "Debug.CallStack", "Command.StartDebug" }),

                ["Debug.CallStack"] = Topic(
                    "Debug.CallStack",
                    "Call Stack panel",
                    "Shows the debug call stack when execution is paused.",
                    "Use it to see how execution reached the current point.",
                    "The call stack is only meaningful during a valid debug pause.",
                    related: new[] { "Debug.Variables", "Command.StepOut" }),

                ["Debug.Breakpoints"] = Topic(
                    "Debug.Breakpoints",
                    "Breakpoints panel",
                    "Lists known breakpoints and lets you enable, disable, or remove them.",
                    "Use it when you want a central list instead of manually inspecting each tab.",
                    "A disabled breakpoint stays listed but should not be handed to the debugger as an active stop point.",
                    related: new[] { "Command.ToggleBreakpoint", "Command.RemoveAllBreakpoints", "Command.RemoveCurrentFileBreakpoints", "Debug.RemoveBreakpoint" }),

                ["Command.RemoveAllBreakpoints"] = Topic(
                    "Command.RemoveAllBreakpoints",
                    "Remove All Breakpoints",
                    "Removes breakpoints from every open document, including tabs that are not currently selected.",
                    "Use the Debug menu or Command Palette to clear the workspace's open-document breakpoint set.",
                    "The command is unavailable during an active debug session. Breakpoints are currently held in open document models and are not persisted after a document closes.",
                    related: new[] { "Debug.Breakpoints", "Command.RemoveCurrentFileBreakpoints", "Command.ToggleBreakpoint" }),

                ["Command.RemoveCurrentFileBreakpoints"] = Topic(
                    "Command.RemoveCurrentFileBreakpoints",
                    "Remove All Breakpoints in Current File",
                    "Removes breakpoints only from the active document, whether or not its editor control is currently loaded.",
                    "Use the Debug menu or Command Palette when you want to clear the active file while preserving every other document's breakpoints.",
                    "The command is unavailable during an active debug session. It does not write to the script file.",
                    related: new[] { "Debug.Breakpoints", "Command.RemoveAllBreakpoints", "Command.ToggleBreakpoint" }),

                ["Debug.RemoveBreakpoint"] = Topic(
                    "Debug.RemoveBreakpoint",
                    "Remove Selected breakpoint",
                    "Removes the currently selected breakpoint row from the list.",
                    "Use it when you want to clean up old breakpoints quickly.",
                    "This removes the breakpoint from the tracked list; it does not save or reload files.",
                    related: new[] { "Debug.Breakpoints", "Command.ToggleBreakpoint" }),

                ["App.Settings"] = Topic(
                    "App.Settings",
                    "Persisted settings and layout state",
                    "PS7 ScriptDesk does not currently expose a dedicated Settings window. Instead, it persists core shell state automatically between sessions.",
                    "Use this topic when you want to know what the app remembers on exit and restores on the next launch.",
                    "Because there is no settings dialog today, changing these values happens through normal UI actions such as resizing panes, changing theme or zoom, choosing a runtime, and toggling context help.",
                    Section("What is persisted today", false,
                        "Window position, size, and maximized state",
                        "Explorer visibility and splitter sizes",
                        "Console and explorer section heights",
                        "Last workspace folder",
                        "Selected runtime path",
                        "Reopened saved-file tabs and selected tab",
                        "Recent file paths",
                        "Theme, editor zoom level, and context-help enabled state"),
                    related: new[] { "View.Menu", "Help.About", "App.Overview" }),

                ["Help.Troubleshooting"] = Topic(
                    "Help.Troubleshooting",
                    "Troubleshooting",
                    "Use these checks when Help, completion, runtime discovery, files, Console execution, or debugging do not behave as expected.",
                    "Open this topic when a feature seems idle, unavailable, or inconsistent with the current UI state.",
                    "Start with the visible status and the relevant bottom pane. PS7 ScriptDesk writes detailed diagnostics to the app log, but normal script output, Activity, and Debug Output are different places.",
                    Section("Metadata failed or completion is weak", true,
                        "Watch the metadata status badge or Run-menu metadata commands for the current runtime state.",
                        "If completion is sparse right after startup or a runtime switch, wait for the background metadata build to finish.",
                        "If metadata failed, refresh or delete the cache and check the app log for `EditorMetadata` and `EditorCompletion` entries."),
                    Section("Script appears not to run or Run is disabled", true,
                        "Confirm a runtime is selected and runtime discovery is not still refreshing.",
                        "Run and Run Selection stay disabled while another execution is active, while runtime discovery is active, or while a debug session is active.",
                        "If nothing is selected, Run Selection falls back to the current line instead of doing nothing."),
                    Section("Console prompt or cursor looks wrong", true,
                        "Remember that the terminal is interactive and owns its own prompt.",
                        "Use Interrupt if PowerShell is waiting for more input.",
                        "If Interrupt does not stop the command in time, PS7 ScriptDesk can restart only the PowerShell session it owns and return a fresh prompt.",
                        "Use Reset Console if the session state is confused or the prompt never recovers cleanly.",
                        "A GUI script, long startup task, or command waiting for input can run without new Console output. Check for its window or prompt before interrupting it."),
                    Section("Focused recovery topics", false,
                        "F1 does nothing while the terminal has focus: use the Help menu or toolbar, then see Terminal Focus and Recovery. Ctrl+Shift+F6 returns focus to the editor.",
                        "Debugger output is not in Console: select the Debug Output bottom tab and see Debug Output and Sessions.",
                        "A file changed outside ScriptDesk: Save opens a choice to Reload from Disk, Overwrite Disk, Save As, or Cancel. See Files Changed Outside ScriptDesk before choosing.",
                        "Drag-and-drop fails while the Administrator Mode banner is visible: Windows can block a drop from ordinary File Explorer. Use File > Open and see Administrator Mode.",
                        "Mapped drives can differ between elevated and normal contexts; see Administrator Mode before assuming a drive is unavailable."),
                    Section("Help, runtime, or file operation failed", true,
                        "A missing help topic now shows a visible fallback message with the missing key and logs the problem.",
                        "If diagnostics do not appear, verify that a PowerShell runtime is available for syntax checking.",
                        "If no runtime is found, refresh discovery and verify that `pwsh.exe` from PowerShell 7.x is installed on the machine.",
                        "If open/save fails, read the status/output message first, then check file permissions, controlled-folder access, and whether the target path still exists."),
                    Section("Logs and bug reports", false,
                        $"Standard app log: {AppLogger.CurrentLogPath}",
                        $"Logs folder: {AppLogger.CurrentLogDirectory}",
                        "Use Tools to open the logs folder, copy the path, or package support logs into a ZIP file."),
                    related: new[] { "Console.FocusAndRecovery", "Debug.OutputAndSessions", "Files.ExternalChanges", "App.AdministratorMode", "Editor.Metadata", "Runtime.Area", "Help.Context", "Help.Logs" },
                    keywords: new[] { "stuck", "prompt", "conflict", "administrator", "debug output", "help disabled" }),

                ["Help.Packaging"] = Topic(
                    "Help.Packaging",
                    "Version and packaging",
                    "The running shell version comes from the app assembly information, while Windows packaging details live in the repo's packaging project and manifest.",
                    "Use this topic when you want to understand what the app exposes at runtime versus what only exists in the packaging/build configuration.",
                    "Store/MSIX builds can surface Microsoft Store update guidance at startup when an update needs attention, and Help > Check for Updates can show the current update-check result on demand.",
                    Section("Current runtime-facing behavior", false,
                        "The About window shows the running shell version without writing to the terminal or application activity output.",
                        "The status bar also shows the running version string.",
                        "Store-managed packaged builds can check for Microsoft Store updates during startup and prompt when an update is available or required.",
                        "Unpackaged/local builds and sideloaded or test packages cannot install through the Store update service; manual checks explain that state instead of starting Store installation.",
                        "Packaging and signing are build-time concerns, not a live in-app settings page."),
                    related: new[] { "App.StoreUpdate", "Help.About", "Status.Version", "App.Overview" }),

                ["Status.Version"] = StatusTopic(
                    "Status.Version",
                    "Version status",
                    "Shows the current app version."),
                ["Status.General"] = StatusTopic(
                    "Status.General",
                    "General status text",
                    "Shows the latest high-level status message from the shell."),
                ["Status.Caret"] = StatusTopic(
                    "Status.Caret",
                    "Caret position",
                    "Shows the current line and column in the active editor tab."),
                ["Status.Lines"] = StatusTopic(
                    "Status.Lines",
                    "Editor metrics",
                    "Shows document metrics such as line counts for the active tab."),
                ["Status.Selection"] = StatusTopic(
                    "Status.Selection",
                    "Selection summary",
                    "Shows whether text is selected and how large the current selection is."),
                ["Status.Breakpoints"] = StatusTopic(
                    "Status.Breakpoints",
                    "Breakpoint summary",
                    "Shows how many breakpoints the active tab currently has."),
                ["Status.Runtime"] = StatusTopic(
                    "Status.Runtime",
                    "Runtime summary",
                    "Shows the runtime summary in the status bar."),
                ["Status.Workspace"] = StatusTopic(
                    "Status.Workspace",
                    "Workspace summary",
                    "Shows the current workspace summary in the status bar."),
                ["Status.Zoom"] = StatusTopic(
                    "Status.Zoom",
                    "Zoom summary",
                    "Shows the current editor font-size zoom level."),
                ["Status.UiScale"] = StatusTopic(
                    "Status.UiScale",
                    "UI Scale summary",
                    "Shows the current application-wide UI Scale percentage."),
                ["Status.Execution"] = StatusTopic(
                    "Status.Execution",
                    "Execution progress",
                    "Shows execution-progress text while commands or scripts are running.")
            };

            return topics;
        }

        private static HelpTopic SimpleThemeTopic(string key, string title, string choiceName)
        {
            return Topic(
                key,
                title,
                $"Switches the shell to the {choiceName} theme.",
                "Use it when this theme gives you the readability or visual style you want.",
                "Changing theme affects the app appearance only.",
                Section("Expected result", false, $"The app updates to the {choiceName} theme immediately."),
                related: new[] { "View.ThemeMenu" });
        }

        private static HelpTopic StatusTopic(string key, string title, string summary)
        {
            return Topic(
                key,
                title,
                summary,
                "Use it when you want a compact status readout without opening another panel.",
                "Status-bar values are lightweight summaries, not full diagnostic reports.",
                related: new[] { "Editor.Footer", "Console.Area" });
        }

        private static void ValidateTopicRelationships()
        {
            foreach (var topic in Topics.Values)
            {
                foreach (var relatedKey in topic.RelatedTopicKeys)
                {
                    if (Topics.ContainsKey(relatedKey))
                    {
                        continue;
                    }

                    var relationshipKey = $"{topic.Key}->{relatedKey}";
                    if (LoggedBrokenRelationships.Add(relationshipKey))
                    {
                        AppLogger.Warning("Help", $"Help topic '{topic.Key}' references missing related topic '{relatedKey}'.");
                    }
                }
            }
        }

        private static void LogMissingKey(string? key, string? source)
        {
            var normalizedKey = string.IsNullOrWhiteSpace(key) ? "(null or empty key)" : key.Trim();
            if (LoggedMissingKeys.Add(normalizedKey))
            {
                AppLogger.Warning(
                    "Help",
                    $"Help topic key '{normalizedKey}' was requested but no topic exists. Source={source ?? "unknown"}. LogPath={AppLogger.CurrentLogPath}");
            }
        }

        private static HelpTopic CreateMissingTopic(string? key)
        {
            var normalizedKey = string.IsNullOrWhiteSpace(key) ? "(null or empty key)" : key.Trim();
            return Topic(
                "Help.MissingTopic",
                "Help Topic Not Found",
                $"{ApplicationBranding.PublicName} could not find help content for '{normalizedKey}'.",
                "Use this message to confirm that the help command is wired, but the requested topic key is missing, stale, or not yet cataloged.",
                "The app keeps running. The missing key was written to the app log so the help mapping can be corrected.",
                Section("Requested topic key", false, normalizedKey),
                Section("What to do next", true,
                    "Open the main overview topic if you still need general workflow guidance.",
                    "If this happens repeatedly for the same control, the help key or catalog entry needs to be fixed.",
                    "Check the app log for the recorded missing-key warning."),
                Section("App log", false, AppLogger.CurrentLogPath),
                related: new[] { OverviewKey, "Help.Troubleshooting" });
        }

        private static HelpTopic Topic(
            string key,
            string title,
            string quickSummary,
            string whenToUse,
            string limitationOrGotcha,
            HelpSection? section1 = null,
            HelpSection? section2 = null,
            HelpSection? section3 = null,
            HelpSection? section4 = null,
            HelpSection? section5 = null,
            HelpSection? section6 = null,
            HelpSection? section7 = null,
            HelpSection? section8 = null,
            IEnumerable<string>? related = null,
            IEnumerable<string>? keywords = null)
        {
            var sections = new[] { section1, section2, section3, section4, section5, section6, section7, section8 }
                .Where(static section => section is not null)
                .Cast<HelpSection>()
                .ToArray();

            return new HelpTopic(
                key,
                title,
                quickSummary,
                whenToUse,
                limitationOrGotcha,
                sections,
                related,
                keywords,
                categoryKey: GetCategoryKey(key));
        }

        private static string GetCategoryKey(string key)
        {
            if (key.StartsWith("FindReplace.", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("GoToLine.", StringComparison.OrdinalIgnoreCase) ||
                key is "Command.Find" or "Command.Replace" or "Command.GoToLine" or "Status.Caret" or "Status.Lines" or "Status.Selection")
            {
                return "SearchNavigation";
            }

            if (key.StartsWith("Debug.", StringComparison.OrdinalIgnoreCase) ||
                key is "Command.ToggleBreakpoint" or "Command.StartDebug" or "Command.StepInto" or "Command.StepOver" or "Command.StepOut" or "Command.ContinueDebug" or "Command.StopDebug" or "Status.Breakpoints")
            {
                return "Debugging";
            }

            if (key.StartsWith("Runtime.", StringComparison.OrdinalIgnoreCase) || key is "Editor.Metadata")
            {
                return "RuntimeIntelliSense";
            }

            if (key.StartsWith("View.", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("Theme.", StringComparison.OrdinalIgnoreCase) ||
                key is "App.Settings" or "Status.Zoom")
            {
                return "SettingsAppearance";
            }

            if (key is "Help.Troubleshooting" or "Help.Logs" or "Help.Shortcuts" or "Menu.Tools" or "Status.General" or "Status.Execution")
            {
                return "TroubleshootingSupport";
            }

            if (key is "Help.Packaging" or "App.StoreUpdate" or "Command.ExportAsExe" or "Command.PublishRestApi" or "Status.Version")
            {
                return "Packaging";
            }

            if (key.StartsWith("Console.", StringComparison.OrdinalIgnoreCase) ||
                key is "Command.RunScript" or "Command.RunSelection" or "Command.Interrupt" or "Command.ClearOutput")
            {
                return "RunningScripts";
            }

            if (key.StartsWith("Explorer.", StringComparison.OrdinalIgnoreCase) ||
                key is "Menu.File" or "Menu.RecentScripts" or "Command.NewScript" or "Command.CloseTab" or "Command.CloseAll" or "Command.OpenFile" or "Command.OpenFolder" or "Command.Save" or "Command.SaveAs" or "Editor.DragDrop")
            {
                return "FilesSaving";
            }

            if (key is "Files.ExternalChanges")
            {
                return "FilesSaving";
            }

            if (key.StartsWith("Editor.", StringComparison.OrdinalIgnoreCase))
            {
                return "Editing";
            }

            return "GettingStarted";
        }

        private static HelpSection Section(string heading, bool numbered, params string[] items)
        {
            return new HelpSection(heading, items, numbered);
        }
    }
}
