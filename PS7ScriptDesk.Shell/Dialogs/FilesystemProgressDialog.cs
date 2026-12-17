using System.Windows;
using System.IO;
using System.Windows.Controls;

namespace PS7ScriptDesk.Shell.Dialogs;

internal sealed class FilesystemProgressDialog : Window
{
    private readonly CancellationTokenSource _cancellation = new();
    private bool _settled;

    private FilesystemProgressDialog(Window owner, string title)
    {
        Owner = owner;
        Title = title;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(StyleProperty, "IdeSecondaryWindowStyle");
        var panel = new StackPanel { Margin = new Thickness(16) };
        var status = new TextBlock { Text = "Working…", Margin = new Thickness(0, 0, 0, 8) };
        var progress = new ProgressBar { IsIndeterminate = true, Height = 5 };
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        void RequestCancel()
        {
            if (_settled || _cancellation.IsCancellationRequested) return;
            status.Text = "Waiting for cancellation to settle…";
            cancel.IsEnabled = false;
            _cancellation.Cancel();
        }
        cancel.Click += (_, _) => RequestCancel();
        Closing += (_, e) => { if (!_settled) { e.Cancel = true; RequestCancel(); } };
        panel.Children.Add(status);
        panel.Children.Add(progress);
        panel.Children.Add(cancel);
        Content = panel;
    }

    internal static Task<T> RunAsync<T>(Window owner, string title, Func<CancellationToken, Task<T>> operation)
    {
        var dialog = new FilesystemProgressDialog(owner, title);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Loaded += async (_, _) =>
        {
            try { completion.TrySetResult(await operation(dialog._cancellation.Token)); }
            catch (OperationCanceledException) { completion.TrySetException(new IOException("Operation cancelled. Verify the filesystem state before retrying a mutation.")); }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally { dialog._settled = true; dialog.Close(); dialog._cancellation.Dispose(); }
        };
        dialog.ShowDialog();
        return completion.Task;
    }

    internal static Task RunAsync(Window owner, string title, Func<CancellationToken, Task> operation) =>
        RunAsync(owner, title, async token => { await operation(token); return true; });
}
