using LocalMcp.App.Localization;
using LocalMcp.Core.Contracts;
using LocalMcp.Core.Localization;

namespace LocalMcp.App.Features.Scripts;

/// <summary>
/// What a Python script's PEP 723 block declares, as the editor and the review show it
/// (PLAN 7h): the packages, the <c>requires-python</c> specifier, or why the block cannot be
/// used (a malformed block, or a package the allow-list refuses).
/// </summary>
/// <param name="Text">"pyserial, requests>=2", or a sentence saying there are none; null on an error.</param>
/// <param name="RequiresPython">The <c>requires-python</c> specifier, or null.</param>
/// <param name="Error">The runtime's message (<see cref="ErrorCode.Usage"/>), or null.</param>
internal sealed record PythonPackages(string? Text, string? RequiresPython, string? Error)
{
    /// <summary>Nothing read (a JavaScript script).</summary>
    public static PythonPackages None { get; } = new(null, null, null);

    /// <summary>Reads the block with <see cref="IPythonRuntime.Inspect"/>; without the runtime it says the packages cannot be read.</summary>
    public static PythonPackages Of(IPythonRuntime? runtime, string? source)
    {
        if (runtime is null)
        {
            return new PythonPackages(null, null, T.Get("Scripts.PackagesUnavailable"));
        }

        try
        {
            var info = runtime.Inspect(source ?? string.Empty);
            return new PythonPackages(
                info.Packages.Count == 0 ? T.Get("Scripts.NoPackages") : string.Join(", ", info.Packages),
                info.RequiresPython,
                null);
        }
        catch (LocalMcpException ex)
        {
            return new PythonPackages(null, null, CoreText.ForUser(ex));
        }
    }

    /// <summary>"Requires Python >=3.12", or null without a specifier.</summary>
    public string? RequiresPythonText => RequiresPython is { Length: > 0 } spec ? T.Format("Scripts.RequiresPython", spec) : null;
}
