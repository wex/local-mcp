using System.Collections.Concurrent;
using System.Globalization;
using System.Resources;

namespace LocalMcp.App.Localization;

/// <summary>
/// UI text by key (PLAN 7d). A key is <c>&lt;Area&gt;.&lt;Name&gt;</c>: the area names the
/// resource file next to the code that uses it, so parallel work never shares a file:
/// <c>Clients.RemoteTitle</c> reads <c>RemoteTitle</c> from <c>Features/Clients/Strings.resx</c>
/// (Finnish in <c>Strings.fi.resx</c>). Areas: every folder under <c>Features/</c>, <c>Shell</c>,
/// <c>Tray</c> (<c>Shell/Tray/</c>) and <c>Common</c> (<c>Localization/</c>, shared words such as
/// OK and Cancel). In XAML use <c>{l:T Clients.RemoteTitle}</c>. A missing key shows as
/// <c>[[key]]</c>; LocalizationTests fail on it.
/// </summary>
/// <remarks>
/// Never put a <c>Strings.cs</c> next to a <c>Strings.resx</c>: the build would name the
/// resources after the class in it, and <see cref="Get"/> would not find them.
/// </remarks>
public static class T
{
    private static readonly ConcurrentDictionary<string, ResourceManager> Managers = new(StringComparer.Ordinal);

    /// <summary>The text for <paramref name="key"/> in the current UI culture.</summary>
    public static string Get(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var dot = key.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot == key.Length - 1)
        {
            return Missing(key);
        }

        var manager = Managers.GetOrAdd(key[..dot], area => new ResourceManager(BaseName(area), typeof(T).Assembly));
        try
        {
            return manager.GetString(key[(dot + 1)..], CultureInfo.CurrentUICulture) ?? Missing(key);
        }
        catch (MissingManifestResourceException)
        {
            return Missing(key);
        }
    }

    /// <summary><see cref="Get"/> with <see cref="string.Format(IFormatProvider, string, object[])"/> in the current culture.</summary>
    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);

    /// <summary>The manifest name of an area's resources.</summary>
    public static string BaseName(string area) => area switch
    {
        "Common" => "LocalMcp.App.Localization.Strings",
        "Shell" => "LocalMcp.App.Shell.Strings",
        "Tray" => "LocalMcp.App.Shell.Tray.Strings",
        _ => $"LocalMcp.App.Features.{area}.Strings",
    };

    private static string Missing(string key) => "[[" + key + "]]";
}
