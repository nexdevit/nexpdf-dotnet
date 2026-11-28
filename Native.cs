using System;
using System.Runtime.InteropServices;

namespace Nexdevit.NexPdf;

[StructLayout(LayoutKind.Sequential)]
internal struct NexPdfBytes
{
    public IntPtr Ptr;
    public nuint Len;
}

/// <summary>The C ABI and the calling conventions shared by every generated method.</summary>
internal static partial class Native
{
#if IOS || MACCATALYST
    internal const string Lib = "__Internal"; // statically linked from NexPdfCore.xcframework
#else
    internal const string Lib = "nexpdf_ffi"; // nexpdf_ffi.dll, libnexpdf_ffi.so or libnexpdf_ffi.dylib
#endif

    [DllImport(Lib)] internal static extern IntPtr nexpdf_version();
    [DllImport(Lib)] internal static extern int nexpdf_license_activate([MarshalAs(UnmanagedType.LPUTF8Str)] string? keyOrXml, [MarshalAs(UnmanagedType.LPUTF8Str)] string? platform, [MarshalAs(UnmanagedType.LPUTF8Str)] string? appId);
    [DllImport(Lib)] internal static extern IntPtr nexpdf_open_bytes(byte[] data, nuint len);
    [DllImport(Lib)] internal static extern IntPtr nexpdf_last_error();
    [DllImport(Lib)] internal static extern void nexpdf_clear_error();
    [DllImport(Lib)] internal static extern void nexpdf_free(IntPtr doc);
    [DllImport(Lib)] internal static extern void nexpdf_free_string(IntPtr s);
    [DllImport(Lib)] internal static extern void nexpdf_free_bytes(NexPdfBytes buf);

    internal static string? LastError()
    {
        var p = nexpdf_last_error();
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); } finally { nexpdf_free_string(p); }
    }

    internal static NexPdfException Failure() => new(LastError() ?? "NexPDF call failed");

    internal static string TakeString(IntPtr p)
    {
        if (p == IntPtr.Zero) throw Failure();
        try { return Marshal.PtrToStringUTF8(p) ?? string.Empty; } finally { nexpdf_free_string(p); }
    }

    internal static byte[] TakeBytes(NexPdfBytes b)
    {
        if (b.Ptr == IntPtr.Zero || b.Len == 0)
        {
            var e = LastError();
            return e != null ? throw new NexPdfException(e) : Array.Empty<byte>();
        }
        try
        {
            var arr = new byte[checked((int)b.Len)];
            Marshal.Copy(b.Ptr, arr, 0, arr.Length);
            return arr;
        }
        finally { nexpdf_free_bytes(b); }
    }

    internal static int Checked(int v)
    {
        var e = LastError();
        return e != null ? throw new NexPdfException(e) : v;
    }
}

/// <summary>A NexPDF call failed; the message is the engine's last error (for example a missing license module).</summary>
public class NexPdfException : Exception
{
    public NexPdfException(string message, int code = 0) : base(message) => Code = code;

    /// <summary>The negative status of <see cref="NexPdfSdk.ActivateLicense"/>, or 0 for other failures.</summary>
    public int Code { get; }
}
