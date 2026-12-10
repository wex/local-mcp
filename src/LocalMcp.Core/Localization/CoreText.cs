using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Localization;

/// <summary>
/// Text from Core that the user reads, by name, in the UI language (PLAN 7e): settings
/// and store problems, validation sentences, the tunnel's detail line, package refusals.
/// English in <c>Localization/Strings.resx</c>, Finnish in <c>Strings.fi.resx</c>.
/// </summary>
/// <remarks>
/// <para>
/// Text an agent reads (every <c>LocalMcpException</c> a tool returns, tool descriptions,
/// server instructions) stays English whatever the UI language: the server runs in the
/// app's process, under the same UI culture. So a message that can reach an agent is built
/// with <see cref="Message"/> (or thrown with <see cref="Error(ErrorCode, string, object?[])"/>):
/// the string itself is the English text, and the copy in the UI language rides along with
/// that string object. The UI asks for it with <see cref="ForUser(string?)"/>; anything else
/// (an agent, the activity log, the app log) just uses the string and gets English. Text only
/// the UI reads (a settings file's problem, a <c>Check()</c> sentence, the tunnel's detail
/// line) is built the same way, so every Core text follows one rule: Core strings are English,
/// the UI shows <see cref="ForUser(string?)"/>.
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

    /// <summary>The copy in the UI language of strings built by <see cref="Message"/>, keyed by the string object.</summary>
    private static readonly ConditionalWeakTable<string, string> UserCopies = new();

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

    /// <summary>
    /// The English text of <paramref name="name"/> (<see cref="Invariant"/>), carrying its copy
    /// in the UI language for <see cref="ForUser(string?)"/>. A string argument that was itself
    /// built here goes into the copy in the UI language too.
    /// </summary>
    public static string Message(string name, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var user = string.Format(CultureInfo.CurrentCulture, Get(name), [.. args.Select(a => a is string s ? ForUser(s) : a)]);
        return Pair(Invariant(name, args), user);
    }

    /// <summary>
    /// <paramref name="english"/> as a new string object that carries <paramref name="user"/>,
    /// its copy in the UI language.
    /// </summary>
    public static string Pair(string english, string user)
    {
        ArgumentNullException.ThrowIfNull(english);
        ArgumentNullException.ThrowIfNull(user);
        if (english.Length == 0)
        {
            return english;
        }

        // A string object of its own, so a shared one (a resource, a literal) never gets a copy.
        var text = new string(english.AsSpan());
        UserCopies.AddOrUpdate(text, user);
        return text;
    }

    /// <summary>The parts joined by <paramref name="separator"/>, in English and in the UI language.</summary>
    public static string Join(string separator, IEnumerable<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var list = parts.ToList();
        return Pair(string.Join(separator, list), string.Join(separator, list.Select(p => ForUser(p))));
    }

    /// <summary>
    /// The copy of <paramref name="text"/> in the UI language when Core built it with
    /// <see cref="Message"/>; otherwise <paramref name="text"/> as it is (text from a driver,
    /// Windows or a test fake).
    /// </summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? ForUser(string? text) =>
        text is not null && UserCopies.TryGetValue(text, out var user) ? user : text;

    /// <summary><see cref="ForUser(string?)"/> of the exception's message.</summary>
    public static string ForUser(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return ForUser(exception.Message);
    }

    /// <summary>A <see cref="LocalMcpException"/> whose message is <see cref="Message"/>: English, with the user's copy.</summary>
    public static LocalMcpException Error(ErrorCode code, string name, params object?[] args) =>
        new(code, Message(name, args));

    /// <summary><see cref="Error(ErrorCode, string, object?[])"/> with an inner exception.</summary>
    public static LocalMcpException Error(ErrorCode code, Exception? innerException, string name, params object?[] args) =>
        new(code, Message(name, args), innerException);

    private static string Missing(string name) => "[[" + name + "]]";
}
