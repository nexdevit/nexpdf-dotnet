using System;
using System.Runtime.InteropServices;

namespace Nexdevit.NexPdf;

// Hand-written: the generator skips function pointers (nexpdf_set_tsa_callback is declared extern in nexpdf.h).
internal static partial class Native
{
    /// <summary><c>NexPdfTsaCallback</c>: request bytes in, a pointer to the DER answer and its length out, 0 on success.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int TsaCallback(IntPtr request, nuint len, IntPtr userData, IntPtr outToken, IntPtr outLen);

    [DllImport(Lib)] internal static extern void nexpdf_set_tsa_callback(TsaCallback? callback, IntPtr userData);
}

public static partial class NexPdfSdk
{
    private static readonly object TsaGate = new();
    // One delegate for the whole process, kept alive by this field: the native side only holds a function
    // pointer to it, so it must never be collected (it reads the user's function from _tsa).
    private static readonly Native.TsaCallback TsaThunk = TsaTrampoline;
    private static Func<byte[], byte[]>? _tsa;

    // The last answer per thread, in unmanaged memory: NexPDF copies it once the callback returns, and it
    // stays valid until that thread's next callback (or ClearTsaCallback on it).
    [ThreadStatic] private static IntPtr _tsaAnswer;

    /// <summary>
    /// A time-stamp authority given by the application (an HSM, a signing service, a TSA behind your own
    /// HTTP client), process-wide. <paramref name="callback"/> receives the DER RFC 3161 TimeStampReq and
    /// returns the DER TimeStampResp or TimeStampToken. It is used when no <c>"tsa_url"</c> is given: by
    /// <c>AddDocumentTimestamp</c> / <c>AddDocumentTimestampBytes</c>, and by <c>SignPkcs12</c> /
    /// <c>CompleteExternalSignature</c> with <c>"level"</c> B-T, B-LT or B-LTA. It may run on any thread that
    /// calls NexPDF. An exception (or an empty answer) fails that call with "TSA callback failed (code 1)".
    /// </summary>
    public static void SetTsaCallback(Func<byte[], byte[]> callback)
    {
        if (callback == null) throw new ArgumentNullException(nameof(callback));
        lock (TsaGate)
        {
            _tsa = callback;
            Native.nexpdf_set_tsa_callback(TsaThunk, IntPtr.Zero);
        }
    }

    /// <summary>Unregisters the callback of <see cref="SetTsaCallback"/>: B-T and later levels need <c>"tsa_url"</c> again.</summary>
    public static void ClearTsaCallback()
    {
        lock (TsaGate)
        {
            Native.nexpdf_set_tsa_callback(null, IntPtr.Zero);
            _tsa = null;
        }
        FreeTsaAnswer();
    }

    private static void FreeTsaAnswer()
    {
        if (_tsaAnswer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_tsaAnswer);
            _tsaAnswer = IntPtr.Zero;
        }
    }

    private static int TsaTrampoline(IntPtr request, nuint len, IntPtr userData, IntPtr outToken, IntPtr outLen)
    {
        try
        {
            var fn = _tsa;
            if (fn == null || outToken == IntPtr.Zero || outLen == IntPtr.Zero) return 1;
            var req = new byte[checked((int)len)];
            if (req.Length > 0) Marshal.Copy(request, req, 0, req.Length);
            var answer = fn(req);
            if (answer == null || answer.Length == 0) return 1;
            FreeTsaAnswer();
            _tsaAnswer = Marshal.AllocHGlobal(answer.Length);
            Marshal.Copy(answer, 0, _tsaAnswer, answer.Length);
            Marshal.WriteIntPtr(outToken, _tsaAnswer);
            Marshal.WriteIntPtr(outLen, (IntPtr)answer.Length);
            return 0;
        }
        catch
        {
            // Never let an exception cross into native code.
            return 1;
        }
    }
}
