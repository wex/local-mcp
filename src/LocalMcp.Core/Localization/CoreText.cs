using System.Globalization;
using System.Resources;

namespace LocalMcp.Core.Localization;

/// <summary>
/// Text from Core that only the user reads, by name, in the UI language (PLAN 7e): settings
/// and store problems, validation sentences, the tunnel's detail line, package refusals.
/// English in <c>Localization/Strings.resx</c>, Finnish in <c>Strings.fi.resx</c>.
/// </summary>
/// <remarks>
/// <para>
/// Text an agent reads (every <c>LocalMcpException</c> a tool returns, tool descriptions,
/// server instructions) stays English whatever the UI language: the server runs in the
/// app's process, under the same UI culture. Where one message goes both to the user and to
/// an agent, build the agent's copy with <see cref="Invariant"/>.
/// </para>
/// <para>
/// Never put a <c>Strings.cs</c> next to <c>Strings.resx</c>: the build would name the
/// resources after the class in it, and the lookups here would not find them. A missing
/// name shows as <c>[[name]]</c>.
/// </para>
/// </remarks>
public static class CoreText
{
    private static readonly ResourceManager Manager = new("LocalMcp.Core.Localization.Strings", typeof(CoreText).Assembly);

    /// <summary>The text for <paramref name="name"/> in the current UI culture.</summary>
    public static string Get(string name) => InCulture(name, CultureInfo.CurrentUICulture);

    /// <summary>The text for <paramref name="name"/> in <paramref name="culture"/>.</summary>
    public static string InCulture(string name, CultureInfo culture)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(culture);
        try
        {
            return Manager.GetString(name, culture) ?? Missing(name);
        }
        catch (MissingManifestResourceException)
        {
            return Missing(name);
        }
    }

    /// <summary><see cref="Get"/> formatted in the current culture.</summary>
    public static string Format(string name, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(name), args);

    /// <summary>The English text, formatted with the invariant culture: for anything an agent reads.</summary>
    public static string Invariant(string name, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, InCulture(name, CultureInfo.InvariantCulture), args);

    private static string Missing(string name) => "[[" + name + "]]";
}
