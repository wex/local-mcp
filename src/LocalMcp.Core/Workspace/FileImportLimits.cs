namespace LocalMcp.Core.Workspace;

/// <summary>
/// Caps on the untrusted files <c>workspace_import</c> reads as JSON, NDJSON and Excel (WP 8D).
/// Not user settings: the defaults are what the app uses, and tests lower them through
/// <see cref="WorkspaceEngineSettings.FileLimits"/>. What a file adds to the workspace is capped
/// by the workspace size cap as for every import, and the whole import by the import/export
/// timeout.
/// </summary>
internal sealed record FileImportLimits
{
    public static FileImportLimits Default { get; } = new();

    public JsonFileLimits Json { get; init; } = new();

    public XlsxLimits Xlsx { get; init; } = new();
}

/// <summary>Caps on a JSON or NDJSON file, checked by <see cref="JsonFileCheck"/> before DuckDB reads it.</summary>
internal sealed record JsonFileLimits
{
    /// <summary>The file on disk (default 10 GiB, the default workspace size cap).</summary>
    public long MaxFileBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    /// <summary>
    /// Nesting of objects and arrays, counted from the top of the file as System.Text.Json counts
    /// it (a top-level array of flat objects is 2 deep). Also <c>read_json</c>'s
    /// <c>maximum_depth</c>, the depth to which it infers STRUCT and LIST types.
    /// </summary>
    public int MaxDepth { get; init; } = 64;

    /// <summary>
    /// One row: an element of a top-level array, or a top-level object (one line of NDJSON).
    /// Also <c>read_json</c>'s <c>maximum_object_size</c> (DuckDB's own default is 16 MiB).
    /// </summary>
    public int MaxObjectBytes { get; init; } = 64 * 1024 * 1024;
}

/// <summary>
/// Caps on an Excel workbook (<c>.xlsx</c>, a zip of XML parts), checked before the Open XML SDK
/// opens it (<see cref="Excel.XlsxPackageCheck"/>) and while the sheet is read
/// (<see cref="Excel.XlsxWorkbook"/>). The row, column and cell caps are Excel's own limits.
/// </summary>
internal sealed record XlsxLimits
{
    /// <summary>The file on disk.</summary>
    public long MaxFileBytes { get; init; } = 1L * 1024 * 1024 * 1024;

    /// <summary>Entries in the zip (parts, relationships, anything else).</summary>
    public int MaxEntries { get; init; } = 10_000;

    /// <summary>
    /// The unpacked size of one entry. Also the Open XML SDK's <c>MaxCharactersInPart</c>, so a
    /// part that unpacks to more than it declares stops there too.
    /// </summary>
    public long MaxEntryBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>All entries unpacked together.</summary>
    public long MaxTotalBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    /// <summary>
    /// The highest unpacked-to-packed ratio of an entry larger than
    /// <see cref="RatioCheckAboveBytes"/>. Real sheets pack about 5 to 30 times; a zip bomb
    /// packs about a thousand times.
    /// </summary>
    public int MaxCompressionRatio { get; init; } = 100;

    /// <summary>Smaller entries are bounded by their size caps alone.</summary>
    public long RatioCheckAboveBytes { get; init; } = 1024 * 1024;

    /// <summary>Strings in the shared-strings part, all of which are held in memory.</summary>
    public int MaxSharedStrings { get; init; } = 4_000_000;

    /// <summary>Characters of all shared strings together.</summary>
    public long MaxSharedStringChars { get; init; } = 64L * 1024 * 1024;

    /// <summary>Cell formats (<c>cellXfs</c>) in the styles part.</summary>
    public int MaxCellFormats { get; init; } = 200_000;

    /// <summary>Rows of a sheet: Excel's 1,048,576.</summary>
    public int MaxRows { get; init; } = 1_048_576;

    /// <summary>Columns of a sheet: Excel's 16,384 (A to XFD).</summary>
    public int MaxColumns { get; init; } = 16_384;

    /// <summary>Characters in one cell: Excel's 32,767.</summary>
    public int MaxCellChars { get; init; } = 32_767;
}
