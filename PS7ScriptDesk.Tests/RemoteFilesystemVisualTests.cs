using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Application.Services;
using PS7ScriptDesk.Domain.Models;
using PS7ScriptDesk.Infrastructure.Services;
using PS7ScriptDesk.Shell;
using PS7ScriptDesk.Shell.Dialogs;
using PS7ScriptDesk.Shell.Themes;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class RemoteFilesystemVisualTests
{
    [Fact]
    public void DiagnosticProjectionPreservesWarningSourceRuleAndSpan()
    {
        var tab = new EditorTabViewModel("warning.ps1", "Write-Host 'x'");
        tab.SetSyntaxDiagnostics([new EditorDiagnosticSpanViewModel(1, 1, "Use approved output", 0, 10,
            "Warning", "PSScriptAnalyzer", "PSAvoidUsingWriteHost")]);
        var method = typeof(MainWindow).GetMethod("BuildParseErrorsFromTab", BindingFlags.NonPublic | BindingFlags.Static)!;
        var diagnostics = Assert.IsAssignableFrom<IReadOnlyList<PS7ScriptDesk.Shell.Editor.ParseErrorInfo>>(method.Invoke(null, [tab]));
        var warning = Assert.Single(diagnostics);
        Assert.True(warning.IsWarning);
        Assert.Equal("PSScriptAnalyzer", warning.SourceId);
        Assert.Equal("PSAvoidUsingWriteHost", warning.RuleId);
        Assert.Equal(0, warning.StartOffset);
        var renderer = new PS7ScriptDesk.Shell.Editor.ErrorMarkerRenderer();
        renderer.SetErrors(diagnostics);
        Assert.True(renderer.FindErrorAt(1)?.IsWarning);
    }

    [Fact]
    public void BrowserPresentationFormatsDatesAndSizesWithExplicitUnavailableValues()
    {
        var formatted = FilesystemDisplayFormatting.FormatDate("2026-12-16T13:45:12.1234567Z");
        Assert.Contains(DateTimeOffset.Parse("2026-12-16T13:45:12.1234567Z").ToLocalTime().ToString("t"), formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(".1234567", formatted, StringComparison.Ordinal);
        Assert.Contains(DateTimeOffset.Now.ToString("zzz", System.Globalization.CultureInfo.InvariantCulture), formatted, StringComparison.Ordinal);
        Assert.Equal("Unavailable", FilesystemDisplayFormatting.FormatDate(null));
        Assert.Equal("Unavailable", FilesystemDisplayFormatting.FormatSize(null));
        Assert.Equal("1.0 KB", FilesystemDisplayFormatting.FormatSize(1024));
    }

    [Fact]
    public void BrowserRendersInBothThemesWithLiteralNames()
    {
        WpfTestDispatcher.Run(() =>
        {
            if (System.Windows.Application.Current is null) new App().InitializeComponent();
            var themes = new ThemeService();
            var console = new RecordingLiveConsoleService();
            console.PrimeSession(1);
            using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
                new FileDocumentService(), new FakeWorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
            var owner = new Window { ShowInTaskbar = false, Opacity = 0, Width = 1, Height = 1, ShowActivated = false };
            owner.Show();
            var endpoint = new RemoteDocumentEndpoint(RemoteConnectionMethod.Ssh, "example.test", 22, null, false,
                "test", RemoteFileSystemKind.Unix);
            try
            {
                foreach (var theme in new[] { "Light", "Dark" })
                {
                    themes.ApplyTheme(theme);
                    var browser = new RemoteFilesystemBrowser(owner, model, PsesExecutionTargetInfo.Local, endpoint,
                        new("test", false, "/home/test", ["/home", "/media"], null, null, null, null, null, null), false, false);
                    try
                    {
                        var type = typeof(RemoteFilesystemBrowser);
                        var tree = (TreeView)type.GetField("_tree", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(browser)!;
                        Assert.Single(tree.Items);
                        Assert.Equal("/", ((TreeViewItem)tree.Items[0]).Tag);
                        type.GetField("_listing", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(browser,
                            new FilesystemItem[] { new("scripts", "/home/test/scripts", true, null, null, null, null),
                                new("O'Brien Ω.ps1", "/home/test/O'Brien Ω.ps1", false, 0, null, null, null) });
                        ((TextBox)type.GetField("_path", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(browser)!).Text = "/home/test";
                        type.GetMethod("ApplyFilter", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(browser, null);
                        var list = (ListView)type.GetField("_items", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(browser)!;
                        Assert.Equal(2, list.Items.Count);
                        var content = (FrameworkElement)browser.Content;
                        content.Measure(new Size(850, 570));
                        content.Arrange(new Rect(0, 0, 850, 570));
                        content.UpdateLayout();
                        var columns = Assert.IsType<GridView>(list.View).Columns;
                        Assert.True(columns.Sum(column => column.ActualWidth) <= list.ActualWidth + 1,
                            "The default columns should fit the ordinary browser width without a horizontal scroll.");
                        var root = Environment.GetEnvironmentVariable("PS7SCRIPTDESK_REMOTE_TASK_DIRECTORY");
                        if (root is not null)
                        {
                            var authorized = TestRepositoryPaths.GetFilePath("docs", "LocalOnly_NotForGitHub", "Codex_Work");
                            if (!Path.GetFullPath(root).StartsWith(authorized + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Screenshot path must be task-local.");
                            foreach (var (scale, suffix) in new[] { (1d, "96dpi"), (1.5d, "144dpi") })
                            {
                                var width = (int)(850 * scale);
                                var height = (int)(570 * scale);
                                var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                                var background = new DrawingVisual();
                                using (var drawing = background.RenderOpen())
                                    drawing.DrawRectangle((Brush)System.Windows.Application.Current!.FindResource("Theme.App.Background"), null, new Rect(0, 0, 850, 570));
                                bitmap.Render(background);
                                bitmap.Render(content);
                                var encoder = new PngBitmapEncoder();
                                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                using var stream = File.Create(Path.Combine(root, theme + "-filesystem-browser-" + suffix + "-simulated.png"));
                                encoder.Save(stream);
                            }
                        }
                    }
                    finally { browser.Close(); }
                }
            }
            finally { themes.ApplyTheme("Dark"); owner.Close(); }
        });
    }
}
