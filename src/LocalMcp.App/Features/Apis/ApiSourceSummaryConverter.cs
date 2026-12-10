using System.Globalization;
using System.Windows.Data;
using LocalMcp.App.Features.Profiles;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Apis;

/// <summary>The second line of an API source in the list: its kind and write mode.</summary>
internal sealed class ApiSourceSummaryConverter : IValueConverter
{
    public static string Summary(ApiSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ApiSourceEditorViewModel.KindLabel(source.Kind) + "  ·  "
            + T.Format("Apis.ListWriteMode", ProfileSummaryConverter.WriteModeLabel(source.WriteMode));
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ApiSource source ? Summary(source) : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
