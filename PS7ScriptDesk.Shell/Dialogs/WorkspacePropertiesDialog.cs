using System.Windows;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.Shell.Features.WorkspaceProperties;

namespace PS7ScriptDesk.Shell.Dialogs;

public sealed class WorkspacePropertiesDialog : WorkspacePropertiesWindow
{
    public WorkspacePropertiesDialog(Window owner, FilesystemItem item, string path, string? host,
        Func<CancellationToken, Task<FilesystemItem>> reload,
        Func<FilesystemItem, string, string[], string[], int?, FilesystemAclChange[], CancellationToken, Task<FilesystemItem>> apply)
        : base(owner, item, path, host, reload, apply) { }
}
