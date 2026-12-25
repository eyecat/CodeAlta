using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>An agent that can be started in a terminal on this machine.</summary>
/// <param name="Id">The identifier of its adapter.</param>
/// <param name="Name">Its name.</param>
/// <param name="Executable">Its program, as found on the path.</param>
/// <param name="Links">Whether it is started with something that reports to the host: without it, it has its Console only.</param>
internal sealed record AvailableAgent(string Id, string Name, string Executable, bool Links);

/// <summary>
/// The agents that run as the program of a terminal. It finds the agents of this machine, starts one in a terminal
/// (the terminal owns the process, as for any program), and listens to those that report to the host on an
/// endpoint of the loopback. It never starts, stops or replaces the process of an agent after its start: a view of
/// the page is a view, whatever it shows.
/// </summary>
internal sealed class DesktopTerminalAgents : IAsyncDisposable
{
    /// <summary>The largest request an agent may send, in bytes.</summary>
    internal const int MaximumRequestBytes = 4 * 1024 * 1024;
    /// <summary>The most bytes of the first request of a program, read before its sender is known.</summary>
    internal const int MaximumHelloBytes = 4 * 1024;
    /// <summary>How long the body of a request may take to arrive.</summary>
    internal static readonly TimeSpan ReadPatience = TimeSpan.FromSeconds(10);
    /// <summary>How many requests of the agents are served at once.</summary>
    internal const int MaximumConcurrentRequests = 256;

    private readonly Lock _gate = new();
    private readonly DesktopTerminals _terminals;
    private readonly IReadOnlyList<TerminalAgentAdapter> _adapters;
    private readonly string? _resources;
    private readonly TimeProvider _time;
    private readonly Func<string, string?> _find;
    private readonly ConcurrentDictionary<string, TerminalAgent> _byTerminal = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TerminalAgent> _byLaunch = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ITerminalAgentRelay> _relays = new(StringComparer.Ordinal);
    // The starts that go on: an application that exits waits for them, and so knows everything they made.
    private readonly List<Task> _starting = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly SemaphoreSlim _requests = new(MaximumConcurrentRequests);
    private HttpListener? _listener;
    private string? _url;
    private Task? _serving;
    private bool _exiting;

    /// <summary>Creates the agents of an application.</summary>
    /// <param name="terminals">The terminals of the application.</param>
    /// <param name="resources">The folder the files the agents are started with are written in, or null.</param>
    internal DesktopTerminalAgents(DesktopTerminals terminals, string? resources)
        : this(terminals, resources, [new PiTerminalAgentAdapter(), new OmpTerminalAgentAdapter(), new CodexTerminalAgentAdapter(), new ClaudeTerminalAgentAdapter(), new AntigravityTerminalAgentAdapter()], TimeProvider.System, FindOnPath)
    {
    }

    /// <summary>Creates the agents of an application from their parts.</summary>
    /// <param name="terminals">The terminals of the application.</param>
    /// <param name="resources">The folder the files the agents are started with are written in, or null.</param>
    /// <param name="adapters">What knows each agent. Another agent is another adapter in this list.</param>
    /// <param name="time">The clock.</param>
    /// <param name="find">Finds a program by its name, or answers null.</param>
    internal DesktopTerminalAgents(DesktopTerminals terminals, string? resources, IReadOnlyList<TerminalAgentAdapter> adapters, TimeProvider time, Func<string, string?> find)
    {
        ArgumentNullException.ThrowIfNull(terminals);
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(find);
        (_terminals, _resources, _adapters, _time, _find) = (terminals, resources, adapters, time, find);
    }

    /// <summary>The address the agents report to, once one was started; null before.</summary>
    internal string? LinkUrl
    {
        get { lock (_gate) return _url; }
    }

    /// <summary>The agents that can be started on this machine. Looking for them reads the path.</summary>
    public IReadOnlyList<AvailableAgent> Available()
    {
        var found = new List<AvailableAgent>();
        foreach (var adapter in _adapters)
        {
            if (adapter.Executables.Select(_find).FirstOrDefault(static path => path is not null) is { } executable) found.Add(new AvailableAgent(adapter.Id, adapter.Name, executable, adapter.Links));
        }
        return found;
    }

    /// <summary>The agent of a terminal, or null when the terminal runs none.</summary>
    public TerminalAgent? Find(string? terminalId)
    {
        if (string.IsNullOrEmpty(terminalId) || !_byTerminal.TryGetValue(terminalId, out var agent)) return null;
        // A terminal that was closed takes its agent with it.
        if (_terminals.Find(terminalId) is not null) return agent;
        Forget(agent);
        return null;
    }

    /// <summary>The identifier of the adapter of the agent a terminal runs, or null.</summary>
    public string? KindOf(string terminalId) => _byTerminal.TryGetValue(terminalId, out var agent) ? agent.Adapter.Id : null;

    /// <summary>Starts an agent as the program of a new terminal.</summary>
    /// <param name="agentId">The identifier of its adapter.</param>
    /// <param name="request">The terminal to create.</param>
    /// <returns>
    /// The terminal with <c>ok</c>; no terminal with <c>unknown_agent</c>, <c>not_installed</c>, or a status of
    /// <see cref="DesktopTerminals.Create(TerminalRequest, TerminalProgram)"/>.
    /// </returns>
    public (string Status, DesktopTerminal? Terminal) Start(string agentId, TerminalRequest request)
    {
        ArgumentNullException.ThrowIfNull(agentId);
        ArgumentNullException.ThrowIfNull(request);
        var starting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_exiting) return ("exiting", null);
            _starting.Add(starting.Task);
        }
        try { return StartKnown(agentId, request); }
        finally
        {
            lock (_gate) _starting.Remove(starting.Task);
            starting.SetResult();
        }
    }

    private (string Status, DesktopTerminal? Terminal) StartKnown(string agentId, TerminalRequest request)
    {
        if (_adapters.FirstOrDefault(candidate => candidate.Id == agentId) is not { } adapter) return ("unknown_agent", null);
        if (adapter.Executables.Select(_find).FirstOrDefault(static path => path is not null) is not { } executable) return ("not_installed", null);
        var launch = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string? url = null, token = null;
        ITerminalAgentRelay? relay = null;
        string? credential = null;
        TerminalAgent? agent = null;
        DesktopTerminal? terminal = null;
        var status = "failed";
        try
        {
            if (adapter.Links)
            {
                var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                // An agent the host carries the link of has its own address; the others report to the endpoint of the host.
                relay = adapter.Relay(new AgentLaunch(executable, request.Folder, launch, null, secret, _resources));
                // Kept from here to the end of what it runs: an application that exits waits for it.
                if (relay is not null) _relays[launch] = relay;
                url = relay is not null ? relay.Url : Listen();
                if (url is not null) token = secret;
            }
            var program = adapter.Launch(new AgentLaunch(executable, request.Folder, launch, url, token, _resources));
            // An adapter that could not give its program the link (its file could not be written) starts an agent that reports nothing.
            credential = program.Environment.GetValueOrDefault(TerminalAgentAdapter.TokenFileVariable);
            var linked = token is not null && (credential is not null || relay is not null);
            (status, terminal) = _terminals.Create(request with { Title = request.Title ?? adapter.Name }, program, created =>
            {
                // Known before the terminal is listed, and before the program can send its first request.
                agent = new TerminalAgent(created, adapter, launch, linked ? token : null, created.Describe().ProcessId, _time);
                _byTerminal[created.Id] = agent;
                _byLaunch[launch] = agent;
                relay?.Bind(agent);
            });
        }
        finally
        {
            // Whatever stopped the start, what was made for it does not stay.
            if (terminal is null || agent is null)
            {
                Discard(credential);
                if (relay is not null) _ = RetireAsync(launch, relay);
            }
        }
        if (terminal is null || agent is null) return (status, null);
        var started = agent;
        _ = terminal.Ended.ContinueWith(_ =>
        {
            started.Ended();
            // What the host ran for the agent ends with it.
            if (relay is not null) _ = RetireAsync(launch, relay);
            // A program that ended before it read its credential leaves none behind.
            Discard(credential);
        }, TaskScheduler.Default);
        // Agents whose terminal was closed are let go here, where the next one starts.
        foreach (var known in _byTerminal.Values)
        {
            if (known != started && _terminals.Find(known.TerminalId) is null) Forget(known);
        }
        return (status, terminal);
    }

    // The relay stays known until what it ran has ended, so that an exit that comes meanwhile waits for it too.
    private async Task RetireAsync(string launch, ITerminalAgentRelay relay)
    {
        try
        {
            await relay.DisposeAsync().ConfigureAwait(false);
            await TerminalAgentAdapter.DiscardAsync(relay.Folder).ConfigureAwait(false);
        }
        finally { _relays.TryRemove(new KeyValuePair<string, ITerminalAgentRelay>(launch, relay)); }
    }

    private static void Discard(string? credential)
    {
        if (credential is null) return;
        try { File.Delete(credential); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private void Forget(TerminalAgent agent)
    {
        _byTerminal.TryRemove(new KeyValuePair<string, TerminalAgent>(agent.TerminalId, agent));
        _byLaunch.TryRemove(new KeyValuePair<string, TerminalAgent>(agent.Launch, agent));
    }

    /// <summary>
    /// Stops listening to the agents, when the application exits. The terminals ended their programs before, so the
    /// files made for them can go too.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        HttpListener? listener;
        Task? serving;
        Task[] starting;
        lock (_gate) (_exiting, starting) = (true, [.. _starting]);
        // None is begun from here on, and those that go on say what they made.
        await Task.WhenAll(starting).ConfigureAwait(false);
        lock (_gate) (listener, serving, _listener) = (_listener, _serving, null);
        await _closing.CancelAsync().ConfigureAwait(false);
        try { listener?.Close(); }
        catch (ObjectDisposedException) { }
        if (serving is not null) await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // No relay is added from here on. Each is waited for to its end, also one whose terminal just ended.
        foreach (var (launch, relay) in _relays.ToArray()) await RetireAsync(launch, relay).ConfigureAwait(false);
        _closing.Dispose();
    }

    // The endpoint is opened with the first agent that needs it: an application that starts no agent listens to nothing.
    private string? Listen()
    {
        lock (_gate)
        {
            if (_url is not null) return _url;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                int port;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((IPEndPoint)probe.LocalEndpoint).Port;
                }
                // Only the loopback: nothing outside this machine reaches the endpoint.
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/agent/");
                try { listener.Start(); }
                catch (HttpListenerException) { listener.Close(); continue; }
                _listener = listener;
                _url = $"http://127.0.0.1:{port}";
                _serving = Task.Run(() => ServeAsync(listener, _closing.Token));
                return _url;
            }
            return null;
        }
    }

    private async Task ServeAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { return; }
            if (!_requests.Wait(0, CancellationToken.None))
            {
                Answer(context, 503, null);
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(context, cancellationToken).ConfigureAwait(false); }
                catch (Exception)
                {
                    // Whatever a program sent, it only loses its own request: nothing it says ends the host or
                    // leaves a request open.
                    try { context.Response.Abort(); }
                    catch (ObjectDisposedException) { }
                }
                finally { _requests.Release(); }
            }, CancellationToken.None);
        }
    }

    /// <summary>Answers one request of an agent. A request that names no launch of this host, or the wrong secret, learns nothing.</summary>
    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (request.HttpMethod != "POST" || !IPAddress.IsLoopback(request.RemoteEndPoint.Address) || request.ContentLength64 < 0
            || request.Headers["x-codealta-launch"] is not { Length: > 0 } launch || !_byLaunch.TryGetValue(launch, out var agent))
        {
            Answer(context, 403, null);
            return;
        }
        var path = request.Url?.AbsolutePath;
        var first = path == "/agent/hello";
        if (request.ContentLength64 > (first ? MaximumHelloBytes : MaximumRequestBytes))
        {
            // Said apart from a refusal: the program sends less, and keeps its secret.
            Answer(context, 413, null);
            return;
        }
        var credential = request.Headers["Authorization"] is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : null;
        if (_terminals.Find(agent.TerminalId) is null)
        {
            // The terminal is gone: the program is told to stop reporting.
            Forget(agent);
            Answer(context, 410, null);
            return;
        }
        // Only the first request is read before its sender is known, and it is short.
        if (!first && !agent.Authorized(credential))
        {
            Answer(context, 401, null);
            return;
        }
        var bytes = new byte[(int)request.ContentLength64];
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            reading.CancelAfter(ReadPatience);
            await request.InputStream.ReadExactlyAsync(bytes, reading.Token).ConfigureAwait(false);
        }
        using var document = JsonDocument.Parse(bytes);
        var body = document.RootElement;
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("launch", out var named) || named.ValueKind != JsonValueKind.String || named.GetString() != launch)
        {
            Answer(context, 403, null);
            return;
        }
        if (first)
        {
            var processId = body.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var number) ? number : -1;
            if (credential is null || agent.Hello(credential, processId) is not { } secret) Answer(context, 403, null);
            else Answer(context, 200, new JsonObject { ["secret"] = secret });
            return;
        }
        switch (path)
        {
            case "/agent/events":
                // The answer is written after the events were applied: an agent that waits for it before it changes
                // conversation finds the old one retired.
                var ack = agent.Accept(body.TryGetProperty("events", out var events) ? events : default);
                Answer(context, 200, new JsonObject { ["ack"] = ack });
                break;
            case "/agent/poll":
                Answer(context, 200, new JsonObject { ["commands"] = await agent.PollAsync(cancellationToken).ConfigureAwait(false) });
                break;
            case "/agent/result":
                if (body.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } command && body.TryGetProperty("result", out var result)) agent.Result(command, result);
                Answer(context, 200, new JsonObject());
                break;
            default:
                Answer(context, 404, null);
                break;
        }
    }

    private static void Answer(HttpListenerContext context, int status, JsonObject? body)
    {
        try
        {
            context.Response.StatusCode = status;
            var bytes = Encoding.UTF8.GetBytes(body?.ToJsonString() ?? "{}");
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes);
            context.Response.Close();
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // The program went away before its answer.
        }
    }

    /// <summary>The full path of a program of the path of this process, or null.</summary>
    internal static string? FindOnPath(string name)
    {
        var extensions = OperatingSystem.IsWindows() ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries) : [string.Empty];
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                try
                {
                    var path = Path.Combine(folder, name + extension);
                    if (File.Exists(path)) return Path.GetFullPath(path);
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
}
