using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using Nexdevit.NexPdf;
using Xunit;

// NexPdfSdk.SetTsaCallback against the test TSA. Runs when NEXPDF_MOCK_PKI is the mock_pki_server example
// (it prints {"base","tsa_url",…} and serves until its stdin closes) and NEXPDF_LICENSE holds the trial key
// (platform server, app id nexpdf-webviewer); otherwise it returns at once.
[Collection("native license")]
public class TsaCallback
{
    private static string Fixture([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../fixtures/sample.pdf"));

    [Fact]
    public void SignAndTimestampThroughTheCallback()
    {
        var pki = Environment.GetEnvironmentVariable("NEXPDF_MOCK_PKI");
        var key = Environment.GetEnvironmentVariable("NEXPDF_LICENSE");
        if (string.IsNullOrEmpty(pki) || !File.Exists(pki) || string.IsNullOrEmpty(key)) return;
        if (File.Exists(key)) key = File.ReadAllText(key);
        Assert.True(NexPdfSdk.ActivateLicense(key, "server", "nexpdf-webviewer") >= 1);

        using var server = Process.Start(new ProcessStartInfo(pki) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false })!;
        try
        {
            string tsaUrl;
            using (var info = JsonDocument.Parse(server.StandardOutput.ReadLine()!))
                tsaUrl = info.RootElement.GetProperty("tsa_url").GetString()!;
            using var http = new HttpClient();
            int calls = 0;
            byte[] Post(byte[] request)
            {
                Interlocked.Increment(ref calls);
                var content = new ByteArrayContent(request);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
                using var res = http.Send(new HttpRequestMessage(HttpMethod.Post, tsaUrl) { Content = content });
                res.EnsureSuccessStatusCode();
                using var ms = new MemoryStream();
                res.Content.ReadAsStream().CopyTo(ms);
                return ms.ToArray();
            }

            using var doc = NexPdfDocument.Open(Fixture());
            NexPdfSdk.SetTsaCallback(Post);
            try
            {
                var signed = doc.SignPkcs12(Array.Empty<byte>(), null, "{\"name\":\"Ana\",\"level\":\"B-T\"}");
                Assert.Equal(1, calls);
                var v = NexPdfSdk.VerifySignaturesJson(signed);
                Assert.Contains("\"timestamp\":true", v);
                Assert.Contains("\"timestamp_ok\":true", v);

                var stamped = NexPdfSdk.AddDocumentTimestampBytes(signed, null);
                Assert.Equal(2, calls);
                Assert.Contains("\"document_timestamp\":true", NexPdfSdk.VerifySignaturesJson(stamped));

                // An exception in the callback fails the call.
                NexPdfSdk.SetTsaCallback(_ => throw new InvalidOperationException("TSA down"));
                Assert.Contains("TSA callback failed", Assert.Throws<NexPdfException>(() => NexPdfSdk.AddDocumentTimestampBytes(signed, null)).Message);

                // Many calls: the delegate and the answers survive garbage collections.
                NexPdfSdk.SetTsaCallback(Post);
                for (int i = 0; i < 3; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Assert.Contains("\"document_timestamp\":true", NexPdfSdk.VerifySignaturesJson(NexPdfSdk.AddDocumentTimestampBytes(signed, null)));
                }
                Assert.Equal(5, calls);
            }
            finally
            {
                NexPdfSdk.ClearTsaCallback();
            }
            Assert.Contains("tsa_url", Assert.Throws<NexPdfException>(() => doc.SignPkcs12(Array.Empty<byte>(), null, "{\"name\":\"Ana\",\"level\":\"B-T\"}")).Message);
            Assert.Equal(5, calls);
        }
        finally
        {
            server.StandardInput.Close();
            if (!server.WaitForExit(5000)) server.Kill();
        }
    }
}
