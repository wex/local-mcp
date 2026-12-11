namespace LocalMcp.Server.Tools.Python.Bridge;

/// <summary>
/// The <c>localmcp</c> Python package, embedded in this assembly (<c>localmcp/*.py</c> next to
/// this file, logical names <c>LocalMcp.Python/localmcp/...</c>) and written into each run's folder.
/// </summary>
internal static class PythonModule
{
    private const string Prefix = "LocalMcp.Python/";

    /// <summary>The package's files, relative to the module folder with forward slashes (e.g. <c>localmcp/__init__.py</c>).</summary>
    public static IReadOnlyList<string> Files { get; } =
        [.. typeof(PythonModule).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..])
            .Order(StringComparer.Ordinal)];

    /// <summary>Writes the package into <paramref name="directory"/>, which then goes on <c>PYTHONPATH</c>.</summary>
    public static async Task WriteAsync(string directory, CancellationToken cancellationToken)
    {
        if (Files.Count == 0)
        {
            throw new InvalidOperationException("The localmcp Python package is missing from the app.");
        }

        var assembly = typeof(PythonModule).Assembly;
        foreach (var file in Files)
        {
            var target = Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var source = assembly.GetManifestResourceStream(Prefix + file)
                ?? throw new InvalidOperationException($"The embedded file {file} cannot be read.");
            await using (source.ConfigureAwait(false))
            {
                var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                await using (output.ConfigureAwait(false))
                {
                    await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}
