using System.Diagnostics;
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
/// </summary>
internal sealed class CodexRelay : ITerminalAgentRelay
{
    /// <summary>The largest message of the interface that is read, in bytes.</summary>
    internal const int MaximumMessageBytes = 64 * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Lock _writing = new();
    private readonly Process _server;
    private readonly HttpListener _listener;
    private readonly string _token;
    private readonly CodexConversation _conversation;
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource<TerminalAgent> _agent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocket? _interface;
    private bool _taken;
    private long _sequence;
    private int _disposed;

    private CodexRelay(Process server, HttpListener listener, string url, string launch, string token)
    {
        (_server, _listener, Url, _token) = (server, listener, url, token);
        _conversation = new CodexConversation("codealta-" + launch[..Math.Min(8, launch.Length)] + "-", static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _ = Task.Run(AcceptAsync);
        _ = Task.Run(PumpServerAsync);
    }

    /// <inheritdoc />
    public string Url { get; }

    /// <summary>The process of the app-server of this launch.</summary>
    internal int ServerProcessId => _server.Id;

    /// <summary>Starts the app-server of a launch and the address its interface connects to.</summary>
    /// <param name="executable">The program of Codex.</param>
    /// <param name="folder">The folder the agent works in.</param>
    /// <param name="launch">The identifier of the launch.</param>
    /// <param name="token">What the interface names itself with, once.</param>
    /// <returns>The relay, or null when the app-server or the address could not be started.</returns>
    internal static CodexRelay? Start(string executable, string folder, string launch, string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        ArgumentException.ThrowIfNullOrEmpty(launch);
        ArgumentException.ThrowIfNullOrEmpty(token);
        Process? server = null;
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = Directory.Exists(folder) ? folder : Environment.CurrentDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            };
            start.ArgumentList.Add("app-server");
            server = Process.Start(start);
            if (server is null) return null;
            // What the app-server logs is not kept; left unread, it would stop it.
            _ = server.StandardError.BaseStream.CopyToAsync(Stream.Null);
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
                return new CodexRelay(server, listener, $"ws://127.0.0.1:{port}", launch, token);
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            // Codex then starts as in any terminal.
        }
        if (server is not null) End(server);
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
                await DisposeAsync().ConfigureAwait(false);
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
                    if (read.MessageType == WebSocketMessageType.Close) return;
                    if (message.Length + read.Count > MaximumMessageBytes) return;
                    message.Write(buffer, 0, read.Count);
                }
                while (!read.EndOfMessage);
                var line = message.GetBuffer().AsMemory(0, (int)message.Length);
                Read(line, fromInterface: true);
                Write(line.Span);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            // The interface is gone: its app-server has nobody left to serve.
            await DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task PumpServerAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            while (await _server.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0) continue;
                var bytes = Encoding.UTF8.GetBytes(line);
                if (!Read(bytes, fromInterface: false)) continue;
                WebSocket? socket;
                lock (_gate) socket = _interface;
                // Only this loop writes to the interface: its messages keep their order.
                if (socket is { State: WebSocketState.Open }) await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            // Without its app-server the interface says by itself that it lost it.
            await DisposeAsync().ConfigureAwait(false);
        }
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

    /// <returns>Whether the message is passed on.</returns>
    private bool Read(ReadOnlyMemory<byte> line, bool fromInterface)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException) { return true; } // not understood: passed on as it is
        using (document)
        {
            lock (_gate)
            {
                var output = new CodexOutput();
                var forwarded = true;
                if (fromInterface) _conversation.FromInterface(document.RootElement, output);
                else forwarded = _conversation.FromServer(document.RootElement, output);
                CarryOut(output);
                return forwarded;
            }
        }
    }

    // Under the gate: what the host is told keeps the order of the messages it comes from.
    private void CarryOut(CodexOutput output)
    {
        foreach (var request in output.Requests) Write(Encoding.UTF8.GetBytes(request.ToJsonString()));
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

    // One message, one line: the interface and the host both write to the app-server.
    private void Write(ReadOnlySpan<byte> line)
    {
        try
        {
            lock (_writing)
            {
                var stream = _server.StandardInput.BaseStream;
                stream.Write(line);
                stream.WriteByte((byte)'\n');
                stream.Flush();
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _closing.CancelAsync().ConfigureAwait(false);
        WebSocket? socket;
        lock (_gate) socket = _interface;
        try { socket?.Abort(); }
        catch (ObjectDisposedException) { }
        try { _listener.Close(); }
        catch (ObjectDisposedException) { }
        End(_server);
    }

    // The app-server and what it started for the agent (its commands) are processes of this launch only.
    private static void End(Process server)
    {
        try
        {
            if (!server.HasExited) server.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        server.Dispose();
    }
}
