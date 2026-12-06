using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeckAgent.Core;

/// <summary>
/// "set:&lt;name&gt;" is a bundled Lucide icon, "img:&lt;sha256&gt;" an image stored on this PC.
/// Images are always decoded and re-encoded here; the original bytes are never kept.
/// </summary>
public sealed partial class IconStore
{
    private const int Size = 192, MaxUploadBytes = 2_000_000, MaxSourcePixels = 4096;

    private readonly string _dir;

    public IconStore(string dataDir) => _dir = Path.Combine(dataDir, "icons");

    /// <summary>The bundled set as JSON: name -> SVG inner markup.</summary>
    public static byte[] SetJson { get; } = ReadResource("icons.lucide.json");

    private static readonly HashSet<string> Names =
        JsonSerializer.Deserialize<Dictionary<string, string>>(SetJson)!.Keys.ToHashSet();

    [GeneratedRegex("^img:[0-9a-f]{64}$")] private static partial Regex ImageRef();

    public static bool IsBundled(string? name) => name is not null && Names.Contains(name);

    public bool Exists(string reference) =>
        reference.StartsWith("set:", StringComparison.Ordinal)
            ? Names.Contains(reference[4..])
            : ImagePath(reference) is not null;

    /// <returns>null unless the reference names a stored image.</returns>
    public string? ImagePath(string reference)
    {
        if (!ImageRef().IsMatch(reference)) return null; // also rules out path tricks
        var path = Path.Combine(_dir, reference[4..] + ".png");
        return File.Exists(path) ? path : null;
    }

    public string AddImage(byte[] data)
    {
        if (data.Length is 0 or > MaxUploadBytes) throw new InvalidDataException(Lang.T("Bild ist leer oder größer als 2 MB."));
        try
        {
            using var stream = new MemoryStream(data);
            using var source = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (source.Width > MaxSourcePixels || source.Height > MaxSourcePixels)
                throw new InvalidDataException(Lang.T("Bild ist größer als 4096 Pixel."));
            return Store(source);
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException(Lang.T("Keine lesbare Bilddatei (PNG, JPG, GIF, BMP oder ICO)."));
        }
    }

    /// <summary>The large shell icon of a program or shortcut on a local drive.</summary>
    public string AddFromProgram(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (!Path.IsPathRooted(path))
        {
            var system = Path.Combine(Environment.SystemDirectory, path);
            var windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path);
            path = File.Exists(system) ? system : windows;
        }
        // No network paths: touching one would send this account's credentials to that host.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(path))
            throw new InvalidDataException(Lang.T("Datei nicht gefunden (nur lokale Laufwerke)."));
        if (Path.GetExtension(path).ToLowerInvariant() is not (".exe" or ".lnk" or ".ico" or ".dll"))
            throw new InvalidDataException(Lang.T("Icons gibt es nur aus .exe, .lnk, .ico oder .dll."));

        // Shell code can load third-party extensions: never run it inside the elevated agent.
        return Environment.IsPrivilegedProcess ? ExtractInHelper(path) : ExtractHere(path);
    }

    public const string ExtractSwitch = "--extract-icon";

    private string ExtractHere(string path)
    {
        // The shell wants a single-threaded apartment.
        string? result = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var icon = ShellImage(path);
                result = Store(icon);
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result ?? throw new InvalidDataException(Lang.F($"Kein Icon lesbar: {failure?.Message}"));
    }

    private string ExtractInHelper(string path)
    {
        var output = Path.Combine(Path.GetTempPath(), $"deskpanel-icon-{Guid.NewGuid():N}.png");
        Actions.UserLauncher.StartSelf(ExtractSwitch, path, output);
        for (var i = 0; i < 100; i++, Thread.Sleep(100))
        {
            if (!File.Exists(output)) continue;
            var png = File.ReadAllBytes(output);
            File.Delete(output);
            if (png.Length == 0) throw new InvalidDataException(Lang.T("Kein Icon lesbar."));
            return AddImage(png); // checked and re-encoded like any upload
        }
        throw new InvalidDataException(Lang.T("Icon konnte nicht gelesen werden (Zeitüberschreitung)."));
    }

    /// <summary>The helper side. Must run on an STA thread, without admin rights.</summary>
    public static int RunExtractHelper(string path, string output)
    {
        if (Environment.IsPrivilegedProcess) return 2;
        var temporary = output + ".tmp";
        try
        {
            using var icon = ShellImage(path);
            icon.Save(temporary, ImageFormat.Png);
        }
        catch (Exception)
        {
            File.WriteAllBytes(temporary, []); // an empty file means "failed"
        }
        // Write then rename, so the agent never reads half an image.
        File.Move(temporary, output, overwrite: true);
        return 0;
    }

    private string Store(Image source)
    {
        using var canvas = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var scale = Math.Min((float)Size / source.Width, (float)Size / source.Height);
            var (w, h) = (source.Width * scale, source.Height * scale);
            g.DrawImage(source, (Size - w) / 2, (Size - h) / 2, w, h);
        }
        using var png = new MemoryStream();
        canvas.Save(png, ImageFormat.Png);
        var bytes = png.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, hash + ".png");
        if (!File.Exists(file)) File.WriteAllBytes(file, bytes);
        return "img:" + hash;
    }

    private static byte[] ReadResource(string name)
    {
        using var stream = typeof(IconStore).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"resource {name} missing");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static Bitmap ShellImage(string path)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
        const int iconOnly = 0x4, biggerSizeOk = 0x1;
        factory.GetImage(new NativeSize { Width = 256, Height = 256 }, iconOnly | biggerSizeOk, out var handle);
        try
        {
            // Image.FromHbitmap would drop the alpha channel, so read the 32 bit pixels directly.
            var info = new NativeBitmap();
            if (GetObjectW(handle, Marshal.SizeOf<NativeBitmap>(), ref info) == 0 || info.BitsPixel != 32 || info.Bits == IntPtr.Zero)
                return Image.FromHbitmap(handle);
            using var view = new Bitmap(info.Width, info.Height, info.Width * 4, PixelFormat.Format32bppPArgb, info.Bits);
            return new Bitmap(view);
        }
        finally
        {
            DeleteObject(handle);
            Marshal.FinalReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public IntPtr Bits;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        void GetImage(NativeSize size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")] private static extern int GetObjectW(IntPtr handle, int size, ref NativeBitmap info);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
}
