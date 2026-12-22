using System.IO;
using Microsoft.Win32;

namespace LocalMcp.App.Shell;

/// <summary>
/// The per-user Run key (<c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>), behind an
/// interface so tests never write the real registry.
/// </summary>
public interface IRunKey
{
    string? GetValue(string name);

    void SetValue(string name, string value);

    /// <summary>Removes the value; does nothing if it is missing.</summary>
    void DeleteValue(string name);
}

/// <summary>The real <see cref="IRunKey"/> under HKEY_CURRENT_USER.</summary>
public sealed class CurrentUserRunKey : IRunKey
{
    public const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? GetValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
        return key?.GetValue(name) as string;
    }

    public void SetValue(string name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
        key.SetValue(name, value, RegistryValueKind.String);
    }

    public void DeleteValue(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>
/// "Start with Windows" (SPEC 4.2). The Run key is the source of truth: the setting is on when
/// our value is present. The registered command starts the app in the tray.
/// </summary>
public sealed class StartupRegistration
{
    /// <summary>Name of the value under the Run key.</summary>
    public const string ValueName = "local-mcp";

    private readonly IRunKey _runKey;
    private readonly string _executablePath;
    private readonly Func<string, bool> _fileExists;

    /// <param name="runKey">The Run key.</param>
    /// <param name="executablePath">Full path of the app's executable.</param>
    /// <param name="fileExists">File check used by <see cref="RepairIfStale"/>; defaults to <see cref="File.Exists(string)"/>.</param>
    public StartupRegistration(IRunKey runKey, string executablePath, Func<string, bool>? fileExists = null)
    {
        ArgumentNullException.ThrowIfNull(runKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        _runKey = runKey;
        _executablePath = executablePath;
        _fileExists = fileExists ?? File.Exists;
    }

    /// <summary>
    /// False in a portable copy (PLAN 7j): its folder may move, and a registration would be left
    /// behind in the registry of a computer the folder has left. The switch is then not shown,
    /// and nothing here writes the Run key: a registration of another copy stays as it is.
    /// </summary>
    public bool IsOffered { get; init; } = true;

    /// <summary>The command written to the Run key: quoted executable path and the tray switch.</summary>
    public string Command => $"\"{_executablePath}\" {ShellOptions.MinimizedSwitch}";

    public bool IsEnabled => !string.IsNullOrWhiteSpace(_runKey.GetValue(ValueName));

    public void Enable()
    {
        if (!IsOffered)
        {
            throw new InvalidOperationException("Start with Windows is not offered in a portable copy.");
        }

        _runKey.SetValue(ValueName, Command);
    }

    public void Disable() => _runKey.DeleteValue(ValueName);

    /// <summary>
    /// If the setting is on but the registered executable no longer exists (the app moved),
    /// points it at this executable. A registration of another existing copy is left alone, and
    /// a copy that does not offer the setting (<see cref="IsOffered"/>) repairs nothing.
    /// </summary>
    /// <returns>True if the value was rewritten.</returns>
    public bool RepairIfStale()
    {
        if (!IsOffered)
        {
            return false;
        }

        var current = _runKey.GetValue(ValueName);
        if (string.IsNullOrWhiteSpace(current))
        {
            return false;
        }

        var path = ExtractExecutablePath(current);
        if (path is not null && _fileExists(path))
        {
            return false;
        }

        Enable();
        return true;
    }

    /// <summary>The executable part of a Run command: the quoted part, or everything up to the first space.</summary>
    public static string? ExtractExecutablePath(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var text = command.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var space = text.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? text : text[..space];
    }
}
