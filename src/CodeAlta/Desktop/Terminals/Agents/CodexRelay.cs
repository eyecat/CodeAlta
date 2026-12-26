using System.Diagnostics;
using System.Threading.Channels;
using CodeAlta.Core.Processes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>
/// What stands between the interface of Codex and its app-server for one launch. The host runs the app-server
/// (<c>codex app-server</c>, on its standard streams, so that nothing else reaches it) and gives the interface an
/// address of the loopback to connect to (<c>--remote</c>). Every message is passed on unchanged, and read on its
/// way by a <see cref="CodexConversation"/>: the host knows which conversation the Console shows because it sees
/// the interface ask for it. What Chat sends goes to the app-server on the same connection, and the interface shows
/// it as it shows what any client of its thread does.
/// <para>
/// The interface is the program of the terminal, which owns it. The app-server is a process of the host for that
/// launch: it starts before the interface and is ended with it.
/// </para>
/// <para>
/// Nothing waits for the app-server or the interface while it holds a lock: what goes to the app-server is queued
/// and written by one task, what goes to the interface is written by one other. A peer that sends more than is read
/// (a message without an end, a queue that fills) ends the relay. One the host can no longer follow only loses Chat.
/// </para>
/// </summary>
internal sealed class CodexRelay : ITerminalAgentRelay
{
    /// <summary>The largest message that is read from the interface or from the app-server, in bytes.</summary>
    internal const int MaximumMessageBytes = 64 * 1024 * 1024;
    /// <summary>The most messages that wait to be written to the app-server.</summary>
    internal const int MaximumQueuedMessages = 4096;
    /// <summary>How long the end of the app-server is waited for once it was asked.</summary>
    internal static readonly TimeSpan EndPatience = TimeSpan.FromSeconds(5);

    private static readonly JsonDocumentOptions Reading = new() { MaxDepth = 256 };

    private readonly Lock _gate = new();
    private readonly ChildProcess _server;
    private readonly HttpListener _listener;
    private readonly string _token;
    private readonly CodexConversation _conversation;
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource<TerminalAgent> _agent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> _toServer = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaximumQueuedMessages) { SingleReader = true });
    private WebSocket? _interface;
    private bool _taken;
    private readonly int _maximumMessageBytes;
    private long _sequence, _queuedBytes;
    private Task? _cleanup;

    private CodexRelay(ChildProcess server, HttpListener listener, string url, string launch, string token, int maximumMessageBytes)
    {
        (_server, _listener, Url, _token, _maximumMessageBytes) = (server, listener, url, token, maximumMessageBytes);
        _conversation = new CodexConversation("codealta-" + launch[..Math.Min(8, launch.Length)] + "-", static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            static () => (long)TimeProvider.System.GetElapsedTime(0).TotalMilliseconds);
        _ = Task.Run(AcceptAsync);
        _ = Task.Run(PumpServerAsync);
        _ = Task.Run(WriteServerAsync);
        _ = Task.Run(WatchServerAsync);
    }

    /// <inheritdoc />
    public string Url { get; }

    /// <inheritdoc />
    public string? Folder => null;

    /// <summary>The process of the app-server of this launch.</summary>
    internal int ServerProcessId => _server.Id;

    /// <summary>Starts the app-server of a launch and the address its interface connects to.</summary>
    /// <param name="executable">The program of Codex.</param>
    /// <param name="folder">The folder the agent works in.</param>
    /// <param name="launch">The identifier of the launch.</param>
    /// <param name="token">What the interface names itself with, once.</param>
    /// <returns>The relay, or null when the app-server or the address could not be started.</returns>
    internal static CodexRelay? Start(string executable, string folder, string launch, string token) => Start(executable, folder, launch, token, MaximumMessageBytes);

    /// <summary>Starts the app-server of a launch and the address its interface connects to, with the size of the largest message read.</summary>
    /// <param name="executable">The program of Codex.</param>
    /// <param name="folder">The folder the agent works in.</param>
    /// <param name="launch">The identifier of the launch.</param>
    /// <param name="token">What the interface names itself with, once.</param>
    /// <param name="maximumMessageBytes">The largest message read, in bytes; twice as many may wait to be written to the app-server.</param>
    /// <returns>The relay, or null when the app-server or the address could not be started.</returns>
    internal static CodexRelay? Start(string executable, string folder, string launch, string token, int maximumMessageBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumMessageBytes, 1);
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentException.ThrowIfNullOrEmpty(launch);
        ArgumentException.ThrowIfNullOrEmpty(token);
        ChildProcess? server = null;
        try
        {
            var start = new ProcessStartInfo(executable) { WorkingDirectory = Directory.Exists(folder) ? folder : Environment.CurrentDirectory, CreateNoWindow = true };
            start.ArgumentList.Add("app-server");
            // The relay writes its input and reads its output as bytes; what it logs is dropped without a pipe to drain.
            server = ChildProcess.Start(start, ChildProcessStreams.Input | ChildProcessStreams.Output, ChildProcessStreams.Error);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                int port;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((IPEndPoint)probe.LocalEndpoint).Port;
                }
                // Only the loopback, and the whole address: the interface takes a host and a port, no path.
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try { listener.Start(); }
                catch (HttpListenerException) { listener.Close(); continue; }
                return new CodexRelay(server, listener, $"ws://127.0.0.1:{port}", launch, token, maximumMessageBytes);
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            // Codex then starts as in any terminal.
        }
        if (server is not null)
        {
            try { server.Kill(); }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
            server.Dispose();
        }
        return null;
    }

    /// <inheritdoc />
    public void Bind(TerminalAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agent.TrySetResult(agent);
    }

    // The interface connects once. Whatever else asks is refused, before and after.
    private async Task AcceptAsync()
    {
        var cancellationToken = _closing.Token;
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { return; }
            var credential = context.Request.Headers["Authorization"] is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : null;
            bool first;
            lock (_gate)
            {
                first = !_taken && context.Request.IsWebSocketRequest && IPAddress.IsLoopback(context.Request.RemoteEndPoint.Address) && credential is not null
                    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(credential), Encoding.UTF8.GetBytes(_token));
                if (first) _taken = true;
            }
            if (!first)
            {
                try { context.Response.StatusCode = 403; context.Response.Close(); }
                catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
                continue;
            }
            try
            {
                var accepted = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                lock (_gate) _interface = accepted.WebSocket;
                _ = Task.Run(() => PumpInterfaceAsync(accepted.WebSocket));
                _ = Task.Run(PumpCommandsAsync);
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                _ = DisposeAsync();
                return;
            }
        }
    }

    private async Task PumpInterfaceAsync(WebSocket socket)
    {
        var cancellationToken = _closing.Token;
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult read;
                do
                {
                    read = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    // The protocol is text: anything else, or more than is read, ends the link.
                    if (read.MessageType != WebSocketMessageType.Text) return;
                    if (message.Length + read.Count > _maximumMessageBytes) return;
                    message.Write(buffer, 0, read.Count);
                }
                while (!read.EndOfMessage);
                if (!FromInterface(message.GetBuffer().AsMemory(0, (int)message.Length))) return;
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            // The interface is gone: its app-server has nobody left to serve.
            _ = DisposeAsync();
        }
    }

    // The output of the app-server is read as bytes, a line at a time, and no line is longer than a message may be.
    private async Task PumpServerAsync()
    {
        var cancellationToken = _closing.Token;
        var buffer = new byte[64 * 1024];
        using var line = new MemoryStream();
        try
        {
            var stream = _server.StandardOutput.BaseStream;
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                var from = 0;
                while (from < read)
                {
                    var end = Array.IndexOf(buffer, (byte)'\n', from, read - from);
                    var until = end < 0 ? read : end;
                    if (line.Length + until - from > _maximumMessageBytes) return;
                    line.Write(buffer, from, until - from);
                    from = until + 1;
                    if (end < 0) break;
                    var length = (int)line.Length;
                    if (length > 0 && line.GetBuffer()[length - 1] == (byte)'\r') length--;
                    if (length > 0)
                    {
                        var bytes = line.GetBuffer().AsSpan(0, length).ToArray();
                        if (FromServer(bytes))
                        {
                            WebSocket? socket;
                            lock (_gate) socket = _interface;
                            // Only this loop writes to the interface: its messages keep their order.
                            if (socket is { State: WebSocketState.Open }) await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    line.SetLength(0);
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            // Without its app-server the interface says by itself that it lost it.
            _ = DisposeAsync();
        }
    }

    // The one writer of the input of the app-server: what the interface and the host send, in the order it was queued.
    private async Task WriteServerAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            var stream = _server.StandardInput.BaseStream;
            await foreach (var line in _toServer.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _queuedBytes, -line.Length);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            _ = DisposeAsync();
        }
    }

    // The end of the app-server is known from the process itself: a process it started can keep its output open.
    private async Task WatchServerAsync()
    {
        try { await _server.WaitForExitAsync(_closing.Token).ConfigureAwait(false); }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception) { }
        _ = DisposeAsync();
    }

    // What Chat asks: taken from the agent as the program of another agent takes it, and answered the same way.
    private async Task PumpCommandsAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            var agent = await _agent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!agent.Linked()) return;
            while (!cancellationToken.IsCancellationRequested)
            {
                // A conversation that is no longer followed stops reporting: Chat says so, and Console goes on.
                lock (_gate)
                {
                    if (_conversation.Broken) return;
                }
                agent.Seen();
                var commands = await agent.PollAsync(cancellationToken).ConfigureAwait(false);
                if (commands.Count == 0) continue;
                using var document = JsonDocument.Parse(commands.ToJsonString());
                foreach (var command in document.RootElement.EnumerateArray())
                {
                    lock (_gate)
                    {
                        var output = new CodexOutput();
                        _conversation.Begin(command, output);
                        CarryOut(output);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException) { }
    }

    /// <summary>Takes a message of the interface: it is read, then queued for the app-server as one line.</summary>
    /// <returns>False when the link has to end.</returns>
    private bool FromInterface(ReadOnlyMemory<byte> frame)
    {
        JsonDocument? document = null;
        try { document = JsonDocument.Parse(frame, Reading); }
        catch (JsonException) { } // not one message: passed on as it is, and no longer followed
        using (document)
        {
            byte[] line;
            // One message is one line for the app-server, however the interface wrote it.
            if (document is not null && frame.Span.IndexOfAny((byte)'\n', (byte)'\r') >= 0)
            {
                using var compact = new MemoryStream();
                using (var writer = new Utf8JsonWriter(compact)) document.RootElement.WriteTo(writer);
                compact.WriteByte((byte)'\n');
                line = compact.ToArray();
            }
            else
            {
                line = new byte[frame.Length + 1];
                frame.CopyTo(line);
                line[^1] = (byte)'\n';
            }
            lock (_gate)
            {
                var output = new CodexOutput();
                if (document is null) _conversation.Break(output);
                else _conversation.FromInterface(document.RootElement, output);
                // Queued before anything it changes is told: nothing the host sends for the new state goes before it.
                var queued = Queue(line);
                CarryOut(output);
                return queued;
            }
        }
    }

    /// <summary>Reads a message of the app-server.</summary>
    /// <returns>Whether the message is passed on to the interface.</returns>
    private bool FromServer(byte[] line)
    {
        JsonDocument? document = null;
        try { document = JsonDocument.Parse(line, Reading); }
        catch (JsonException) { }
        using (document)
        {
            lock (_gate)
            {
                var output = new CodexOutput();
                var forwarded = true;
                if (document is null) _conversation.Break(output);
                else forwarded = _conversation.FromServer(document.RootElement, output);
                CarryOut(output);
                return forwarded;
            }
        }
    }

    // Under the gate: what the host is told keeps the order of the messages it comes from.
    private void CarryOut(CodexOutput output)
    {
        foreach (var request in output.Requests)
        {
            var text = request.ToJsonString();
            var line = new byte[Encoding.UTF8.GetByteCount(text) + 1];
            Encoding.UTF8.GetBytes(text, line);
            line[^1] = (byte)'\n';
            if (!Queue(line)) _ = DisposeAsync();
        }
        var agent = _agent.Task.IsCompletedSuccessfully ? _agent.Task.Result : null;
        if (agent is null) return;
        if (output.Events.Count > 0)
        {
            var events = new JsonArray();
            foreach (var item in output.Events)
            {
                item["seq"] = ++_sequence;
                events.Add(item);
            }
            using var document = JsonDocument.Parse(events.ToJsonString());
            agent.Accept(document.RootElement);
        }
        foreach (var (command, result) in output.Results)
        {
            using var document = JsonDocument.Parse(result.ToJsonString());
            agent.Result(command, document.RootElement);
        }
    }

    // Never waits: an app-server that stopped reading fills the queue, and the link ends.
    private bool Queue(byte[] line)
    {
        if (Interlocked.Add(ref _queuedBytes, line.Length) > 2L * _maximumMessageBytes || !_toServer.Writer.TryWrite(line))
        {
            Interlocked.Add(ref _queuedBytes, -line.Length);
            return false;
        }
        return true;
    }

    /// <summary>Ends the app-server and closes the address. Every caller waits for the same end.</summary>
    public ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_gate) cleanup = _cleanup ??= Task.Run(CleanAsync);
        return new ValueTask(cleanup);
    }

    private async Task CleanAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        _toServer.Writer.TryComplete();
        WebSocket? socket;
        lock (_gate) socket = _interface;
        try { socket?.Abort(); }
        catch (ObjectDisposedException) { }
        try { _listener.Close(); }
        catch (ObjectDisposedException) { }
        // The app-server and what it started for the agent (its commands) are processes of this launch only.
        try { await _server.KillAsync(EndPatience).ConfigureAwait(false); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException or OperationCanceledException) { }
        finally { _server.Dispose(); }
    }
}
