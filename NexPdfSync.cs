using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Nexdevit.NexPdf;

/// <summary>The engine calls <see cref="NexPdfSync"/> uses. <see cref="NexPdfDocument"/> implements it;
/// tests and custom hosts can pass anything else with the same calls.</summary>
public interface INexPdfSyncEngine
{
    /// <summary>The client id this copy versions its changes under.</summary>
    void SetClientId(string clientId);

    /// <summary>Changes made under this copy's client id with a Lamport clock above <paramref name="sinceVersion"/>
    /// (NexPDF Sync JSON <c>{"format","client","clock","changes":[…]}</c>).</summary>
    string ExportLocalJson(ulong sinceVersion);

    /// <summary>Applies remote changes; returns the apply report <c>{"ok","clock","applied","ignored","conflicts","errors"}</c>.</summary>
    string ApplyJson(string changesJson);
}

public sealed partial class NexPdfDocument : INexPdfSyncEngine
{
    void INexPdfSyncEngine.SetClientId(string clientId) => SyncSetClientId(clientId);
    string INexPdfSyncEngine.ExportLocalJson(ulong sinceVersion) => SyncExportLocalJson(sinceVersion);
    string INexPdfSyncEngine.ApplyJson(string changesJson) => SyncApplyJson(changesJson);
}

/// <summary><c>Auto</c> (default): WebSocket, else Server-Sent Events + POST for the rest of the session.</summary>
public enum NexPdfSyncTransport { Auto, WebSocket, Sse }

public enum NexPdfSyncStatus { Connecting, Online, Offline, Closed }

/// <summary>Options of <see cref="NexPdfSync"/>.</summary>
public sealed class NexPdfSyncOptions
{
    public NexPdfSyncOptions(string url) => Url = url;

    /// <summary>Server base URL: <c>https://host</c> (local mode) or <c>https://host/s/&lt;session id&gt;</c>.</summary>
    public string Url { get; set; }

    /// <summary>Stable id of this device ([A-Za-z0-9-_.:@], at most 64). A random UUID when null.</summary>
    public string? ClientId { get; set; }

    /// <summary>Shown to the others (the server uses the token's name when it has one).</summary>
    public string? Name { get; set; }

    /// <summary><c>#RRGGBB</c> for this person's cursor and selection.</summary>
    public string? Color { get; set; }

    /// <summary>Session token: <c>Authorization: Bearer</c>, and the <c>bearer.&lt;token&gt;</c> subprotocol on the socket.</summary>
    public string? Token { get; set; }

    /// <summary>Sequence to catch up from (a previous <see cref="NexPdfSync.Seq"/>); 0 = everything.</summary>
    public long Since { get; set; }

    /// <summary>How often local edits are looked for and pushed (<see cref="TimeSpan.Zero"/>: only on <see cref="NexPdfSync.FlushAsync"/>).</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>First reconnect delay (doubles up to 30 s).</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

    public NexPdfSyncTransport Transport { get; set; } = NexPdfSyncTransport.Auto;

    /// <summary>How long a push, a presence update, a document download or the opening of the change stream may take
    /// before it fails with a <see cref="NexPdfSyncException"/> (the other SDK clients use 120 s). Use
    /// <see cref="Timeout.InfiniteTimeSpan"/> or <see cref="TimeSpan.Zero"/> for no limit.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>How long the change stream may stay silent before the connection is taken for dead and re-opened
    /// with backoff. The server sends a ping every 15 s on both transports, so the default is three beats.
    /// <see cref="Timeout.InfiniteTimeSpan"/> or <see cref="TimeSpan.Zero"/> turns the watchdog off.</summary>
    public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Lock held around every engine call. Pass the lock your app holds while it edits or renders the
    /// same document (MAUI: the <c>PdfView</c>'s), or take <see cref="NexPdfSync.EngineLock"/> around your edits.</summary>
    public SemaphoreSlim? EngineLock { get; set; }

    /// <summary>Where the events are raised (e.g. the UI thread's context). Null: on the client's own threads.</summary>
    public SynchronizationContext? EventContext { get; set; }

    /// <summary>HTTP handler for the SSE stream and the POST requests (proxies, tests). Default: a new <see cref="SocketsHttpHandler"/>.</summary>
    public HttpMessageHandler? HttpHandler { get; set; }
}

/// <summary>A connected person (from the server's <c>presence</c> event).</summary>
public sealed record NexPdfSyncPeer(string Client, string Name, string Color, int Page, (double X, double Y)? Cursor, string User);

/// <summary>What the engine did with a batch of remote changes.</summary>
public sealed class NexPdfSyncApplyReport
{
    internal NexPdfSyncApplyReport(string json)
    {
        Json = json;
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        Ok = !r.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.False;
        Clock = r.TryGetProperty("clock", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetUInt64() : 0;
        Applied = SyncJsonUtil.Strings(r, "applied");
        Ignored = SyncJsonUtil.Strings(r, "ignored");
        Conflicts = SyncJsonUtil.Elements(r, "conflicts");
        Errors = SyncJsonUtil.Elements(r, "errors");
    }

    public bool Ok { get; }
    public ulong Clock { get; }
    public IReadOnlyList<string> Applied { get; }
    public IReadOnlyList<string> Ignored { get; }
    /// <summary><c>{"id","winner","local","remote"}</c> each.</summary>
    public IReadOnlyList<JsonElement> Conflicts { get; }
    /// <summary><c>{"id","error"}</c> each.</summary>
    public IReadOnlyList<JsonElement> Errors { get; }
    /// <summary>The report as the engine wrote it.</summary>
    public string Json { get; }
}

/// <summary>The server's answer to a push.</summary>
public sealed class NexPdfSyncPushResult
{
    internal NexPdfSyncPushResult(JsonElement r, int status)
    {
        Json = r.GetRawText();
        Status = status;
        Ok = r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
        Seq = r.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
        Applied = SyncJsonUtil.Strings(r, "applied");
        Ignored = SyncJsonUtil.Strings(r, "ignored");
        Conflicts = SyncJsonUtil.Elements(r, "conflicts");
        Errors = SyncJsonUtil.Elements(r, "errors");
        Error = r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    public bool Ok { get; }
    /// <summary>HTTP status of the push (also set on WebSocket replies).</summary>
    public int Status { get; }
    public long Seq { get; }
    public IReadOnlyList<string> Applied { get; }
    public IReadOnlyList<string> Ignored { get; }
    /// <summary><c>{"id","current"}</c> each: the server holds a newer version.</summary>
    public IReadOnlyList<JsonElement> Conflicts { get; }
    /// <summary><c>{"id","error"}</c> each.</summary>
    public IReadOnlyList<JsonElement> Errors { get; }
    internal string? Error { get; }
    public string Json { get; }
}

/// <summary>Arguments of <see cref="NexPdfSync.Remote"/>: the engine's report and the batch applied (own echoes removed).</summary>
public sealed class NexPdfSyncRemoteEventArgs : EventArgs
{
    internal NexPdfSyncRemoteEventArgs(NexPdfSyncApplyReport report, string changesJson)
    {
        Report = report;
        ChangesJson = changesJson;
    }

    public NexPdfSyncApplyReport Report { get; }
    public string ChangesJson { get; }
}

/// <summary>A sync request failed; <see cref="HttpStatus"/> is its HTTP status when there was one.</summary>
public sealed class NexPdfSyncException : Exception
{
    public NexPdfSyncException(string message, int httpStatus = 0, Exception? inner = null) : base(message, inner) => HttpStatus = httpStatus;

    public int HttpStatus { get; }

    /// <summary>Bad token, read-only, unlicensed or no such session: retrying will not help.</summary>
    public bool IsFatal => HttpStatus is 401 or 402 or 403 or 404;
}

/// <summary>Incremental <c>text/event-stream</c> parser.</summary>
public sealed class SseParser
{
    private readonly Action<string, string> _onEvent;
    private readonly StringBuilder _buf = new();
    private readonly List<string> _data = new();
    private string _event = "";

    public SseParser(Action<string, string> onEvent) => _onEvent = onEvent;

    /// <summary>Feeds decoded text; complete events are reported as they end.</summary>
    public void Push(string chunk)
    {
        _buf.Append(chunk);
        for (;;)
        {
            int nl = -1;
            for (int i = 0; i < _buf.Length; i++)
                if (_buf[i] == '\n' || _buf[i] == '\r') { nl = i; break; }
            if (nl < 0) return;
            int len = 1;
            if (_buf[nl] == '\r')
            {
                // A lone '\r' at the end may be the first half of "\r\n": wait for more.
                if (nl == _buf.Length - 1) return;
                if (_buf[nl + 1] == '\n') len = 2;
            }
            var line = _buf.ToString(0, nl);
            _buf.Remove(0, nl + len);
            Line(line);
        }
    }

    private void Line(string line)
    {
        if (line.Length == 0)
        {
            if (_data.Count > 0) _onEvent(_event.Length > 0 ? _event : "message", string.Join("\n", _data));
            _event = "";
            _data.Clear();
            return;
        }
        if (line[0] == ':') return;
        int colon = line.IndexOf(':');
        var field = colon < 0 ? line : line.Substring(0, colon);
        var value = colon < 0 ? "" : line.Substring(colon + 1);
        if (value.StartsWith(" ")) value = value.Substring(1);
        if (field == "event") _event = value;
        else if (field == "data") _data.Add(value);
    }
}

/// <summary>
/// Real-time collaboration with a NexPDF WebViewer server (<c>/api/sync/*</c>): every annotation, comment,
/// form value, bookmark and page change made in the document is pushed to the server, and changes from
/// the others are applied as they happen. WebSocket first (<c>/api/sync/ws</c>), Server-Sent Events + POST
/// when the socket never reaches <c>hello</c>. Same protocol and behaviour as every NexPDF SDK client
/// (crates/nexpdf-annot/SYNC.md).
/// </summary>
/// <example>
/// <code>
/// var sync = new NexPdfSync(new NexPdfSyncOptions(baseUrl) { Name = "Ana", Token = token });
/// var doc = NexPdfDocument.OpenBytes(await sync.DownloadDocumentAsync());
/// sync.Attach(doc);
/// sync.Remote += (_, e) => Redraw();
/// await sync.ConnectAsync();
/// await sync.EngineLock.WaitAsync(); try { doc.AddAnnotation(…); } finally { sync.EngineLock.Release(); }
/// await sync.FlushAsync(); // or let the timer push it
/// </code>
/// </example>
public sealed class NexPdfSync : IDisposable
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

    private readonly NexPdfSyncOptions _opts;
    private readonly string _base;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _requests = new();
    private INexPdfSyncEngine? _engine;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Timer? _timer;
    private TaskCompletionSource<bool> _online = NewOnline();
    private ClientWebSocket? _socket;
    private bool _socketFailed;
    private TimeSpan _delay;
    private int _nextRequest = 1;
    private long _seq;
    private ulong _pushedClock;
    private volatile bool _closed = true;
    private int _timerFlushBusy;
    private IReadOnlyList<NexPdfSyncPeer> _peers = Array.Empty<NexPdfSyncPeer>();

    /// <summary>A client with no document yet (use <see cref="DownloadDocumentAsync"/>, then <see cref="Attach"/>).</summary>
    public NexPdfSync(NexPdfSyncOptions options) : this(null, options) { }

    /// <summary>Keeps <paramref name="engine"/> (usually a <see cref="NexPdfDocument"/>) in sync with the server.</summary>
    public NexPdfSync(INexPdfSyncEngine? engine, NexPdfSyncOptions options)
    {
        _opts = options ?? throw new ArgumentNullException(nameof(options));
        _base = options.Url.TrimEnd('/');
        ClientId = string.IsNullOrEmpty(options.ClientId) ? Guid.NewGuid().ToString() : options.ClientId!;
        _seq = options.Since;
        _delay = options.ReconnectDelay;
        EngineLock = options.EngineLock ?? new SemaphoreSlim(1, 1);
        _http = new HttpClient(options.HttpHandler ?? new SocketsHttpHandler(), disposeHandler: options.HttpHandler == null)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        if (engine != null)
        {
            _engine = engine;
            WithEngineSync(e => { e.SetClientId(ClientId); return 0; });
        }
    }

    public string ClientId { get; }

    /// <summary>Held around every engine call; hold it too while you edit the document from another thread.</summary>
    public SemaphoreSlim EngineLock { get; }

    /// <summary>Last server sequence seen (pass it as <see cref="NexPdfSyncOptions.Since"/> to resume).</summary>
    public long Seq => Interlocked.Read(ref _seq);

    /// <summary>Lamport clock of the last successful push (local changes after it are pending).</summary>
    public ulong PushedClock
    {
        get { lock (_gate) return _pushedClock; }
    }

    /// <summary>The other people connected (own client excluded).</summary>
    public IReadOnlyList<NexPdfSyncPeer> Peers => Volatile.Read(ref _peers);

    public NexPdfSyncStatus Status { get; private set; } = NexPdfSyncStatus.Closed;

    /// <summary>The transport of the current connection, null while not connected.</summary>
    public NexPdfSyncTransport? Transport { get; private set; }

    /// <summary>A batch of remote changes was applied.</summary>
    public event EventHandler<NexPdfSyncRemoteEventArgs>? Remote;
    /// <summary>Local changes reached the server.</summary>
    public event EventHandler<NexPdfSyncPushResult>? Pushed;
    /// <summary>Conflicts of an apply (<c>{"id","winner","local","remote"}</c>) or of a push (<c>{"id","current"}</c>).</summary>
    public event EventHandler<IReadOnlyList<JsonElement>>? Conflict;
    public event EventHandler<IReadOnlyList<NexPdfSyncPeer>>? Presence;
    public event EventHandler<NexPdfSyncStatus>? StatusChanged;
    /// <summary>The server's document was replaced: download it again (<see cref="DownloadDocumentAsync"/>) and <see cref="Attach"/> it.</summary>
    public event EventHandler<long>? Reload;
    public event EventHandler<Exception>? Error;

    // ---- engine -----------------------------------------------------------------------------

    private T WithEngineSync<T>(Func<INexPdfSyncEngine, T> f)
    {
        EngineLock.Wait();
        try { return f(_engine ?? throw new InvalidOperationException("NexPdfSync: no document attached")); }
        finally { EngineLock.Release(); }
    }

    private async Task<T> WithEngine<T>(Func<INexPdfSyncEngine, T> f)
    {
        await EngineLock.WaitAsync().ConfigureAwait(false);
        try { return f(_engine ?? throw new InvalidOperationException("NexPdfSync: no document attached")); }
        finally { EngineLock.Release(); }
    }

    /// <summary>Switches to another engine document (e.g. reopened after <see cref="Reload"/>).</summary>
    public void Attach(INexPdfSyncEngine engine)
    {
        EngineLock.Wait();
        try
        {
            engine.SetClientId(ClientId);
            _engine = engine;
        }
        finally { EngineLock.Release(); }
        lock (_gate) _pushedClock = 0;
    }

    // ---- events -----------------------------------------------------------------------------

    private void Raise(Action fire, bool isError = false)
    {
        void Run()
        {
            try { fire(); }
            catch (Exception e) when (!isError) { Raise(() => Error?.Invoke(this, e), true); }
            catch (Exception) { /* an Error handler threw: nothing left to tell */ }
        }
        var ctx = _opts.EventContext;
        if (ctx != null) ctx.Post(_ => Run(), null);
        else Run();
    }

    private void EmitError(Exception e) => Raise(() => Error?.Invoke(this, e), true);

    private void SetStatus(NexPdfSyncStatus s)
    {
        lock (_gate)
        {
            if (Status == s) return;
            Status = s;
        }
        Raise(() => StatusChanged?.Invoke(this, s));
    }

    // ---- connection -------------------------------------------------------------------------

    private static TaskCompletionSource<bool> NewOnline() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Opens the change stream; completes once the server said hello, fails on a refusal
    /// (401, 402, 403, 404). Reconnects by itself with backoff.</summary>
    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        Task online;
        lock (_gate)
        {
            if (_closed)
            {
                _closed = false;
                if (_online.Task.IsCompleted) _online = NewOnline();
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                _loop = Task.Run(() => RunAsync(ct));
                if (_opts.FlushInterval > TimeSpan.Zero && _timer == null)
                    _timer = new Timer(_ => OnTimer(), null, _opts.FlushInterval, _opts.FlushInterval);
            }
            online = _online.Task;
        }
        return cancellationToken.CanBeCanceled ? online.WaitAsync(cancellationToken) : online;
    }

    private void OnTimer()
    {
        if (Status != NexPdfSyncStatus.Online || _engine == null) return;
        // One timer-driven flush at a time: a tick that finds the previous push still in flight is dropped
        // (the next tick sends everything made meanwhile), so a slow server cannot pile flushes up.
        if (Interlocked.CompareExchange(ref _timerFlushBusy, 1, 0) != 0) return;
        FlushAsync().ContinueWith(t =>
        {
            Volatile.Write(ref _timerFlushBusy, 0);
            if (t.IsFaulted) EmitError(t.Exception!.GetBaseException());
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    private static bool Limited(TimeSpan t) => t > TimeSpan.Zero && t != Timeout.InfiniteTimeSpan;

    /// <summary>A token that fires after <see cref="NexPdfSyncOptions.RequestTimeout"/> or when <paramref name="ct"/> does.</summary>
    private CancellationTokenSource RequestSource(CancellationToken ct)
    {
        var src = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (Limited(_opts.RequestTimeout)) src.CancelAfter(_opts.RequestTimeout);
        return src;
    }

    private NexPdfSyncException TimedOut(string what) =>
        new($"{what}: no answer within {_opts.RequestTimeout.TotalSeconds:0.#} s");

    private string Query()
    {
        var q = new StringBuilder($"since={Seq}&client={Uri.EscapeDataString(ClientId)}");
        if (!string.IsNullOrEmpty(_opts.Name)) q.Append("&name=").Append(Uri.EscapeDataString(_opts.Name));
        if (!string.IsNullOrEmpty(_opts.Color)) q.Append("&color=").Append(Uri.EscapeDataString(_opts.Color));
        return q.ToString();
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? json = null)
    {
        var req = new HttpRequestMessage(method, _base + path);
        req.Headers.TryAddWithoutValidation("X-Client", ClientId);
        if (!string.IsNullOrEmpty(_opts.Token)) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _opts.Token);
        if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return req;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SetStatus(NexPdfSyncStatus.Connecting);
            var mode = _opts.Transport;
            bool useSocket = mode == NexPdfSyncTransport.WebSocket || (mode == NexPdfSyncTransport.Auto && !_socketFailed);
            try
            {
                if (useSocket)
                {
                    bool hello = await RunSocketAsync(ct).ConfigureAwait(false);
                    if (!hello && mode == NexPdfSyncTransport.Auto)
                    {
                        // Upgrades blocked, or the server refused (the SSE request will say why).
                        _socketFailed = true;
                        continue;
                    }
                }
                else
                {
                    await RunStreamAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (NexPdfSyncException e) when (e.IsFatal)
            {
                EmitError(e);
                _online.TrySetException(e);
                Close();
                return;
            }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) return;
                EmitError(e);
            }
            if (ct.IsCancellationRequested) return;
            SetStatus(NexPdfSyncStatus.Offline);
            var wait = _delay;
            _delay = TimeSpan.FromTicks(Math.Min(_delay.Ticks * 2, MaxDelay.Ticks));
            try { await Task.Delay(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void OnHello(NexPdfSyncTransport transport)
    {
        Transport = transport;
        _delay = _opts.ReconnectDelay;
        SetStatus(NexPdfSyncStatus.Online);
        _online.TrySetResult(true);
    }

    /// <summary>One WebSocket connection; returns whether the server said hello.</summary>
    private async Task<bool> RunSocketAsync(CancellationToken ct)
    {
        var url = new Uri(SocketBase(_base) + "/api/sync/ws?" + Query());
        var ws = new ClientWebSocket();
        var activity = new ActivityClock();
        SocketsHttpHandler? handler = null;
        HttpMessageInvoker? invoker = null;
        using var watchdogStop = new CancellationTokenSource();
        bool hello = false;
        try
        {
            try
            {
                ws.Options.AddSubProtocol("nexpdf-sync");
                if (!string.IsNullOrEmpty(_opts.Token))
                {
                    ws.Options.AddSubProtocol("bearer." + _opts.Token);
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + _opts.Token);
                }
                ws.Options.SetRequestHeader("X-Client", ClientId);
                ws.Options.CollectHttpResponseDetails = true;
                // The server pings every 15 s, and ClientWebSocket answers those control frames itself, so ReceiveAsync
                // never returns for them. The connection goes through a stream that records when bytes last arrived (a
                // ping is bytes): the watchdog below drops a socket that stayed silent for StreamIdleTimeout. This works
                // on every runtime, unlike ClientWebSocketOptions.KeepAliveTimeout (.NET 9+).
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                handler = new SocketsHttpHandler
                {
                    ConnectCallback = async (context, token) =>
                    {
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                        try
                        {
                            await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                            return new ActivityStream(new NetworkStream(socket, ownsSocket: true), activity);
                        }
                        catch
                        {
                            socket.Dispose();
                            throw;
                        }
                    },
                };
                invoker = new HttpMessageInvoker(handler, disposeHandler: true);
                await ws.ConnectAsync(url, invoker, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                int status = (int)ws.HttpStatusCode;
                if (_opts.Transport == NexPdfSyncTransport.WebSocket)
                    throw new NexPdfSyncException($"sync socket: {(status != 0 ? "HTTP " + status : e.Message)}", status, e);
                return false; // Auto: switch to SSE
            }
            lock (_gate) _socket = ws;
            if (Limited(_opts.StreamIdleTimeout)) _ = WatchSocketAsync(ws, activity, watchdogStop.Token);
            var buffer = new byte[16 * 1024];
            var message = new MemoryStream();
            while (!ct.IsCancellationRequested)
            {
                WebSocketReceiveResult r;
                try
                {
                    r = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    if (hello) EmitError(e);
                    break;
                }
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                if (r.MessageType != WebSocketMessageType.Text) continue;
                string? ev;
                JsonElement data;
                try
                {
                    using var d = JsonDocument.Parse(text);
                    ev = d.RootElement.TryGetProperty("event", out var e) ? e.GetString() : null;
                    data = d.RootElement.TryGetProperty("data", out var v) ? v.Clone() : default;
                }
                catch (JsonException e)
                {
                    EmitError(e);
                    continue;
                }
                if (ev == "pushed")
                {
                    int id = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("id", out var idv) && idv.TryGetInt32(out var n) ? n : -1;
                    TaskCompletionSource<JsonElement>? waiter;
                    lock (_gate)
                    {
                        _requests.Remove(id, out waiter);
                    }
                    waiter?.TrySetResult(data);
                    continue;
                }
                if (ev == "hello")
                {
                    hello = true;
                    OnHello(NexPdfSyncTransport.WebSocket);
                }
                if (ev != null)
                {
                    try { await HandleEventAsync(ev, data).ConfigureAwait(false); }
                    catch (Exception e) { EmitError(e); }
                }
            }
            return hello;
        }
        finally
        {
            List<TaskCompletionSource<JsonElement>> pending;
            lock (_gate)
            {
                if (_socket == ws) _socket = null;
                pending = _requests.Values.ToList();
                _requests.Clear();
            }
            Transport = null;
            watchdogStop.Cancel();
            foreach (var p in pending) p.TrySetException(new NexPdfSyncException("sync socket closed"));
            ws.Abort();
            ws.Dispose();
            invoker?.Dispose();
        }
    }

    /// <summary>Drops the socket when no byte arrived for <see cref="NexPdfSyncOptions.StreamIdleTimeout"/>.</summary>
    private async Task WatchSocketAsync(ClientWebSocket ws, ActivityClock activity, CancellationToken stop)
    {
        var idle = _opts.StreamIdleTimeout;
        var period = TimeSpan.FromMilliseconds(Math.Max(20, Math.Min(1000, idle.TotalMilliseconds / 4)));
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(period, stop).ConfigureAwait(false);
                if (ws.State != WebSocketState.Open) return;
                if (TimeSpan.FromMilliseconds(Environment.TickCount64 - activity.LastRead) > idle)
                {
                    EmitError(new NexPdfSyncException($"sync socket: nothing received for {idle.TotalSeconds:0.#} s"));
                    AbortSocket(ws);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>When bytes last came in on a connection (milliseconds on <see cref="Environment.TickCount64"/>).</summary>
    private sealed class ActivityClock
    {
        private long _last = Environment.TickCount64;
        public long LastRead => Interlocked.Read(ref _last);
        public void Touch() => Interlocked.Exchange(ref _last, Environment.TickCount64);
    }

    /// <summary>A stream that notes every read that returned data (WebSocket pings are control frames the API hides).</summary>
    private sealed class ActivityStream : Stream
    {
        private readonly Stream _inner;
        private readonly ActivityClock _clock;

        public ActivityStream(Stream inner, ActivityClock clock) { _inner = inner; _clock = clock; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0) _clock.Touch();
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) _clock.Touch();
            return n;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override void Flush() => _inner.Flush();
        public override bool CanRead => _inner.CanRead;
        public override bool CanWrite => _inner.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static string SocketBase(string b) =>
        b.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? "wss:" + b.Substring(6)
        : b.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? "ws:" + b.Substring(5)
        : b;

    /// <summary>One SSE connection, until the server ends it.</summary>
    private async Task RunStreamAsync(CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "/api/sync/stream?" + Query());
        req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        HttpResponseMessage res;
        using (var opening = RequestSource(ct))
        {
            try { res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, opening.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut("sync stream"); }
        }
        using var _ = res;
        if (!res.IsSuccessStatusCode)
            throw new NexPdfSyncException($"sync stream: HTTP {(int)res.StatusCode}", (int)res.StatusCode);
        using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try { await ReadStreamAsync(stream, ct).ConfigureAwait(false); }
        finally { Transport = null; }
    }

    private async Task ReadStreamAsync(Stream stream, CancellationToken ct)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var events = new List<(string Event, string Data)>();
        var parser = new SseParser((e, d) => events.Add((e, d)));
        var bytes = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        for (;;)
        {
            // The server writes at least a ping comment every 15 s: no byte for StreamIdleTimeout means the
            // connection died without a FIN (NAT, sleep, a proxy): give up on it so the loop reconnects.
            int n;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                if (Limited(_opts.StreamIdleTimeout)) idle.CancelAfter(_opts.StreamIdleTimeout);
                try { n = await stream.ReadAsync(bytes, idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new NexPdfSyncException($"sync stream: nothing received for {_opts.StreamIdleTimeout.TotalSeconds:0.#} s");
                }
            }
            if (n == 0) return;
            int c = decoder.GetChars(bytes, 0, n, chars, 0);
            parser.Push(new string(chars, 0, c));
            foreach (var (ev, data) in events)
            {
                if (ev == "hello") OnHello(NexPdfSyncTransport.Sse);
                try { await HandleEventAsync(ev, data).ConfigureAwait(false); }
                catch (Exception e) { EmitError(e); }
            }
            events.Clear();
        }
    }

    // ---- server events ----------------------------------------------------------------------

    /// <summary>Handles one server event, its data as JSON text (exposed for custom transports and tests).</summary>
    public Task HandleEventAsync(string ev, string data)
    {
        JsonElement v;
        try
        {
            using var d = JsonDocument.Parse(data);
            v = d.RootElement.Clone();
        }
        catch (JsonException e)
        {
            EmitError(e);
            return Task.CompletedTask;
        }
        return HandleEventAsync(ev, v);
    }

    private Task HandleEventAsync(string ev, JsonElement v)
    {
        switch (ev)
        {
            case "error":
                var msg = v.ValueKind == JsonValueKind.Object && v.TryGetProperty("error", out var m) ? m.ToString() : "error";
                EmitError(new NexPdfSyncException("sync server: " + msg));
                break;
            case "changes":
                return ApplyRemoteAsync(v);
            case "presence":
                var peers = new List<NexPdfSyncPeer>();
                if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("peers", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    foreach (var p in arr.EnumerateArray())
                    {
                        var peer = ParsePeer(p);
                        if (peer.Client != ClientId) peers.Add(peer);
                    }
                Volatile.Write(ref _peers, peers);
                Raise(() => Presence?.Invoke(this, peers));
                break;
            case "reload":
                long rs = SyncJsonUtil.Long(v, "seq");
                long seq = Advance(rs);
                Raise(() => Reload?.Invoke(this, seq));
                break;
            case "hello":
                if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("seq", out var hs) && hs.ValueKind == JsonValueKind.Number && hs.GetInt64() < Seq)
                {
                    // The server lost changes we saw (restored without its log): take everything again.
                    Interlocked.Exchange(ref _seq, 0);
                }
                break;
        }
        return Task.CompletedTask;
    }

    private static NexPdfSyncPeer ParsePeer(JsonElement p)
    {
        string S(string k) => p.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
        (double, double)? cursor = null;
        if (p.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.Object
            && c.TryGetProperty("x", out var x) && c.TryGetProperty("y", out var y)
            && x.ValueKind == JsonValueKind.Number && y.ValueKind == JsonValueKind.Number)
            cursor = (x.GetDouble(), y.GetDouble());
        return new NexPdfSyncPeer(S("client"), S("name"), S("color"), (int)SyncJsonUtil.Long(p, "page"), cursor, S("user"));
    }

    private long Advance(long seq)
    {
        long cur;
        do
        {
            cur = Interlocked.Read(ref _seq);
            if (seq <= cur) return cur;
        } while (Interlocked.CompareExchange(ref _seq, seq, cur) != cur);
        return seq;
    }

    /// <summary>Applies a batch from the server (skipping our own echoes) and advances <see cref="Seq"/> once it applied.</summary>
    private async Task ApplyRemoteAsync(JsonElement set)
    {
        if (set.ValueKind != JsonValueKind.Object) return;
        var node = JsonNode.Parse(set.GetRawText())!.AsObject();
        var kept = new JsonArray();
        if (node["changes"] is JsonArray all)
            foreach (var c in all)
                if (c?["version"]?["client"]?.GetValue<string>() != ClientId) kept.Add(c?.DeepClone());
        if (kept.Count > 0)
        {
            node["changes"] = kept;
            var json = node.ToJsonString();
            var reportJson = await WithEngine(e => e.ApplyJson(json)).ConfigureAwait(false);
            var report = new NexPdfSyncApplyReport(reportJson);
            if (report.Conflicts.Count > 0) Raise(() => Conflict?.Invoke(this, report.Conflicts));
            var args = new NexPdfSyncRemoteEventArgs(report, json);
            Raise(() => Remote?.Invoke(this, args));
        }
        if (set.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number) Advance(s.GetInt64());
    }

    // ---- requests ---------------------------------------------------------------------------

    private ClientWebSocket? OpenSocket()
    {
        lock (_gate) return _socket is { State: WebSocketState.Open } ws && Transport == NexPdfSyncTransport.WebSocket ? ws : null;
    }

    private async Task SendAsync(ClientWebSocket ws, string text, string what, CancellationToken ct)
    {
        using var src = RequestSource(ct);
        try
        {
            await _sendLock.WaitAsync(src.Token).ConfigureAwait(false);
            try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, src.Token).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AbortSocket(ws);
            throw TimedOut(what);
        }
    }

    /// <summary>A socket that did not take or answer a request is dead as far as we can tell: drop it so the loop reconnects.</summary>
    private static void AbortSocket(ClientWebSocket ws)
    {
        try { ws.Abort(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Pushes local changes made since the last push (over the socket when it is open, else
    /// <c>POST /api/sync/push</c>). Null when there was nothing to push.</summary>
    public async Task<NexPdfSyncPushResult?> FlushAsync(CancellationToken cancellationToken = default)
    {
        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ulong since = PushedClock;
            var json = await WithEngine(e => e.ExportLocalJson(since)).ConfigureAwait(false);
            ulong clock;
            int count;
            using (var d = JsonDocument.Parse(json))
            {
                var r = d.RootElement;
                clock = r.TryGetProperty("clock", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetUInt64() : 0;
                count = r.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.Array ? ch.GetArrayLength() : 0;
            }
            if (count == 0)
            {
                lock (_gate) _pushedClock = Math.Max(_pushedClock, clock);
                return null;
            }
            NexPdfSyncPushResult result;
            var ws = OpenSocket();
            if (ws != null)
            {
                var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                int id;
                lock (_gate)
                {
                    id = _nextRequest++;
                    _requests[id] = waiter;
                }
                JsonElement reply;
                try
                {
                    await SendAsync(ws, "{\"type\":\"push\",\"id\":" + id + ",\"changes\":" + json + "}", "sync push", cancellationToken).ConfigureAwait(false);
                    using var wait = RequestSource(cancellationToken);
                    try { reply = await waiter.Task.WaitAsync(wait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        AbortSocket(ws); // no reply: the link is dead (the changes stay pending and go again)
                        throw TimedOut("sync push");
                    }
                }
                finally
                {
                    lock (_gate) _requests.Remove(id);
                }
                int st = reply.TryGetProperty("status", out var sv) && sv.TryGetInt32(out var si) ? si : 200;
                result = new NexPdfSyncPushResult(reply, st);
            }
            else
            {
                using var req = Request(HttpMethod.Post, "/api/sync/push", json);
                using var src = RequestSource(cancellationToken);
                string body;
                HttpStatusCode status;
                try
                {
                    using var res = await _http.SendAsync(req, src.Token).ConfigureAwait(false);
                    status = res.StatusCode;
                    body = await res.Content.ReadAsStringAsync(src.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw TimedOut("sync push");
                }
                try
                {
                    using var d = JsonDocument.Parse(body);
                    result = new NexPdfSyncPushResult(d.RootElement, (int)status);
                }
                catch (JsonException)
                {
                    throw new NexPdfSyncException($"sync push: HTTP {(int)status}", (int)status);
                }
            }
            if (result.Status != 200 || !result.Ok)
                throw new NexPdfSyncException($"sync push: HTTP {result.Status} {result.Error}".TrimEnd(), result.Status);
            // Only now are these changes safe on the server.
            lock (_gate) _pushedClock = Math.Max(_pushedClock, clock);
            if (result.Conflicts.Count > 0) Raise(() => Conflict?.Invoke(this, result.Conflicts));
            Raise(() => Pushed?.Invoke(this, result));
            return result;
        }
        finally { _flushGate.Release(); }
    }

    /// <summary>Shares where this person is: a page and a cursor in PDF points (null: none).</summary>
    public async Task SetPresenceAsync(int page, (double X, double Y)? cursor = null, CancellationToken cancellationToken = default)
    {
        var o = new JsonObject
        {
            ["client"] = ClientId,
            ["name"] = _opts.Name ?? "",
            ["color"] = _opts.Color ?? "",
            ["page"] = page,
            ["cursor"] = cursor is { } c ? new JsonObject { ["x"] = c.X, ["y"] = c.Y } : null,
        };
        var ws = OpenSocket();
        if (ws != null)
        {
            var msg = new JsonObject { ["type"] = "presence" };
            foreach (var kv in o) msg[kv.Key] = kv.Value?.DeepClone();
            await SendAsync(ws, msg.ToJsonString(), "sync presence", cancellationToken).ConfigureAwait(false);
            return;
        }
        using var req = Request(HttpMethod.Post, "/api/sync/presence", o.ToJsonString());
        using var src = RequestSource(cancellationToken);
        try
        {
            using var res = await _http.SendAsync(req, src.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) throw new NexPdfSyncException($"sync presence: HTTP {(int)res.StatusCode}", (int)res.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimedOut("sync presence");
        }
    }

    /// <summary>The server's current document (start point for a new copy, or after <see cref="Reload"/>);
    /// sets <see cref="Seq"/> from <c>X-Sync-Seq</c>.</summary>
    public async Task<byte[]> DownloadDocumentAsync(CancellationToken cancellationToken = default)
    {
        using var req = Request(HttpMethod.Get, "/api/sync/document");
        using var src = RequestSource(cancellationToken);
        try
        {
            using var res = await _http.SendAsync(req, src.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) throw new NexPdfSyncException($"sync document: HTTP {(int)res.StatusCode}", (int)res.StatusCode);
            if (res.Headers.TryGetValues("X-Sync-Seq", out var values) && long.TryParse(values.FirstOrDefault(), out var seq))
                Interlocked.Exchange(ref _seq, seq);
            return await res.Content.ReadAsByteArrayAsync(src.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimedOut("sync document");
        }
    }

    /// <summary>Stops syncing (pending local edits stay in the document; call <see cref="FlushAsync"/> first to send them).</summary>
    public void Close()
    {
        CancellationTokenSource? cts;
        ClientWebSocket? ws;
        lock (_gate)
        {
            _closed = true;
            cts = _cts;
            _cts = null;
            ws = _socket;
            _socket = null;
            _timer?.Dispose();
            _timer = null;
        }
        _online.TrySetCanceled();
        cts?.Cancel();
        try { ws?.Abort(); } catch (ObjectDisposedException) { }
        Transport = null;
        SetStatus(NexPdfSyncStatus.Closed);
    }

    public void Dispose()
    {
        Close();
        _http.Dispose();
    }
}

internal static class SyncJsonUtil
{
    internal static IReadOnlyList<string> Strings(JsonElement r, string k) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText()).ToList()
            : Array.Empty<string>();

    internal static IReadOnlyList<JsonElement> Elements(JsonElement r, string k) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(e => e.Clone()).ToList()
            : Array.Empty<JsonElement>();

    internal static long Long(JsonElement r, string k) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
