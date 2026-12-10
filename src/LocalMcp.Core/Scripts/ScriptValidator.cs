using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.Core.Scripts;

/// <summary>
/// The rules <see cref="IScriptLibrary.SaveAsync"/> enforces on one script (SPEC 9.5). Every
/// failure is a <see cref="LocalMcpException"/> with <see cref="ErrorCode.Usage"/> whose message
/// the app can show as it is. Name uniqueness is the store's job.
/// </summary>
internal static class ScriptValidator
{
    public const int MaxNameLength = 64;

    public const int MaxParameterNameLength = 64;

    /// <summary>A script's description is shown to agents in <c>list_saved_scripts</c>; this keeps it a description.</summary>
    public const int MaxDescriptionLength = 4000;

    public const int MaxParameterDescriptionLength = 1000;

    public static string NameRule => CoreText.Message("Script.NameRule");

    public static string ParameterNameRule => CoreText.Message("Script.ParameterNameRule");

    /// <summary>[A-Za-z0-9._-], 1-64 characters, at least one letter or digit.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return false;
        }

        var hasLetterOrDigit = false;
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                hasLetterOrDigit = true;
            }
            else if (c is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return hasLetterOrDigit;
    }

    /// <summary>[A-Za-z0-9_], 1-64 characters.</summary>
    public static bool IsValidParameterName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxParameterNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Checks one script on its own.</summary>
    public static void Validate(SavedScript script)
    {
        ArgumentNullException.ThrowIfNull(script);

        if (script.Id == Guid.Empty)
        {
            throw Usage(CoreText.Message("Script.NoId"));
        }

        if (!IsValidName(script.Name))
        {
            throw Usage(NameRule);
        }

        if ((script.Description?.Length ?? 0) > MaxDescriptionLength)
        {
            throw Usage(CoreText.Message("Script.DescriptionTooLong", script.Name, MaxDescriptionLength));
        }

        if (string.IsNullOrWhiteSpace(script.Source))
        {
            throw Usage(CoreText.Message("Script.NoSource", script.Name));
        }

        if (script.Parameters is null)
        {
            throw Usage(CoreText.Message("Script.NoParameterList", script.Name));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var parameter in script.Parameters)
        {
            position++;
            if (parameter is null)
            {
                throw Usage(CoreText.Message("Script.ParameterMissing", position, script.Name));
            }

            if (!IsValidParameterName(parameter.Name))
            {
                throw Usage(CoreText.Message("Script.ParameterBadName", position, script.Name, ParameterNameRule));
            }

            if (!seen.Add(parameter.Name))
            {
                throw Usage(CoreText.Message("Script.ParameterTwice", script.Name, parameter.Name));
            }

            if ((parameter.Description?.Length ?? 0) > MaxParameterDescriptionLength)
            {
                throw Usage(CoreText.Message("Script.ParameterDescriptionTooLong", parameter.Name, MaxParameterDescriptionLength));
            }
        }
    }

    /// <summary>
    /// What <see cref="IScriptLibrary.SaveAsync"/> adds to <see cref="Validate"/>: a script that
    /// needs review cannot be stored enabled for agents, so enabling goes through the review
    /// (PLAN 7e). Not checked when the file is read: a hand-edited file with both flags still
    /// loads, and agents never see such a script anyway.
    /// </summary>
    public static void ValidateForSave(SavedScript script)
    {
        Validate(script);
        if (script.NeedsReview && script.EnabledForAgents)
        {
            throw Usage(CoreText.Message("Script.NeedsReview", script.Name));
        }
    }

    internal static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
}
