# NexPDF for .NET (`Nexdevit.NexPdf`)

> This repository holds the open-source (MIT) bindings of **NexPDF**, a commercial PDF SDK.
> The NexPDF engine it calls is proprietary and distributed separately as binaries; viewing works
> without a key, and every other feature needs a NexPDF license key. The engine for each release is
> attached to this repository's [Releases](../../releases). Synced from the NexPDF source tree at
> commit `6b89202`.


The NexPDF engine for .NET 8+ through P/Invoke. All 121 functions of the C ABI
(`crates/nexpdf-ffi/include/nexpdf.h`) are available, generated from the header by
`scripts/gen_sdks.py` into `NexPdf.Generated.cs`: those that take a document are methods of
`NexPdfDocument`, the rest are static methods of `NexPdfSdk`. Options and results are the same JSON
strings as in every NexPDF SDK. The MAUI control in `sdks/maui` compiles the same files.

## Native library

```bash
cargo build --release -p nexpdf-ffi
```

At run time .NET loads `nexpdf_ffi.dll`, `libnexpdf_ffi.so` or `libnexpdf_ffi.dylib` from the
application folder or the system path. For a NuGet package that carries them, place each one in
`runtimes/<rid>/native/` (`win-x64`, `linux-x64`, `osx-arm64`, …) and run
`dotnet pack NexPdf.csproj`; NuGet copies the right one next to the application. On iOS and Mac
Catalyst the engine is linked statically from `NexPdfCore.xcframework` (`__Internal`).

## Quick start

```csharp
using Nexdevit.NexPdf;

NexPdfSdk.ActivateLicense(File.ReadAllText("license.xml"), "server", "com.acme.app");

using var doc = NexPdfDocument.Open("contract.pdf");          // or OpenBytes(bytes, password)
Console.WriteLine($"{doc.PageCount} pages");
File.WriteAllBytes("page1.png", doc.RenderPagePng(0, 144));
Console.WriteLine(doc.ExtractPageText(0));
doc.FillFormField("quantity", "4");      // runs keystroke, validate and calculate scripts
doc.AddWatermark("DRAFT");
doc.Save("out.pdf", linearized: true);   // Fast Web View

using var pdf = NexPdfDocument.FromHtml("<h1>Invoice</h1>");
var report = NexPdfSdk.VerifySignaturesJson(File.ReadAllBytes("signed.pdf"));
var view = doc.PageView(0);              // display size and PDF <-> screen transforms
```

## Conventions

- Failures throw `NexPdfException` with the engine's message; `ActivateLicense` sets `Code`
  (-1 … -7) for a rejected key.
- Page indices are `int`; byte buffers `byte[]`; page lists `uint[]`; optional trailing strings
  default to `null` (NULL in C).
- Dispose documents (`using`); a finalizer frees one that was not. A disposed document throws
  `ObjectDisposedException`. One document per thread at a time; `doc.Copy()` gives an independent
  copy.
- Without a license the SDK is view-only and renders carry a watermark;
  `NexPdfSdk.LicenseStatusJson()` and `NexPdfSdk.IsLicensed("forms")` tell what is unlocked.

## Tests

```bash
cd sdks/dotnet/tests/NexPdf.Tests && dotnet test
```

The test project copies the library from the repository's `target/release`. The licensed half runs
when `NEXPDF_LICENSE` holds a key or license.xml path (platform `$NEXPDF_PLATFORM`, default `server`;
app id `$NEXPDF_APP_ID`, default `sdk-tests`).
