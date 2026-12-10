using System.Globalization;
using System.Windows.Data;
using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;

namespace LocalMcp.App.Features.Profiles;

/// <summary>The second line of a profile in the list: its database kind and write mode.</summary>
internal sealed class ProfileSummaryConverter : IValueConverter
{
    /// <summary>The short name of a write mode, as the glossary has it (Never / Ask / Allow).</summary>
    public static string WriteModeLabel(WriteMode mode) => mode switch
    {
        WriteMode.Never => T.Get("Profiles.WriteModeNever"),
        WriteMode.Ask => T.Get("Profiles.WriteModeAsk"),
        WriteMode.Allow => T.Get("Profiles.WriteModeAllow"),
        _ => mode.ToString(),
    };

    public static string Summary(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return DatabaseKindLabelConverter.Label(profile.Kind) + "  ·  " + T.Format("Profiles.ListWriteMode", WriteModeLabel(profile.WriteMode));
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Profile profile ? Summary(profile) : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
