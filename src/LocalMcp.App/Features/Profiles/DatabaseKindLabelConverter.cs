using System.Globalization;
using System.Windows.Data;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Profiles;

/// <summary>Shows a <see cref="DatabaseKind"/> with its product name.</summary>
internal sealed class DatabaseKindLabelConverter : IValueConverter
{
    public static string Label(DatabaseKind kind) => kind switch
    {
        DatabaseKind.PostgreSql => "PostgreSQL",
        DatabaseKind.MySql => "MySQL / MariaDB",
        DatabaseKind.Sqlite => "SQLite",
        _ => kind.ToString(),
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DatabaseKind kind ? Label(kind) : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
