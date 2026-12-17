using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace PS7ScriptDesk.Shell.Dialogs;

public sealed class FilesystemIconResourceConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string key ? System.Windows.Application.Current?.TryFindResource(key) as Geometry ?? Geometry.Empty : Geometry.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
