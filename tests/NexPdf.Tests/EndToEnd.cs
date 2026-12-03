using System;
using System.IO;
using System.Text;
using Nexdevit.NexPdf;
using Xunit;

// End-to-end test against the native library. The licensed part runs when NEXPDF_LICENSE holds a key or a
// license.xml path (platform $NEXPDF_PLATFORM, default "server"; app id $NEXPDF_APP_ID, default "sdk-tests").
[Collection("native license")]
public class EndToEnd
{
    private static string Fixture([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../fixtures/sample.pdf"));

    private static string Sibling(string name) => Path.Combine(Path.GetDirectoryName(Fixture())!, name);

    [Fact]
    public void ZipRouting()
    {
        Assert.True(ZipKind.IsEbook(File.ReadAllBytes(Sibling("book.epub"))));
        Assert.True(ZipKind.IsEbook(File.ReadAllBytes(Sibling("comic.cbz"))));
        Assert.False(ZipKind.IsEbook(File.ReadAllBytes(Sibling("office.docx"))));
        Assert.True(ZipKind.IsZip(File.ReadAllBytes(Sibling("office.docx"))));
        Assert.False(ZipKind.IsEbook(File.ReadAllBytes(Fixture())));
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    [Fact]
    public void Sdk()
    {
        Assert.False(string.IsNullOrEmpty(NexPdfSdk.Version));
        var doc = NexPdfDocument.Open(Fixture());
        using (doc)
        {
            Assert.Equal(1, doc.PageCount);
            Assert.Contains("Relatório", doc.ExtractPageText(0));
            Assert.Equal(0x89, doc.RenderPagePng(0, 72)[0]);
            Assert.True(doc.PageView(0).Width > 100);
            Assert.StartsWith("[", doc.SearchJson("Relatório"));
            Assert.Equal("%PDF", Encoding.ASCII.GetString(doc.SaveBytes(), 0, 4));
            Assert.Contains("/Linearized", Encoding.ASCII.GetString(doc.SaveLinearized(), 0, 2048));
            Assert.Contains("font", Assert.Throws<NexPdfException>(() => NexPdfSdk.RegisterStandardFont(new byte[] { 1, 2 })).Message);
            Assert.Throws<NexPdfException>(() => NexPdfDocument.OpenBytes(Encoding.ASCII.GetBytes("not a pdf")));

            var key = Environment.GetEnvironmentVariable("NEXPDF_LICENSE");
            if (string.IsNullOrEmpty(key))
            {
                Assert.Contains("license", Assert.Throws<NexPdfException>(() => doc.AddWatermark("DRAFT")).Message);
                return; // set NEXPDF_LICENSE to run the licensed part
            }
            if (File.Exists(key)) key = File.ReadAllText(key);
            Assert.True(Assert.Throws<NexPdfException>(() => NexPdfSdk.ActivateLicense("garbage", "server", "x")).Code < 0);
            Assert.True(NexPdfSdk.ActivateLicense(key, Env("NEXPDF_PLATFORM", "server"), Env("NEXPDF_APP_ID", "sdk-tests")) >= 1);
            Assert.True(NexPdfSdk.IsLicensed("editor"));
            Assert.Equal(1, doc.AddBlankPage());
            using (var first = doc.ExtractPages(new uint[] { 0 }))
            {
                Assert.Equal(1, first.PageCount);
                Assert.Equal(1, doc.AppendDocument(first));
            }
            Assert.Equal(3, doc.PageCount);
            doc.SetMetadata("Relatório SDK");
            Assert.Contains("Relatório SDK", doc.MetadataJson());
            Assert.Equal(1, doc.AddWatermark("DRAFT"));
            doc.EncryptAes256("user", "owner");
            var locked = doc.SaveBytes();
            Assert.Throws<NexPdfException>(() => NexPdfDocument.OpenBytes(locked));
            using (var again = NexPdfDocument.OpenBytes(locked, "user")) Assert.Equal(3, again.PageCount);
            using (var html = NexPdfDocument.FromHtml("<h1>Olá</h1>")) Assert.Equal(1, html.PageCount);
            using (var book = NexPdfDocument.Open(Sibling("book.epub"))) Assert.True(book.PageCount >= 1);
            using (var comic = NexPdfDocument.Open(Sibling("comic.cbz"))) Assert.Equal(2, comic.PageCount);
        }
        Assert.Throws<ObjectDisposedException>(() => doc.PageCount);
    }
}
