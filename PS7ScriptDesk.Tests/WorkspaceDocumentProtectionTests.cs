using PS7ScriptDesk.Infrastructure.Services;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Tests;

[Collection("WpfUi")]
public sealed class WorkspaceDocumentProtectionTests
{
    [Fact]
    public Task DirectoryMovePreservesDirtyDocumentsAndDeleteRequiresResolution() => WpfTestDispatcher.RunAsync(async () =>
    {
        var parent = Environment.GetEnvironmentVariable("PS7SD_FILESYSTEM_TEST_ROOT") ?? Path.GetTempPath();
        var root = Path.Combine(Path.GetFullPath(parent), "document-protection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, ".fixture");
        File.WriteAllText(marker, "disposable");
        try
        {
            var folder = Path.Combine(root, "before");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "script.ps1");
            File.WriteAllText(file, "original");
            var console = new RecordingLiveConsoleService();
            console.PrimeSession(1);
            using var model = new MainWindowViewModel(new FakeWorkspaceService(), new FakeRuntimeService(),
                new FileDocumentService(), new WorkspaceFolderService(), new FakeUserPromptService(), console, new FakeExeExportService());
            await model.LoadWorkspaceFolderAsync(root);
            model.OpenFileFromPath(file);
            var tab = Assert.IsType<EditorTabViewModel>(model.SelectedTab);
            tab.Content = "unsaved";
            var moved = Path.Combine(root, "after");
            await model.MutateWorkspaceItemAsync("move", folder, moved, CancellationToken.None);
            Assert.Equal(Path.Combine(moved, "script.ps1"), tab.FilePath);
            Assert.Equal("unsaved", tab.Content);
            Assert.True(tab.IsDirty);
            await Assert.ThrowsAsync<IOException>(() => model.MutateWorkspaceItemAsync("delete", moved, null, CancellationToken.None));
            Assert.True(File.Exists(tab.FilePath));
        }
        finally
        {
            if (Path.GetFileName(root).StartsWith("document-protection-", StringComparison.Ordinal) &&
                File.Exists(marker) && File.ReadAllText(marker) == "disposable") Directory.Delete(root, true);
        }
    });
}
