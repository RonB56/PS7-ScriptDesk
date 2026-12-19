using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using PS7ScriptDesk.Application.Interfaces;
using PS7ScriptDesk.UI.ViewModels;

namespace PS7ScriptDesk.Shell.Features.Explorer;

public sealed class ExplorerIconConverter : IValueConverter
{
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;
    private const uint ShgfiIcon = 0x100;
    private const uint ShgfiSmallIcon = 0x1;
    private const uint ShgfiUseFileAttributes = 0x10;
    private static readonly Dictionary<string, BitmapSource> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (path, directory) = value switch
        {
            FilesystemItem item => (item.Path, item.Directory),
            WorkspaceTreeItemViewModel { IsPlaceholder: false } item => (item.FullPath, item.IsDirectory),
            _ => (null, false)
        };
        if (string.IsNullOrWhiteSpace(path)) return System.Windows.DependencyProperty.UnsetValue;
        var extension = directory ? string.Empty : Path.GetExtension(path);
        var key = directory ? "directory" : extension;
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
            var info = new ShellFileInfo();
            var flags = ShgfiIcon | ShgfiSmallIcon | ShgfiUseFileAttributes;
            var attributes = directory ? FileAttributeDirectory : FileAttributeNormal;
            var iconLookupPath = directory ? "folder" : "file" + extension;
            if (SHGetFileInfo(iconLookupPath, attributes, out info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == IntPtr.Zero || info.Icon == IntPtr.Zero)
                return System.Windows.DependencyProperty.UnsetValue;
            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(info.Icon, System.Windows.Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(16, 16));
                bitmap.Freeze();
                Cache[key] = bitmap;
                return bitmap;
            }
            finally { DestroyIcon(info.Icon); }
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint fileAttributes, out ShellFileInfo fileInfo,
        uint fileInfoSize, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}

public sealed class ExplorerDateConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date.ToLocalTime().ToString("g", culture) : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ExplorerTypeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not FilesystemItem item) return "Unknown file type";
        if (item.Directory) return "File folder";
        var extension = Path.GetExtension(item.Name);
        return extension.ToLowerInvariant() switch
        {
            ".ps1" => "PowerShell script",
            ".psm1" => "PowerShell module",
            ".psd1" => "PowerShell data file",
            ".ps1xml" => "PowerShell format file",
            ".txt" => "Text document",
            ".json" => "JSON file",
            ".xml" => "XML file",
            ".md" => "Markdown file",
            ".csv" => "CSV file",
            ".log" => "Log file",
            "" => "File",
            _ => $"{extension.TrimStart('.').ToUpperInvariant()} file"
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ExplorerSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is FilesystemItem { Directory: true }) return string.Empty;
        if (value is not FilesystemItem { Length: { } bytes }) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var amount = (double)bytes;
        var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} {units[unit]}" : $"{amount:N1} {units[unit]}";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ExplorerFoldersOnlyConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not System.Collections.IList items) return System.Windows.DependencyProperty.UnsetValue;
        var view = CollectionViewSource.GetDefaultView(items);
        view.Filter = item => item is WorkspaceTreeItemViewModel { IsDirectory: true };
        return view;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
