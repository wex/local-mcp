using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace LocalMcp.App.Features.Profiles;

/// <summary>
/// Null or empty string: Collapsed, anything else: Visible. With the parameter
/// <c>Inverse</c> the other way round.
/// </summary>
internal sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is not null && (value is not string s || s.Length > 0);
        if (string.Equals(parameter as string, "Inverse", StringComparison.Ordinal))
        {
            hasValue = !hasValue;
        }

        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
