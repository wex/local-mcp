using System.IO.Compression;
using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Workspace.Excel;

/// <summary>
/// Checks an <c>.xlsx</c> file as an untrusted zip before the Open XML SDK opens it, the way
/// <c>Packages/PackageReader</c> checks a project package: file size, entry count, encrypted
/// entries, each entry's unpacked size and compression ratio, and the unpacked total. Only the
/// central directory is read here. While the sheet is read, .NET's zip reader refuses an entry
/// that unpacks to more than it declares, and the SDK's <c>MaxCharactersInPart</c> stops a part
/// at <see cref="XlsxLimits.MaxEntryBytes"/>.
/// </summary>
internal static class XlsxPackageCheck
{
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] EmptyZipMagic = [0x50, 0x4B, 0x05, 0x06];
    private static readonly byte[] CompoundFileMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>Checks <paramref name="stream"/> (seekable) and leaves it at position 0.</summary>
    public static void Check(Stream stream, XlsxLimits limits)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(limits);
        if (stream.Length > limits.MaxFileBytes)
        {
            throw XlsxWorkbook.Refused($"The file is larger than an Excel import may be ({WorkspaceSettingsRules.FormatBytes(limits.MaxFileBytes)}).");
        }

        var head = new byte[8];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (read == head.Length && head.AsSpan().SequenceEqual(CompoundFileMagic))
        {
            // Password-protected .xlsx files are OLE compound files holding the encrypted package,
            // and so are old .xls files.
            throw XlsxWorkbook.Refused("The file is encrypted (password-protected) or an old binary .xls workbook. Save it in Excel without a password as an .xlsx (Excel Workbook) file.");
        }

        if (read < 4 || !(head.AsSpan(0, 4).SequenceEqual(ZipMagic) || head.AsSpan(0, 4).SequenceEqual(EmptyZipMagic)))
        {
            throw NotWorkbook(null);
        }

        stream.Position = 0;
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            CheckEntries(archive, limits);
        }
        catch (InvalidDataException ex)
        {
            throw NotWorkbook(ex);
        }

        stream.Position = 0;
    }

    private static void CheckEntries(ZipArchive archive, XlsxLimits limits)
    {
        if (archive.Entries.Count > limits.MaxEntries)
        {
            throw XlsxWorkbook.Refused($"The workbook has more parts than an import accepts ({limits.MaxEntries}).");
        }

        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.IsEncrypted)
            {
                throw XlsxWorkbook.Refused("The workbook has encrypted parts.");
            }

            if (entry.Length > limits.MaxEntryBytes)
            {
                throw XlsxWorkbook.Refused($"A part of the workbook unpacks to more than an import accepts ({WorkspaceSettingsRules.FormatBytes(limits.MaxEntryBytes)}).");
            }

            if (entry.Length > limits.RatioCheckAboveBytes && entry.Length > Math.Max(entry.CompressedLength, 1) * limits.MaxCompressionRatio)
            {
                throw XlsxWorkbook.Refused("A part of the workbook unpacks to far more than its packed size, which no real workbook does.");
            }

            total += entry.Length;
            if (total > limits.MaxTotalBytes)
            {
                throw XlsxWorkbook.Refused($"The workbook unpacks to more than an import accepts ({WorkspaceSettingsRules.FormatBytes(limits.MaxTotalBytes)}).");
            }
        }
    }

    private static LocalMcpException NotWorkbook(Exception? inner) =>
        XlsxWorkbook.Refused("The file is not an Excel .xlsx workbook (it is not a zip archive, or the archive is damaged).", inner);
}
