using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nexdevit.NexPdf;
using Xunit;

// NexPdfSync with the real engine against a running NexPDF WebViewer server: WebSocket and SSE clients,
// annotation and page changes, presence, a late SSE client, equal snapshots. Run by
// `scripts/sync-e2e.sh dotnet`, which starts the server and sets NEXPDF_SYNC_E2E_URL (and
// NEXPDF_SYNC_E2E_LICENSE); returns at once without them.
[Collection("native license")]
public class SyncE2E
{
    private static async Task Until(string what, Func<bool> cond)
    {
        for (int i = 0; i < 1000; i++)
        {
            if (cond()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("timed out waiting for " + what);
    }

    private sealed class Client : IDisposable
    {
        public NexPdfDocument Doc = null!;
        public NexPdfSync Sync = null!;
        public readonly List<Exception> Errors = new();

        public static async Task<Client> Open(string url, string id, NexPdfSyncTransport transport)
        {
            var c = new Client();
            using (var dl = new NexPdfSync(new NexPdfSyncOptions(url) { ClientId = id + "-dl", FlushInterval = TimeSpan.Zero }))
            {
                c.Doc = NexPdfDocument.OpenBytes(await dl.DownloadDocumentAsync());
                c.Sync = new NexPdfSync(c.Doc, new NexPdfSyncOptions(url)
                {
                    ClientId = id,
                    Name = id,
                    Since = dl.Seq,
                    FlushInterval = TimeSpan.Zero,
                    ReconnectDelay = TimeSpan.FromMilliseconds(200),
                    Transport = transport,
                });
            }
            c.Sync.Error += (_, e) => { lock (c.Errors) c.Errors.Add(e); Console.Error.WriteLine($"sync {id}: {e.Message}"); };
            await c.Sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(20));
            return c;
        }

        private T Locked<T>(Func<NexPdfDocument, T> f)
        {
            Sync.EngineLock.Wait();
            try { return f(Doc); }
            finally { Sync.EngineLock.Release(); }
        }

        public void Edit(Action<NexPdfDocument> f) => Locked(d => { f(d); return 0; });
        public int Pages => Locked(d => d.PageCount);
        public int Rotation(int page) => Locked(d => d.PageView(page).Rotation);

        public bool HasAnnotation(int page, string contents) => Locked(d =>
        {
            using var j = JsonDocument.Parse(d.AnnotationsJson(page));
            return j.RootElement.EnumerateArray().Any(a => a.TryGetProperty("contents", out var c) && c.GetString() == contents);
        });

        public List<string> State() => Locked(d =>
        {
            using var j = JsonDocument.Parse(d.SyncSnapshotJson());
            var list = j.RootElement.GetProperty("changes").EnumerateArray().Select(c =>
            {
                var v = c.GetProperty("version");
                var hash = c.TryGetProperty("hash", out var h) ? h.ToString() : "";
                return $"{c.GetProperty("id").GetString()} {v.GetProperty("lamport")}@{v.GetProperty("client").GetString()} {c.GetProperty("deleted")} {hash}";
            }).ToList();
            list.Sort(StringComparer.Ordinal);
            return list;
        });

        public void Dispose()
        {
            Sync.Dispose();
            Doc.Dispose();
        }
    }

    [Fact]
    public async Task ThreeClientsConverge()
    {
        var url = Environment.GetEnvironmentVariable("NEXPDF_SYNC_E2E_URL");
        if (string.IsNullOrEmpty(url)) return; // scripts/sync-e2e.sh dotnet
        var license = Environment.GetEnvironmentVariable("NEXPDF_SYNC_E2E_LICENSE");
        if (!string.IsNullOrEmpty(license))
            Assert.True(NexPdfSdk.ActivateLicense(File.ReadAllText(license), "server", "nexpdf-webviewer") >= 1);

        using var alice = await Client.Open(url, "alice-dotnet", NexPdfSyncTransport.Auto);
        using var bob = await Client.Open(url, "bob-dotnet", NexPdfSyncTransport.WebSocket);
        Assert.Equal(NexPdfSyncTransport.WebSocket, alice.Sync.Transport); // Auto picks the socket
        Assert.Equal(NexPdfSyncTransport.WebSocket, bob.Sync.Transport);
        int pages0 = alice.Pages;

        // Alice annotates, rotates page 0 and adds a page; Bob gets all three over his socket.
        var remote = 0;
        bob.Sync.Remote += (_, _) => remote++;
        alice.Edit(d =>
        {
            Assert.Equal(1, d.AddAnnotation(0, "Square", "#FF0000", 1, "from dotnet", 50, 50, 150, 120));
            Assert.Equal(1, d.RotatePage(0, 90));
            Assert.Equal(1, d.AddBlankPage());
        });
        var pushed = await alice.Sync.FlushAsync();
        Assert.NotNull(pushed);
        Assert.True(pushed!.Ok);
        Assert.Empty(pushed.Errors);
        Assert.Null(await alice.Sync.FlushAsync());
        await Until("Bob has Alice's edits", () => bob.Pages == pages0 + 1 && bob.Rotation(0) == 90 && bob.HasAnnotation(0, "from dotnet"));
        Assert.True(remote > 0);

        // Bob deletes the new page; Alice follows.
        bob.Edit(d => Assert.Equal(1, d.DeletePage(pages0)));
        Assert.True((await bob.Sync.FlushAsync())!.Ok);
        await Until("Alice lost the page", () => alice.Pages == pages0);

        // Presence over the socket.
        await bob.Sync.SetPresenceAsync(0, (10, 20));
        await Until("Alice sees Bob", () => alice.Sync.Peers.Any(p => p.Client == "bob-dotnet" && p.Cursor is { Y: 20 }));

        // A late SSE client catches up and pushes over POST.
        using var carol = await Client.Open(url, "carol-dotnet", NexPdfSyncTransport.Sse);
        Assert.Equal(NexPdfSyncTransport.Sse, carol.Sync.Transport);
        await Until("Carol caught up", () => carol.Pages == pages0 && carol.Rotation(0) == 90 && carol.HasAnnotation(0, "from dotnet"));
        carol.Edit(d => Assert.Equal(1, d.RotatePage(0, 180)));
        Assert.True((await carol.Sync.FlushAsync())!.Ok);
        await Until("the rotation reached the socket clients", () => alice.Rotation(0) == 270 && bob.Rotation(0) == 270);

        Assert.Equal(alice.State(), bob.State());
        Assert.Equal(alice.State(), carol.State());
        Assert.NotEmpty(alice.State());
        foreach (var c in new[] { alice, bob, carol }) lock (c.Errors) Assert.Empty(c.Errors);
        Console.WriteLine($"SyncE2E: passed ({alice.State().Count} records, seq {alice.Sync.Seq})");
    }
}
