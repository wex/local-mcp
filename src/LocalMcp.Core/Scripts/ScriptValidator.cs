using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;
using LocalMcp.Core.Python;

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

        if (!Enum.IsDefined(script.Language))
        {
            throw Usage(CoreText.Message("Script.BadLanguage", script.Name));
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
    /// (PLAN 7e); only a reviewed Python script may run without asking (PLAN 7h); and a Python
    /// script's PEP 723 block must be one the runtime accepts (<see cref="ValidatePython"/>).
    /// Not checked when the file is read: a hand-edited file still loads, agents never see a
    /// script that needs review, the server honours "run without asking" for Python scripts
    /// only, and the runtime checks the block again before every run.
    /// </summary>
    public static void ValidateForSave(SavedScript script)
    {
        Validate(script);
        if (script.NeedsReview && script.EnabledForAgents)
        {
            throw Usage(CoreText.Message("Script.NeedsReview", script.Name));
        }

        if (script.RunWithoutAsking && script.Language != ScriptLanguage.Python)
        {
            throw Usage(CoreText.Message("Script.RunWithoutAskingPythonOnly", script.Name));
        }

        if (script.RunWithoutAsking && script.NeedsReview)
        {
            throw Usage(CoreText.Message("Script.RunWithoutAskingNeedsReview", script.Name));
        }

        ValidatePython(script);
    }

    /// <summary>
    /// A Python script's PEP 723 block, read as the runtime reads it (<see cref="Pep723.Parse"/>):
    /// one well-formed block with only <c>requires-python</c> and <c>dependencies</c>, packages
    /// from PyPI by name. The settings' package allow-list is not checked here: it can change
    /// after the script is saved, and the runtime applies it at every run. Nothing for JavaScript.
    /// </summary>
    public static void ValidatePython(SavedScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (script.Language != ScriptLanguage.Python)
        {
            return;
        }

        try
        {
            Pep723.Parse(script.Source);
        }
        catch (LocalMcpException ex) when (ex.Code == ErrorCode.Usage)
        {
            throw new LocalMcpException(ErrorCode.Usage, CoreText.Message("Script.PythonBlock", script.Name, ex.Message), ex);
        }
    }

    internal static LocalMcpException Usage(string message) => new(ErrorCode.Usage, message);
}
