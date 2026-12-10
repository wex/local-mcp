using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace LocalMcp.App.Features.Clients;

/// <summary>True gives <see cref="Visibility.Collapsed"/>, anything else <see cref="Visibility.Visible"/>.</summary>
internal sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
