using System.Globalization;
using LocalMcp.App.Localization;

namespace LocalMcp.App.Features.Workspace;

/// <summary>
/// Sizes for the UI: the units of <c>WorkspaceSettingsRules.FormatBytes</c> (which formats for
/// agents, in the invariant culture) with the number in the current culture, e.g. <c>15,9 GiB</c>
/// under Finnish regional settings.
/// </summary>
internal static class ByteSize
{
    private const long KiB = 1024;
    private const long MiB = 1024 * KiB;
    private const long GiB = 1024 * MiB;

    public static string Format(long bytes)
    {
        var culture = CultureInfo.CurrentCulture;
        if (bytes >= GiB)
        {
            var gib = (double)bytes / GiB;
            return (gib % 1 == 0 ? gib.ToString("0", culture) : gib.ToString("0.0", culture)) + " GiB";
        }

        if (bytes >= MiB)
        {
            return (bytes / MiB).ToString(culture) + " MiB";
        }

        if (bytes >= KiB)
        {
            return (bytes / KiB).ToString(culture) + " KiB";
        }

        return T.Format("Workspace.BytesValue", bytes.ToString(culture));
    }
}
