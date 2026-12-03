# NexPDF for .NET (`Nexdevit.NexPdf`)

> This repository holds the open-source (MIT) bindings of **NexPDF**, a commercial PDF SDK.
> The NexPDF engine it calls is proprietary and distributed separately as binaries; viewing works
> without a key, and every other feature needs a NexPDF license key. The engine for each release is
> attached to this repository's [Releases](../../releases). Synced from the NexPDF source tree at
> commit `b61e37f`.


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

## Collaboration (sync)

`NexPdfSync` keeps a document in sync with a NexPDF WebViewer server (`/api/sync/*`, protocol in
`crates/nexpdf-annot/SYNC.md`): WebSocket first, Server-Sent Events + POST when the socket never
reaches `hello`; reconnects with backoff (1 s up to 30 s), never after 401, 402, 403 or 404.

```csharp
var options = new NexPdfSyncOptions(baseUrl) { Name = "Ana", Token = token };
var sync = new NexPdfSync(options);
using var doc = NexPdfDocument.OpenBytes(await sync.DownloadDocumentAsync()); // sets sync.Seq
sync.Attach(doc);
sync.Remote += (_, e) => Redraw();              // also Pushed, Conflict, Presence, StatusChanged, Reload, Error
await sync.ConnectAsync();
await sync.EngineLock.WaitAsync();              // engine calls are serialized by this lock
try { doc.AddAnnotation(0, "Square", "#FF0000", 1, "note", 50, 50, 150, 120); } finally { sync.EngineLock.Release(); }
await sync.FlushAsync();                        // or let the 1 s timer push it
await sync.SetPresenceAsync(0, (100, 200));
```

Options: `ClientId` (random UUID), `Color`, `Since`, `FlushInterval` (`TimeSpan.Zero`: only
`FlushAsync`), `ReconnectDelay`, `Transport` (`Auto`, `WebSocket`, `Sse`), `EngineLock` (share the
lock your app holds on the document), `EventContext` (raise events on the UI thread), `HttpHandler`.
The engine is any `INexPdfSyncEngine`; `NexPdfDocument` is one.

## Time-stamp authority callback

```csharp
NexPdfSdk.SetTsaCallback(request => myTsa.Timestamp(request)); // DER TimeStampReq -> TimeStampResp/Token
var signed = doc.SignPkcs12(p12, password, "{\"level\":\"B-T\"}");  // no tsa_url: the callback answers
NexPdfSdk.ClearTsaCallback();
```

Process-wide; used when no `tsa_url` is given (document time-stamps, and `SignPkcs12` /
`CompleteExternalSignature` with level B-T, B-LT or B-LTA). It may run on any thread calling NexPDF;
an exception fails the call with "TSA callback failed (code 1)".

## Changes

- **1.1:** `NexPdfSyncOptions.RequestTimeout` (120 s) bounds pushes, presence updates and downloads,
  and `StreamIdleTimeout` (45 s) re-opens an SSE stream or WebSocket that went silent (the server pings
  every 15 s). `FlushAsync`, `SetPresenceAsync` take an optional `CancellationToken`. Generated methods
  no longer give `= null` defaults to string parameters the engine requires (omitting one used to fail at
  run time with "X is NULL"; now it does not compile).

## Tests

```bash
cd sdks/dotnet/tests/NexPdf.Tests && dotnet test
```

The test project copies the library from the repository's `target/release`. The licensed half runs
when `NEXPDF_LICENSE` holds a key or license.xml path (platform `$NEXPDF_PLATFORM`, default `server`;
app id `$NEXPDF_APP_ID`, default `sdk-tests`).

`TsaCallback` runs when `NEXPDF_MOCK_PKI` is the `mock_pki_server` example and `NEXPDF_LICENSE` the
trial key `licensing/webviewer-trial.key`. The sync client's unit tests (`SyncClient`) need nothing;
`scripts/sync-e2e.sh dotnet` runs them and `SyncE2E` with the real engine against a local server.
