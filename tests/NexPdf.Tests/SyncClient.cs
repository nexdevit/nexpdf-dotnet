using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexdevit.NexPdf;
using Xunit;

// NexPdfSync's logic with a stub engine: the SSE parser, echo skipping, seq handling, and both transports
// and the fallback against a small loopback server (TestSyncServer below).
public class SyncClient
{
    internal sealed class StubEngine : INexPdfSyncEngine
    {
        public string? ClientId;
        public readonly List<string> Applied = new();
        public readonly Queue<string> Exports = new();
        public readonly List<ulong> ExportedSince = new();
        public bool Fail;

        public void SetClientId(string clientId) => ClientId = clientId;

        public string ExportLocalJson(ulong sinceVersion)
        {
            lock (this)
            {
                ExportedSince.Add(sinceVersion);
                return Exports.Count > 0 ? Exports.Dequeue() : "{\"format\":\"nexpdf-sync/1\",\"clock\":" + sinceVersion + ",\"changes\":[]}";
            }
        }

        public string ApplyJson(string changesJson)
        {
            if (Fail) throw new NexPdfException("apply failed");
            lock (this) Applied.Add(changesJson);
            return "{\"ok\":true,\"clock\":9,\"applied\":[\"a1\"],\"ignored\":[],\"conflicts\":[],\"errors\":[]}";
        }
    }

    private static string Change(string id, string client, int lamport = 1) =>
        $"{{\"id\":\"{id}\",\"type\":\"annotation\",\"version\":{{\"lamport\":{lamport},\"client\":\"{client}\"}},\"deleted\":false,\"data\":{{}}}}";

    private static async Task Until(string what, Func<bool> cond)
    {
        for (int i = 0; i < 500; i++)
        {
            if (cond()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("timed out waiting for " + what);
    }

    [Fact]
    public void SseParserSplitsEventsAcrossChunksAndLineEndings()
    {
        var got = new List<(string, string)>();
        var p = new SseParser((e, d) => got.Add((e, d)));
        p.Push("event: hello\r\ndata: {\"seq\":1}\r");
        Assert.Empty(got);
        p.Push("\n\r\n: ping\n\nevent:changes\ndata: line1\ndata:line2\n");
        Assert.Single(got);
        p.Push("\ndata: plain\r\rdata: x");
        Assert.Equal(new[] { ("hello", "{\"seq\":1}"), ("changes", "line1\nline2"), ("message", "plain") }, got);
        p.Push("\n\n");
        Assert.Equal(("message", "x"), got[3]);
    }

    [Fact]
    public async Task SkipsOwnEchoesAndAdvancesSeqAfterApply()
    {
        var engine = new StubEngine();
        using var sync = new NexPdfSync(engine, new NexPdfSyncOptions("http://127.0.0.1:9") { ClientId = "me", Since = 3, FlushInterval = TimeSpan.Zero });
        Assert.Equal("me", engine.ClientId);
        var remote = new List<NexPdfSyncRemoteEventArgs>();
        sync.Remote += (_, e) => remote.Add(e);

        await sync.HandleEventAsync("changes", $"{{\"format\":\"nexpdf-sync/1\",\"seq\":5,\"changes\":[{Change("a1", "me")},{Change("a2", "bob")}]}}");
        var applied = Assert.Single(engine.Applied);
        using (var d = JsonDocument.Parse(applied))
        {
            var ids = d.RootElement.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToList();
            Assert.Equal(new[] { "a2" }, ids);
            Assert.Equal(5, d.RootElement.GetProperty("seq").GetInt32());
        }
        Assert.Equal(5, sync.Seq);
        Assert.Equal(new[] { "a1" }, Assert.Single(remote).Report.Applied);

        // Only own echoes: nothing to apply, seq still advances.
        await sync.HandleEventAsync("changes", $"{{\"seq\":6,\"changes\":[{Change("a1", "me", 2)}]}}");
        Assert.Single(engine.Applied);
        Assert.Equal(6, sync.Seq);

        // A failed apply does not advance seq (the batch comes again after a reconnect).
        engine.Fail = true;
        await Assert.ThrowsAsync<NexPdfException>(() => sync.HandleEventAsync("changes", $"{{\"seq\":7,\"changes\":[{Change("a3", "bob")}]}}"));
        Assert.Equal(6, sync.Seq);

        // An older seq never moves it back.
        engine.Fail = false;
        await sync.HandleEventAsync("changes", $"{{\"seq\":2,\"changes\":[{Change("a4", "bob")}]}}");
        Assert.Equal(6, sync.Seq);
    }

    [Fact]
    public async Task HelloResetsSeqWhenTheServerIsBehind()
    {
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions("http://127.0.0.1:9") { Since = 10, FlushInterval = TimeSpan.Zero });
        await sync.HandleEventAsync("hello", "{\"seq\":20}");
        Assert.Equal(10, sync.Seq);
        await sync.HandleEventAsync("hello", "{\"seq\":3}");
        Assert.Equal(0, sync.Seq);
    }

    [Fact]
    public async Task PresenceReloadAndErrors()
    {
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions("http://127.0.0.1:9") { ClientId = "me", FlushInterval = TimeSpan.Zero });
        IReadOnlyList<NexPdfSyncPeer>? peers = null;
        long reload = -1;
        var errors = new List<Exception>();
        sync.Presence += (_, p) => peers = p;
        sync.Reload += (_, s) => reload = s;
        sync.Error += (_, e) => errors.Add(e);
        await sync.HandleEventAsync("presence", "{\"peers\":[{\"client\":\"me\",\"name\":\"Me\",\"page\":0,\"cursor\":null},{\"client\":\"bob\",\"name\":\"Bob\",\"color\":\"#00FF00\",\"page\":2,\"cursor\":{\"x\":10,\"y\":20},\"user\":\"u\"}]}");
        var bob = Assert.Single(peers!);
        Assert.Equal(new NexPdfSyncPeer("bob", "Bob", "#00FF00", 2, (10, 20), "u"), bob);
        Assert.Same(peers, sync.Peers);
        await sync.HandleEventAsync("reload", "{\"seq\":12}");
        Assert.Equal(12, reload);
        Assert.Equal(12, sync.Seq);
        await sync.HandleEventAsync("error", "{\"error\":\"read-only\"}");
        await sync.HandleEventAsync("changes", "not json");
        Assert.Equal(2, errors.Count);
        Assert.Contains("read-only", errors[0].Message);

        // A handler that throws is reported as an error, not thrown into the client.
        sync.Presence += (_, _) => throw new InvalidOperationException("handler");
        await sync.HandleEventAsync("presence", "{\"peers\":[]}");
        Assert.Equal("handler", errors[2].Message);
    }

    [Fact]
    public async Task EventsGoThroughTheEventContext()
    {
        var ctx = new QueueContext();
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions("http://127.0.0.1:9") { EventContext = ctx, FlushInterval = TimeSpan.Zero });
        long reload = -1;
        sync.Reload += (_, s) => reload = s;
        await sync.HandleEventAsync("reload", "{\"seq\":4}");
        Assert.Equal(-1, reload);
        Assert.Equal(1, ctx.RunAll());
        Assert.Equal(4, reload);
    }

    private sealed class QueueContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _q = new();
        public override void Post(SendOrPostCallback d, object? state) => _q.Enqueue((d, state));
        public int RunAll()
        {
            int n = 0;
            while (_q.TryDequeue(out var w)) { w.Item1(w.Item2); n++; }
            return n;
        }
    }

    [Fact]
    public async Task SseTransportPushesOverPost()
    {
        using var server = new TestSyncServer { AllowWebSocket = true };
        var engine = new StubEngine();
        using var sync = new NexPdfSync(engine, new NexPdfSyncOptions(server.Url) { ClientId = "me", Name = "Ana", Token = "tok", Transport = NexPdfSyncTransport.Sse, FlushInterval = TimeSpan.Zero });
        var pushed = new List<NexPdfSyncPushResult>();
        sync.Pushed += (_, r) => pushed.Add(r);
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(NexPdfSyncTransport.Sse, sync.Transport);
        Assert.Equal(NexPdfSyncStatus.Online, sync.Status);
        var stream = server.Requests.First(r => r.Path.StartsWith("/api/sync/stream"));
        Assert.Contains("client=me", stream.Path);
        Assert.Contains("name=Ana", stream.Path);
        Assert.Equal("Bearer tok", stream.Headers["authorization"]);
        Assert.Equal("me", stream.Headers["x-client"]);

        Assert.Null(await sync.FlushAsync());
        engine.Exports.Enqueue($"{{\"format\":\"nexpdf-sync/1\",\"client\":\"me\",\"clock\":7,\"changes\":[{Change("a1", "me", 7)}]}}");
        var r = await sync.FlushAsync();
        Assert.NotNull(r);
        Assert.True(r!.Ok);
        Assert.Equal(200, r.Status);
        Assert.Equal(7UL, sync.PushedClock);
        Assert.Contains("\"a1\"", Assert.Single(server.Pushes));
        Assert.Single(pushed);
        Assert.Null(await sync.FlushAsync());
        Assert.Equal(new ulong[] { 0, 0, 7 }, engine.ExportedSince);

        // Changes sent on the stream are applied.
        server.Broadcast("changes", $"{{\"seq\":3,\"changes\":[{Change("b1", "bob")}]}}");
        await Until("applied", () => sync.Seq == 3);
        Assert.Single(engine.Applied);

        await sync.SetPresenceAsync(1, (5, 6));
        Assert.Contains("\"cursor\":{\"x\":5,\"y\":6}", Assert.Single(server.Presence));

        // A rejected push keeps the changes pending.
        server.PushStatus = 403;
        engine.Exports.Enqueue($"{{\"clock\":9,\"changes\":[{Change("a2", "me", 9)}]}}");
        Assert.Equal(403, (await Assert.ThrowsAsync<NexPdfSyncException>(() => sync.FlushAsync())).HttpStatus);
        Assert.Equal(7UL, sync.PushedClock);
    }

    [Fact]
    public async Task AutoFallsBackToSseWhenTheSocketIsRefused()
    {
        using var server = new TestSyncServer { AllowWebSocket = false };
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions(server.Url) { FlushInterval = TimeSpan.Zero });
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(NexPdfSyncTransport.Sse, sync.Transport);
        Assert.Contains(server.Requests, r => r.Path.StartsWith("/api/sync/ws"));
    }

    [Fact]
    public async Task ForcedWebSocketRefusalIsFatal()
    {
        using var server = new TestSyncServer { AllowWebSocket = false, WebSocketStatus = 401 };
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions(server.Url) { Transport = NexPdfSyncTransport.WebSocket, FlushInterval = TimeSpan.Zero });
        var e = await Assert.ThrowsAsync<NexPdfSyncException>(() => sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(401, e.HttpStatus);
        Assert.Equal(NexPdfSyncStatus.Closed, sync.Status);
    }

    [Fact]
    public async Task StreamRefusalIsFatalAndNotRetried()
    {
        using var server = new TestSyncServer { StreamStatus = 402 };
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions(server.Url) { Transport = NexPdfSyncTransport.Sse, FlushInterval = TimeSpan.Zero, ReconnectDelay = TimeSpan.FromMilliseconds(10) });
        Assert.True((await Assert.ThrowsAsync<NexPdfSyncException>(() => sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)))).IsFatal);
        await Task.Delay(200);
        Assert.Single(server.Requests, r => r.Path.StartsWith("/api/sync/stream"));
        Assert.Equal(NexPdfSyncStatus.Closed, sync.Status);
    }

    [Fact]
    public async Task SilentStreamIsReconnected()
    {
        // The server says hello and then nothing, not even its ping: after StreamIdleTimeout the client reconnects.
        using var server = new TestSyncServer();
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions(server.Url)
        {
            Transport = NexPdfSyncTransport.Sse, FlushInterval = TimeSpan.Zero, ReconnectDelay = TimeSpan.FromMilliseconds(20),
            StreamIdleTimeout = TimeSpan.FromMilliseconds(300),
        });
        var errors = new List<Exception>();
        sync.Error += (_, e) => { lock (errors) errors.Add(e); };
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Until("a second stream", () => server.Requests.Count(r => r.Path.StartsWith("/api/sync/stream")) >= 2);
        lock (errors) Assert.Contains(errors, e => e.Message.Contains("nothing received"));
    }

    [Fact]
    public async Task SilentWebSocketIsDroppedAndReconnected()
    {
        // hello, then nothing at all (no application message, no ping frame): the byte watchdog drops it.
        using var server = new TestSyncServer { AllowWebSocket = true };
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions(server.Url)
        {
            Transport = NexPdfSyncTransport.WebSocket, FlushInterval = TimeSpan.Zero, ReconnectDelay = TimeSpan.FromMilliseconds(20),
            StreamIdleTimeout = TimeSpan.FromMilliseconds(400),
        });
        var errors = new List<Exception>();
        sync.Error += (_, e) => { lock (errors) errors.Add(e); };
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(NexPdfSyncTransport.WebSocket, sync.Transport);
        await Until("a second socket", () => server.Requests.Count(r => r.Path.StartsWith("/api/sync/ws")) >= 2);
        lock (errors) Assert.Contains(errors, e => e.Message.Contains("nothing received"));
    }

    [Fact]
    public async Task UnansweredPushTimesOutAndDoesNotBlockTheNextFlush()
    {
        using var server = new TestSyncServer { HangPush = true };
        var engine = new StubEngine();
        using var sync = new NexPdfSync(engine, new NexPdfSyncOptions(server.Url)
        {
            Transport = NexPdfSyncTransport.Sse, FlushInterval = TimeSpan.Zero, RequestTimeout = TimeSpan.FromMilliseconds(300),
        });
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        engine.Exports.Enqueue($"{{\"clock\":7,\"changes\":[{Change("a1", "me", 7)}]}}");
        var e = await Assert.ThrowsAsync<NexPdfSyncException>(() => sync.FlushAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("no answer", e.Message);
        Assert.Equal(0UL, sync.PushedClock); // still pending
        server.HangPush = false;
        engine.Exports.Enqueue($"{{\"clock\":7,\"changes\":[{Change("a1", "me", 7)}]}}");
        Assert.NotNull(await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(7UL, sync.PushedClock);
    }

    [Fact]
    public async Task ReconnectsAfterTheStreamEnds()
    {
        using var server = new TestSyncServer { CloseStreamAfterHello = true };
        using var sync = new NexPdfSync(new StubEngine(), new NexPdfSyncOptions(server.Url) { Transport = NexPdfSyncTransport.Sse, FlushInterval = TimeSpan.Zero, ReconnectDelay = TimeSpan.FromMilliseconds(20) });
        var statuses = new List<NexPdfSyncStatus>();
        sync.StatusChanged += (_, s) => { lock (statuses) statuses.Add(s); };
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Until("three streams", () => server.Requests.Count(r => r.Path.StartsWith("/api/sync/stream")) >= 3);
        lock (statuses) Assert.Contains(NexPdfSyncStatus.Offline, statuses);
        sync.Close();
        Assert.Equal(NexPdfSyncStatus.Closed, sync.Status);
    }

    [Fact]
    public async Task WebSocketTransportPushesPresenceAndChanges()
    {
        using var server = new TestSyncServer { AllowWebSocket = true };
        var engine = new StubEngine();
        using var sync = new NexPdfSync(engine, new NexPdfSyncOptions(server.Url) { ClientId = "me", Token = "tok", FlushInterval = TimeSpan.Zero });
        await sync.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(NexPdfSyncTransport.WebSocket, sync.Transport);
        var ws = server.Requests.First(r => r.Path.StartsWith("/api/sync/ws"));
        Assert.Contains("nexpdf-sync", ws.Headers["sec-websocket-protocol"]);
        Assert.Contains("bearer.tok", ws.Headers["sec-websocket-protocol"]);
        Assert.Equal("me", ws.Headers["x-client"]);

        engine.Exports.Enqueue($"{{\"clock\":4,\"changes\":[{Change("a1", "me", 4)}]}}");
        var r = await sync.FlushAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(r!.Ok);
        Assert.Equal(4UL, sync.PushedClock);
        Assert.Contains("\"type\":\"push\"", Assert.Single(server.Pushes));
        Assert.DoesNotContain(server.Requests, q => q.Path.StartsWith("/api/sync/push"));

        await sync.SetPresenceAsync(2);
        await Until("presence", () => server.Presence.Count == 1);
        Assert.Contains("\"type\":\"presence\"", server.Presence.Single());

        server.Broadcast("changes", $"{{\"seq\":8,\"changes\":[{Change("b1", "bob")},{Change("a1", "me", 4)}]}}");
        await Until("applied", () => sync.Seq == 8);
        Assert.DoesNotContain("\"a1\"", Assert.Single(engine.Applied));

        // A dropped socket reconnects (still over the socket, it reached hello before) from the last seq.
        server.DropSockets();
        await Until("reconnected", () => server.Requests.Count(q => q.Path.StartsWith("/api/sync/ws")) >= 2 && sync.Status == NexPdfSyncStatus.Online);
        Assert.Contains("since=8", server.Requests.Last(q => q.Path.StartsWith("/api/sync/ws")).Path);
        Assert.Equal(NexPdfSyncTransport.WebSocket, sync.Transport);
    }

    [Fact]
    public async Task DownloadDocumentSetsSeqAndAttachResetsThePushedClock()
    {
        using var server = new TestSyncServer();
        var engine = new StubEngine();
        using var sync = new NexPdfSync(new NexPdfSyncOptions(server.Url) { ClientId = "me", FlushInterval = TimeSpan.Zero });
        Assert.Equal("%PDF-stub", Encoding.ASCII.GetString(await sync.DownloadDocumentAsync()));
        Assert.Equal(42, sync.Seq);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.FlushAsync());
        sync.Attach(engine);
        Assert.Equal("me", engine.ClientId);
        engine.Exports.Enqueue("{\"clock\":5,\"changes\":[]}");
        Assert.Null(await sync.FlushAsync());
        Assert.Equal(5UL, sync.PushedClock);
        sync.Attach(new StubEngine());
        Assert.Equal(0UL, sync.PushedClock);
    }
}

/// <summary>A loopback stand-in for the sync endpoints: WebSocket (RFC 6455 via WebSocket.CreateFromStream),
/// SSE, push, presence and document.</summary>
internal sealed class TestSyncServer : IDisposable
{
    internal sealed record Req(string Method, string Path, Dictionary<string, string> Headers, string Body);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Stream> _sse = new();
    private readonly List<WebSocket> _sockets = new();
    private int _seq;

    public bool AllowWebSocket { get; set; } = true;
    public int WebSocketStatus { get; set; } = 400;
    public int StreamStatus { get; set; } = 200;
    public int PushStatus { get; set; } = 200;
    public bool CloseStreamAfterHello { get; set; }
    /// <summary>Takes the push and never answers it.</summary>
    public bool HangPush { get; set; }
    public ConcurrentQueue<Req> RequestQueue { get; } = new();
    public List<Req> Requests => RequestQueue.ToList();
    public List<string> Pushes { get; } = new();
    public List<string> Presence { get; } = new();
    public string Url { get; }

    public TestSyncServer()
    {
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private static string ReadHead(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n"))
        {
            if (s.Read(one, 0, 1) != 1) throw new EndOfStreamException();
            sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    private async Task Serve(TcpClient c)
    {
        var s = c.GetStream();
        try
        {
            var head = ReadHead(s).Split("\r\n");
            var first = head[0].Split(' ');
            var headers = new Dictionary<string, string>();
            foreach (var line in head.Skip(1).Where(l => l.Length > 0))
            {
                int i = line.IndexOf(':');
                headers[line[..i].Trim().ToLowerInvariant()] = line[(i + 1)..].Trim();
            }
            var body = "";
            if (headers.TryGetValue("content-length", out var cl) && int.Parse(cl) > 0)
            {
                var buf = new byte[int.Parse(cl)];
                int got = 0;
                while (got < buf.Length) got += await s.ReadAsync(buf.AsMemory(got));
                body = Encoding.UTF8.GetString(buf);
            }
            var req = new Req(first[0], first[1], headers, body);
            RequestQueue.Enqueue(req);
            var path = req.Path.Split('?')[0];
            switch (path)
            {
                case "/api/sync/ws":
                    if (!AllowWebSocket) { await Reply(s, WebSocketStatus, "{\"error\":\"no\"}"); break; }
                    await ServeSocket(s, headers);
                    return;
                case "/api/sync/stream":
                    if (StreamStatus != 200) { await Reply(s, StreamStatus, "{\"error\":\"refused\"}"); break; }
                    await Write(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
                    await Write(s, $"event: hello\ndata: {{\"seq\":{_seq},\"transport\":\"sse\"}}\n\n");
                    if (CloseStreamAfterHello) break;
                    lock (_sse) _sse.Add(s);
                    return; // left open for Broadcast
                case "/api/sync/push":
                    lock (Pushes) Pushes.Add(body);
                    if (HangPush) { await Task.Delay(Timeout.Infinite, _cts.Token); break; }
                    await Reply(s, PushStatus, PushStatus == 200 ? $"{{\"ok\":true,\"seq\":{++_seq},\"applied\":[\"a1\"],\"ignored\":[],\"conflicts\":[],\"errors\":[]}}" : "{\"ok\":false,\"error\":\"read-only\"}");
                    break;
                case "/api/sync/presence":
                    lock (Presence) Presence.Add(body);
                    await Reply(s, 200, "{\"ok\":true}");
                    break;
                case "/api/sync/document":
                    await Write(s, "HTTP/1.1 200 OK\r\nContent-Type: application/pdf\r\nX-Sync-Seq: 42\r\nContent-Length: 9\r\nConnection: close\r\n\r\n%PDF-stub");
                    break;
                default:
                    await Reply(s, 404, "{}");
                    break;
            }
        }
        catch (Exception) { }
        c.Dispose();
    }

    private async Task ServeSocket(Stream s, Dictionary<string, string> headers)
    {
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await Write(s, $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\nSec-WebSocket-Protocol: nexpdf-sync\r\n\r\n");
        var ws = WebSocket.CreateFromStream(s, true, "nexpdf-sync", TimeSpan.Zero);
        lock (_sockets) _sockets.Add(ws);
        await Send(ws, $"{{\"event\":\"hello\",\"data\":{{\"seq\":{_seq},\"transport\":\"websocket\"}}}}");
        var buf = new byte[64 * 1024];
        var msg = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                msg.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(msg.ToArray());
                msg.SetLength(0);
                using var d = JsonDocument.Parse(text);
                var type = d.RootElement.GetProperty("type").GetString();
                if (type == "push")
                {
                    lock (Pushes) Pushes.Add(text);
                    var id = d.RootElement.GetProperty("id").GetInt32();
                    await Send(ws, $"{{\"event\":\"pushed\",\"data\":{{\"id\":{id},\"status\":200,\"ok\":true,\"seq\":{++_seq},\"applied\":[\"a1\"],\"ignored\":[],\"conflicts\":[],\"errors\":[]}}}}");
                }
                else if (type == "presence")
                {
                    lock (Presence) Presence.Add(text);
                }
            }
        }
        catch (Exception) { }
        lock (_sockets) _sockets.Remove(ws);
    }

    private static readonly SemaphoreSlim SendGate = new(1, 1);

    private static async Task Send(WebSocket ws, string text)
    {
        await SendGate.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { SendGate.Release(); }
    }

    /// <summary>Sends an event to every open SSE stream and socket.</summary>
    public void Broadcast(string ev, string data)
    {
        List<Stream> streams;
        List<WebSocket> sockets;
        lock (_sse) streams = _sse.ToList();
        lock (_sockets) sockets = _sockets.ToList();
        foreach (var s in streams) Write(s, $"event: {ev}\ndata: {data}\n\n").Wait();
        foreach (var ws in sockets) Send(ws, $"{{\"event\":\"{ev}\",\"data\":{data}}}").Wait();
    }

    public void DropSockets()
    {
        lock (_sockets)
        {
            foreach (var ws in _sockets) ws.Abort();
            _sockets.Clear();
        }
    }

    private static Task Write(Stream s, string text)
    {
        var b = Encoding.UTF8.GetBytes(text);
        return s.WriteAsync(b, 0, b.Length).ContinueWith(_ => s.Flush());
    }

    private static Task Reply(Stream s, int status, string json)
    {
        var b = Encoding.UTF8.GetByteCount(json);
        return Write(s, $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {b}\r\nConnection: close\r\n\r\n{json}");
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_sse) foreach (var s in _sse) s.Dispose();
        DropSockets();
    }
}
