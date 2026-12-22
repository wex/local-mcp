using System.IO;
using System.Text.Json;
using LocalMcp.Core.Runtime;

namespace LocalMcp.App.Features.Clients;

/// <summary>
/// Whether the user has confirmed, once, that turning remote access on sends query results to
/// a vendor's cloud (decision 0001, 4.6: "confirmation on first enable").
/// </summary>
internal interface IRemoteAccessNotice
{
    bool IsAcknowledged { get; }

    void Acknowledge();
}

/// <summary>
/// Keeps the confirmation in <c>remote-access-ui.json</c> in <see cref="AppPaths.MachineDirectory"/>:
/// it is an answer given by one Windows account on one computer, so a portable folder opened
/// elsewhere asks again (PLAN 7j). In an installed copy that is the settings directory, where the
/// file has always been. A missing or unreadable file means "not yet".
/// </summary>
internal sealed class FileRemoteAccessNotice : IRemoteAccessNotice
{
    public const string FileName = "remote-access-ui.json";

    private readonly string _path;
    private readonly Lock _gate = new();
    private bool? _acknowledged;

    public FileRemoteAccessNotice(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = Path.Combine(paths.MachineDirectory, FileName);
    }

    public bool IsAcknowledged
    {
        get
        {
            lock (_gate)
            {
                return _acknowledged ??= Read();
            }
        }
    }

    public void Acknowledge()
    {
        lock (_gate)
        {
            _acknowledged = true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, JsonSerializer.Serialize(new State(true)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The confirmation is asked again at the next start: safe, only a little annoying.
            }
        }
    }

    private bool Read()
    {
        try
        {
            return File.Exists(_path) && JsonSerializer.Deserialize<State>(File.ReadAllText(_path))?.DataNoticeConfirmed == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private sealed record State(bool DataNoticeConfirmed);
}
