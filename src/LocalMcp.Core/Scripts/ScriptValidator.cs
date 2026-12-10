using LocalMcp.Core.Contracts;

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

    public const string NameRule =
        "A script name must be 1-64 characters long, use only the letters A-Z and a-z, digits, '.', '_' and '-', and contain at least one letter or digit.";

    public const string ParameterNameRule =
        "A parameter name must be 1-64 characters long and use only the letters A-Z and a-z, digits and '_'.";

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
            throw Usage("The script has no id.");
        }

        if (!IsValidName(script.Name))
        {
            throw Usage(NameRule);
        }

        if ((script.Description?.Length ?? 0) > MaxDescriptionLength)
        {
            throw Usage($"The description of script '{script.Name}' is longer than {MaxDescriptionLength} characters.");
        }

        if (string.IsNullOrWhiteSpace(script.Source))
        {
            throw Usage($"Script '{script.Name}' has no source.");
        }

        if (script.Parameters is null)
        {
            throw Usage($"Script '{script.Name}' has no parameter list.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        foreach (var parameter in script.Parameters)
        {
            position++;
            if (parameter is null)
            {
                throw Usage($"Parameter {position} of script '{script.Name}' is missing.");
            }

            if (!IsValidParameterName(parameter.Name))
            {
                throw Usage($"Parameter {position} of script '{script.Name}' has an invalid name. {ParameterNameRule}");
            }

            if (!seen.Add(parameter.Name))
            {
                throw Usage($"Script '{script.Name}' has more than one parameter named '{parameter.Name}'.");
            }

            if ((parameter.Description?.Length ?? 0) > MaxParameterDescriptionLength)
            {
                throw Usage($"The description of parameter '{parameter.Name}' is longer than {MaxParameterDescriptionLength} characters.");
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
            throw Usage($"Script '{script.Name}' needs review before it can be enabled for agents. Review it on the Scripts page.");
        }
    }

    internal static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
}
