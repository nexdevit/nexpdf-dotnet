using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Nexdevit.NexPdf;

/// <summary>
/// Library-wide functions: licensing, version, and every C function that does not take a document
/// (signature verification, LTV, external signing, fonts, converters; see NexPdf.Generated.cs).
/// </summary>
public static partial class NexPdfSdk
{
    /// <summary>Platforms a license can be bound to.</summary>
    public static readonly string[] Platforms = { "android", "ios", "web", "windows", "macos", "linux", "server" };

    public static string Version => Marshal.PtrToStringUTF8(Native.nexpdf_version()) ?? string.Empty;

    /// <summary>
    /// Activates a license key or license.xml once per process. Returns 2 (licensed) or 1 (trial) and
    /// throws <see cref="NexPdfException"/> with the negative <see cref="NexPdfException.Code"/> otherwise.
    /// Without a license the SDK is view-only and rendered pages carry a watermark.
    /// </summary>
    public static int ActivateLicense(string keyOrXml, string platform, string appId)
    {
        Native.nexpdf_clear_error();
        var code = Native.nexpdf_license_activate(keyOrXml, platform, appId);
        if (code < 0) throw new NexPdfException(Native.LastError() ?? LicenseMessage(code), code);
        return code;
    }

    /// <summary>Whether the active license unlocks <paramref name="module"/> (annotations, forms, editor,
    /// security, redaction, signatures, conversion, ocr, standards).</summary>
    public static bool IsLicensed(string module)
    {
        using var d = JsonDocument.Parse(LicenseStatusJson());
        return d.RootElement.TryGetProperty("modules", out var m) && m.EnumerateArray().Any(e => e.GetString() == module);
    }

    /// <summary>The last error on this thread, or null.</summary>
    public static string? LastError => Native.LastError();

    private static string LicenseMessage(int code) => code switch
    {
        -1 => "malformed license",
        -2 => "bad signature",
        -3 => "unsupported license version",
        -4 => "license expired",
        -5 => "license not yet valid",
        -6 => "license is for another platform",
        -7 => "license is for another app id",
        _ => $"license error {code}",
    };
}
