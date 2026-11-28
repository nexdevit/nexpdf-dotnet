using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nexdevit.NexPdf;

/// <summary>
/// A PDF document. Every C function that takes a document is a method (NexPdf.Generated.cs); options are
/// the same JSON strings as in every NexPDF SDK. Dispose it to free the native memory at once; a finalizer
/// frees a document that was not disposed. Not thread-safe: use one document from one thread at a time.
/// </summary>
public sealed partial class NexPdfDocument : IDisposable
{
    private IntPtr _handle;

    private NexPdfDocument(IntPtr handle) => _handle = handle;

    internal static NexPdfDocument Adopt(IntPtr handle) =>
        handle != IntPtr.Zero ? new NexPdfDocument(handle) : throw Native.Failure();

    internal IntPtr Handle
    {
        get
        {
            ThrowIfDisposed();
            return _handle;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(NexPdfDocument));
    }

    /// <summary>Opens a PDF (or a JPEG/PNG/TIFF picture) from bytes; Word, Excel and PowerPoint files are
    /// converted. <paramref name="password"/> opens encrypted files.</summary>
    public static NexPdfDocument OpenBytes(byte[] data, string? password = null)
    {
        if (password != null) return OpenBytesWithPassword(data, password);
        if (data.Length >= 4 && data[0] == (byte)'P' && data[1] == (byte)'K' && data[2] == 3 && data[3] == 4) return OpenOffice(data);
        Native.nexpdf_clear_error();
        return Adopt(Native.nexpdf_open_bytes(data, (nuint)data.Length));
    }

    /// <summary>Opens a file; see <see cref="OpenBytes"/>.</summary>
    public static NexPdfDocument Open(string path, string? password = null) => OpenBytes(File.ReadAllBytes(path), password);

    /// <summary>HTML to a new PDF (module: conversion).</summary>
    public static NexPdfDocument FromHtml(string html) => NexPdfSdk.FromHtml(html);

    /// <summary>Word / Excel / PowerPoint to a new PDF (module: conversion).</summary>
    public static NexPdfDocument OpenOffice(byte[] data) => NexPdfSdk.OpenOffice(data);

    /// <summary>EPUB, FictionBook, XPS/OpenXPS or CBZ to a new PDF (module: conversion).</summary>
    public static NexPdfDocument OpenEbook(byte[] data) => NexPdfSdk.OpenEbook(data);

    /// <summary>JPEG / PNG / TIFF to a new PDF, one page per picture.</summary>
    public static NexPdfDocument OpenImage(byte[] data) => NexPdfSdk.OpenImage(data);

    public static NexPdfDocument OpenBytesWithPassword(byte[] data, string password) => NexPdfSdk.OpenBytesWithPassword(data, password);

    /// <summary>Number of pages.</summary>
    public int PageCount
    {
        get
        {
            Native.nexpdf_clear_error();
            return Native.Checked(Native.nexpdf_page_count(Handle));
        }
    }

    /// <summary>Writes the document; <paramref name="linearized"/> writes a "Fast Web View" file.</summary>
    public void Save(string path, bool linearized = false) => File.WriteAllBytes(path, linearized ? SaveLinearized() : SaveBytes());

    /// <summary>An independent copy (for undo snapshots or work on another thread).</summary>
    public NexPdfDocument Copy() => OpenBytes(SaveBytes());

    public bool IsDisposed => _handle == IntPtr.Zero;

    /// <summary>How <paramref name="page"/> is displayed and the transform between PDF and display coordinates.</summary>
    public NexPdfPageView PageView(int page)
    {
        var json = PageViewJson(page);
        return json.Length > 0 ? NexPdfPageView.FromJson(json) : NexPdfPageView.Plain(PageWidth(page), PageHeight(page));
    }

    /// <summary>
    /// Document assistant retrieval (offline): the <paramref name="k"/> most relevant passages and a
    /// page-tagged context for a language model, as JSON <c>{"passages":[…],"context":"…","context_pages":[…]}</c>.
    /// </summary>
    public string AskDocumentJson(string question, int k = 5, int maxChars = 0) => AskDocument(question, (uint)k, (uint)maxChars);

    /// <summary>The document as Markdown.</summary>
    public string ToMarkdown() => ExtractMarkdown();

    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    ~NexPdfDocument() => Free();

    private void Free()
    {
        var h = System.Threading.Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero) Native.nexpdf_free(h);
    }
}

/// <summary>
/// How a page is displayed (crop box clipped to the media box, /Rotate, /UserUnit) and the transform
/// between PDF user space and the displayed page: origin at the top-left of the page as shown, y down,
/// <c>scale</c> pixels per point. Rects in PDF space are <c>(Llx, Lly, Urx, Ury)</c>.
/// </summary>
public sealed record NexPdfPageView(double Width, double Height, int Rotation, double UserUnit, double[] Crop, double[] ToDisplay)
{
    /// <summary>An unrotated page of <paramref name="width"/> x <paramref name="height"/> points with its origin at 0,0.</summary>
    public static NexPdfPageView Plain(double width, double height) =>
        new(width, height, 0, 1, new[] { 0, 0, width, height }, new[] { 1.0, 0, 0, -1, 0, height });

    public static NexPdfPageView FromJson(string json)
    {
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        double[] Nums(string k) => r.GetProperty(k).EnumerateArray().Select(e => e.GetDouble()).ToArray();
        return new(r.GetProperty("width").GetDouble(), r.GetProperty("height").GetDouble(),
            r.TryGetProperty("rotation", out var rot) ? rot.GetInt32() : 0,
            r.TryGetProperty("user_unit", out var uu) ? uu.GetDouble() : 1,
            Nums("crop"), Nums("to_display"));
    }

    private double Det => ToDisplay[0] * ToDisplay[3] - ToDisplay[1] * ToDisplay[2];

    /// <summary>PDF point to display pixels.</summary>
    public (double X, double Y) ToView(double x, double y, double scale = 1)
    {
        var m = ToDisplay;
        return ((m[0] * x + m[2] * y + m[4]) * scale, (m[1] * x + m[3] * y + m[5]) * scale);
    }

    /// <summary>Display pixels (e.g. a tap) to a PDF point.</summary>
    public (double X, double Y) ToPdf(double vx, double vy, double scale = 1)
    {
        var m = ToDisplay;
        double x = vx / scale - m[4], y = vy / scale - m[5];
        return ((m[3] * x - m[2] * y) / Det, (m[0] * y - m[1] * x) / Det);
    }

    /// <summary>A displacement on screen (pixels) as a displacement in PDF space.</summary>
    public (double X, double Y) DeltaToPdf(double dx, double dy, double scale = 1)
    {
        var m = ToDisplay;
        return ((m[3] * dx - m[2] * dy) / (Det * scale), (m[0] * dy - m[1] * dx) / (Det * scale));
    }

    /// <summary>PDF rect to the display rect (left, top, right, bottom) in pixels.</summary>
    public (double Left, double Top, double Right, double Bottom) RectToView(double llx, double lly, double urx, double ury, double scale = 1)
    {
        var (ax, ay) = ToView(llx, lly, scale);
        var (bx, by) = ToView(urx, ury, scale);
        return (Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));
    }

    /// <summary>Display rect (any two corners, pixels) to a PDF rect.</summary>
    public (double Llx, double Lly, double Urx, double Ury) RectToPdf(double x1, double y1, double x2, double y2, double scale = 1)
    {
        var (ax, ay) = ToPdf(x1, y1, scale);
        var (bx, by) = ToPdf(x2, y2, scale);
        return (Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));
    }
}
