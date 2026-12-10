using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace;

/// <summary>
/// Reads the main header of a DuckDB database file before DuckDB opens it, so a file that is
/// not a DuckDB database or comes from a DuckDB with another storage format gets a clear
/// message instead of an engine error.
/// </summary>
/// <remarks>
/// The main header is the first 4 KiB: an 8-byte checksum, the magic bytes <c>DUCK</c> at
/// offset 8, the storage version number (little-endian uint64) at offset 12, four flag words,
/// then the writing library's version text (32 bytes, e.g. <c>v1.5.6</c>) at offset 52.
/// DuckDB 1.5.6 reads storage versions 64 to 68 and refuses others ("Trying to read a database
/// file with version number 69, but we can only read versions between 64 and 68"); a test
/// checks that these bounds still match the engine.
/// </remarks>
internal static class DuckDbFile
{
    /// <summary>The oldest storage version this DuckDB reads (DuckDB 0.10).</summary>
    public const ulong MinStorageVersion = 64;

    /// <summary>The newest storage version this DuckDB reads.</summary>
    public const ulong MaxStorageVersion = 68;

    private const int HeaderBytes = 84;

    /// <summary>
    /// Fails with <see cref="ErrorCode.Usage"/> unless <paramref name="path"/> starts with a DuckDB
    /// main header of a storage version this DuckDB reads. <paramref name="display"/> names the
    /// file in messages (never an absolute path).
    /// </summary>
    public static void CheckHeader(string path, string display)
    {
        var header = new byte[HeaderBytes];
        int read;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalMcpException(ErrorCode.Usage, $"'{display}' could not be read.", ex);
        }

        if (read < 20 || !header.AsSpan(8, 4).SequenceEqual("DUCK"u8))
        {
            throw new LocalMcpException(ErrorCode.Usage, $"'{display}' is not a DuckDB database file.");
        }

        var version = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(12, 8));
        if (version > MaxStorageVersion)
        {
            var writer = read >= HeaderBytes ? WriterVersion(header.AsSpan(52, 32)) : null;
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{display}' was written by a newer version of DuckDB ({(writer is null ? string.Empty : writer + ", ")}storage version {version.ToString(CultureInfo.InvariantCulture)}). "
                + $"local-mcp reads DuckDB storage versions {MinStorageVersion} to {MaxStorageVersion} (DuckDB 0.10 to 1.5). "
                + "Save the data again with an older DuckDB, or as Parquet and use workspace_import.");
        }

        if (version < MinStorageVersion)
        {
            throw new LocalMcpException(
                ErrorCode.Usage,
                $"'{display}' was written by a DuckDB older than 0.10 (storage version {version.ToString(CultureInfo.InvariantCulture)}), which local-mcp cannot read. Open it with DuckDB 0.10 or later and save it again.");
        }
    }

    /// <summary>The writer's version text when it looks like one (letters, digits, dots, dashes), else null.</summary>
    private static string? WriterVersion(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        var text = Encoding.ASCII.GetString(end < 0 ? field : field[..end]);
        return text.Length is > 0 and <= 32 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+')
            ? "DuckDB " + text
            : null;
    }
}
