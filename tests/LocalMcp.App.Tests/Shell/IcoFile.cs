using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalMcp.App.Shell.Tray;

namespace LocalMcp.App.Tests.Shell;

/// <summary>
/// Writes and reads Windows .ico files. Generates <c>assets/local-mcp.ico</c> (the icon of
/// LocalMcp.exe, the bridge, Setup.exe and the shortcuts) from <see cref="AppIcon"/>'s running
/// drawing, so every icon matches the tray. Regenerate with <c>build/make-icon.ps1</c>.
/// </summary>
internal static class IcoFile
{
    /// <summary>The sizes in the icon: the shell's small, medium, large and jumbo icons at 100-200 % scaling.</summary>
    public static readonly IReadOnlyList<int> Sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];

    /// <summary>Images at this size and above are stored as PNG, smaller ones as 32-bit DIBs.</summary>
    public const int PngFromSize = 256;

    private const int DirectorySize = 6;
    private const int EntrySize = 16;
    private const int BitmapInfoHeaderSize = 40;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>One image in an .ico file, as stored.</summary>
    public sealed record Entry(int Width, int Height, int BitCount, byte[] Data)
    {
        public bool IsPng => Data.AsSpan().StartsWith(PngSignature);
    }

    /// <summary>The repository's icon file (<c>assets/local-mcp.ico</c>).</summary>
    public static string RepositoryIconPath => Path.Combine(FindRepositoryRoot(), "assets", "local-mcp.ico");

    /// <summary>Renders the app icon at every size and encodes it as an .ico. Must run on an STA thread.</summary>
    public static byte[] Generate() =>
        Write(Sizes.Select(size => (BitmapSource)AppIcon.Render(size, paused: false)).ToList());

    /// <summary>Encodes square images as an .ico, in the order given.</summary>
    public static byte[] Write(IReadOnlyList<BitmapSource> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        var payloads = images.Select(Encode).ToList();

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0); // reserved
        writer.Write((ushort)1); // type: icon
        writer.Write((ushort)images.Count);

        var offset = DirectorySize + (EntrySize * images.Count);
        for (var i = 0; i < images.Count; i++)
        {
            var size = images[i].PixelWidth;
            writer.Write((byte)(size >= 256 ? 0 : size)); // 0 means 256
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0); // colour count: not palettised
            writer.Write((byte)0); // reserved
            writer.Write((ushort)1); // planes
            writer.Write((ushort)32); // bits per pixel
            writer.Write(payloads[i].Length);
            writer.Write(offset);
            offset += payloads[i].Length;
        }

        foreach (var payload in payloads)
        {
            writer.Write(payload);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Reads the directory and image data of an .ico file.</summary>
    public static IReadOnlyList<Entry> Read(byte[] ico)
    {
        ArgumentNullException.ThrowIfNull(ico);
        var span = ico.AsSpan();
        if (span.Length < DirectorySize || BinaryPrimitives.ReadUInt16LittleEndian(span) != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(span[2..]) != 1)
        {
            throw new InvalidDataException("Not an .ico file.");
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
        var entries = new List<Entry>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = span.Slice(DirectorySize + (i * EntrySize), EntrySize);
            var width = entry[0] == 0 ? 256 : entry[0];
            var height = entry[1] == 0 ? 256 : entry[1];
            var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]);
            var length = BinaryPrimitives.ReadInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadInt32LittleEndian(entry[12..]);
            if (offset < 0 || length <= 0 || offset > ico.Length - length)
            {
                throw new InvalidDataException($"Icon entry {i} points outside the file.");
            }

            entries.Add(new Entry(width, height, bitCount, span.Slice(offset, length).ToArray()));
        }

        return entries;
    }

    /// <summary>Decodes an entry to straight-alpha BGRA pixels, top row first.</summary>
    public static byte[] DecodePixels(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.IsPng)
        {
            using var stream = new MemoryStream(entry.Data);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            return Pixels(frame);
        }

        var header = entry.Data.AsSpan();
        var width = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(header[8..]) / 2; // colour rows + mask rows
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        if (bitCount != 32 || width != entry.Width || height != entry.Height)
        {
            throw new InvalidDataException("Only 32-bit DIB entries matching their directory size are supported.");
        }

        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var row = 0; row < height; row++)
        {
            // DIB rows are stored bottom-up.
            header.Slice(BitmapInfoHeaderSize + ((height - 1 - row) * stride), stride).CopyTo(pixels.AsSpan(row * stride));
        }

        return pixels;
    }

    /// <summary>The pixels of <paramref name="source"/> as straight-alpha BGRA, top row first.</summary>
    public static byte[] Pixels(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static byte[] Encode(BitmapSource image)
    {
        if (image.PixelWidth != image.PixelHeight || image.PixelWidth is < 1 or > 256)
        {
            throw new ArgumentException("Icon images must be square, 1-256 px.", nameof(image));
        }

        return image.PixelWidth >= PngFromSize ? EncodePng(image) : EncodeDib(image);
    }

    private static byte[] EncodePng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // A BITMAPINFOHEADER, the 32-bit colour rows and the 1-bit AND mask, both bottom-up. The
    // header's height counts both (twice the image height). Windows uses the alpha channel; the
    // mask marks fully transparent pixels for anything that does not.
    private static byte[] EncodeDib(BitmapSource image)
    {
        var size = image.PixelWidth;
        var pixels = Pixels(image);
        var stride = size * 4;
        var maskStride = ((size + 31) / 32) * 4;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(BitmapInfoHeaderSize);
        writer.Write(size);
        writer.Write(size * 2);
        writer.Write((ushort)1); // planes
        writer.Write((ushort)32); // bits per pixel
        writer.Write(0); // BI_RGB
        writer.Write((stride + maskStride) * size);
        writer.Write(0); // x pixels per metre
        writer.Write(0); // y pixels per metre
        writer.Write(0); // colours used
        writer.Write(0); // important colours

        for (var row = size - 1; row >= 0; row--)
        {
            writer.Write(pixels, row * stride, stride);
        }

        var mask = new byte[maskStride];
        for (var row = size - 1; row >= 0; row--)
        {
            Array.Clear(mask);
            for (var x = 0; x < size; x++)
            {
                if (pixels[(row * stride) + (x * 4) + 3] == 0)
                {
                    mask[x / 8] |= (byte)(0x80 >> (x % 8));
                }
            }

            writer.Write(mask);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LocalMcp.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("LocalMcp.slnx not found above " + AppContext.BaseDirectory);
    }
}
