using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Scripting.Python;

/// <summary>
/// The whole environment of every uv process, built from scratch (PLAN 7h): nothing from the
/// app's own environment, so no secret, connection string or user setting reaches uv or a script.
/// </summary>
/// <remarks>
/// <para>Windows basics: <c>SystemRoot</c>, <c>windir</c>, <c>TEMP</c>/<c>TMP</c> (the run's
/// folder, or a private temp folder), <c>USERPROFILE</c>, <c>LOCALAPPDATA</c>, <c>APPDATA</c>,
/// and <c>PATH</c> holding only System32 and uv's folder. Three machine facts some packages read
/// from the environment are computed, not copied: <c>PROCESSOR_ARCHITECTURE</c>
/// (<c>platform.machine()</c>), <c>NUMBER_OF_PROCESSORS</c> and <c>USERNAME</c>
/// (<c>getpass.getuser()</c>).</para>
/// <para>uv: its folders in the app's data (<see cref="PythonFolders"/>), <c>UV_NO_CONFIG</c> (no
/// user or system <c>uv.toml</c>; runs also pass <c>--managed-python</c>, so uv never takes a
/// Python found on the machine), <c>UV_PYTHON_DOWNLOADS=never</c> except while installing, PyPI as the only
/// index, the system certificate store, no progress bars or colours, and the system proxy for
/// pypi.org as <c>HTTPS_PROXY</c>/<c>HTTP_PROXY</c> when there is one.</para>
/// <para>Python: no user site-packages, no script folder on <c>sys.path</c>, UTF-8 everywhere,
/// unbuffered output (so the console keeps what a killed script printed); for a run, the
/// bridge's pipe, token and module folder.</para>
/// </remarks>
internal static class PythonEnvironment
{
    public const string DefaultIndex = "https://pypi.org/simple";

    public static Dictionary<string, string> Build(PythonFolders folders, string temp, Uri? proxy, bool allowPythonDownloads, IPythonHostBridge? bridge = null, bool offline = false)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentException.ThrowIfNullOrEmpty(temp);

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows,
            ["windir"] = windows,
            ["TEMP"] = temp,
            ["TMP"] = temp,
            ["USERPROFILE"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["APPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["PATH"] = string.Join(';', Environment.GetFolderPath(Environment.SpecialFolder.System), folders.Uv),
            ["PROCESSOR_ARCHITECTURE"] = ProcessorArchitecture(),
            ["NUMBER_OF_PROCESSORS"] = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture),
            ["USERNAME"] = Environment.UserName,

            ["UV_PYTHON_INSTALL_DIR"] = folders.CPython,
            ["UV_CACHE_DIR"] = folders.Cache,
            ["UV_TOOL_DIR"] = folders.Tools,
            ["UV_PYTHON_BIN_DIR"] = folders.Bin,
            ["UV_TOOL_BIN_DIR"] = folders.Bin,
            ["UV_NO_CONFIG"] = "1",
            ["UV_PYTHON_DOWNLOADS"] = allowPythonDownloads ? "manual" : "never",
            ["UV_SYSTEM_CERTS"] = "1",
            ["UV_DEFAULT_INDEX"] = DefaultIndex,
            ["UV_NO_PROGRESS"] = "1",
            ["NO_COLOR"] = "1",

            ["PYTHONNOUSERSITE"] = "1",
            ["PYTHONSAFEPATH"] = "1",
            ["PYTHONUTF8"] = "1",
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUNBUFFERED"] = "1",
        };

        if (offline)
        {
            // Without this uv asks PyPI again once its copies of the index pages are over ten
            // minutes old, and a run with every package already in the cache fails after its
            // retries (PLAN 7j).
            env["UV_OFFLINE"] = "1";
        }

        if (proxy is not null)
        {
            env["HTTPS_PROXY"] = proxy.AbsoluteUri;
            env["HTTP_PROXY"] = proxy.AbsoluteUri;
        }

        if (bridge is not null)
        {
            env["LOCALMCP_PIPE"] = bridge.PipeName;
            env["LOCALMCP_TOKEN"] = bridge.Token;
            env["PYTHONPATH"] = bridge.ModuleDirectory;
        }

        return env;
    }

    /// <summary>
    /// The proxy Windows would use for PyPI (WinINet settings, PAC scripts resolved), or null for
    /// a direct connection.
    /// </summary>
    public static Uri? SystemProxy()
    {
        var target = new Uri(DefaultIndex);
        try
        {
            var proxy = WebRequest.GetSystemWebProxy();
            if (proxy.IsBypassed(target))
            {
                return null;
            }

            var resolved = proxy.GetProxy(target);
            return resolved is null || resolved == target || !(resolved.Scheme is "http" or "https") ? null : resolved;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException or WebException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static string ProcessorArchitecture() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.Arm64 => "ARM64",
        Architecture.X86 => "x86",
        _ => "AMD64",
    };
}
