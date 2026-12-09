namespace LocalMcp.App.Shell;

/// <summary>Command-line switches the shell handles itself; the rest go to the host.</summary>
/// <param name="StartMinimized">Start in the tray without showing the window (used by "Start with Windows").</param>
/// <param name="HostArguments">The remaining arguments, passed on to the host builder.</param>
public sealed record ShellOptions(bool StartMinimized, IReadOnlyList<string> HostArguments)
{
    public const string MinimizedSwitch = Core.Contracts.WellKnownNames.StartMinimizedArgument;

    public static ShellOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var minimized = false;
        var rest = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (string.Equals(arg, MinimizedSwitch, StringComparison.OrdinalIgnoreCase))
            {
                minimized = true;
            }
            else
            {
                rest.Add(arg);
            }
        }

        return new ShellOptions(minimized, rest);
    }
}
