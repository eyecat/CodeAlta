using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>
/// The link of one launch of Antigravity CLI. The interface of <c>agy</c> runs a server in its own process, on the
/// loopback, for the clients of its conversations; started with a credential of the host
/// (<c>ANTIGRAVITY_SERVER_CSRF_TOKEN</c>), it answers the host too. The link reads the state of the conversation the
/// interface shows from that server, and asks it the commands and the answers to questions.
/// <para>
/// That server is not documented: its address and the conversation the interface shows are read from the log of the
/// launch (<c>--log-file</c>), and every name it uses is the one of the versions this was run with. Whatever does
/// not read as expected leaves Chat without a conversation, and the Console as it is.
/// </para>
/// <para>
/// A message of Chat is not sent through that server: it is pasted in the terminal, so that it runs with the
/// model, the mode and the permissions the interface shows.
/// </para>
/// <para>
/// The server is used only by the versions of the program it was run with (<see cref="ServerVersions"/>). The
/// program says its version, with its state, to a command of its settings that the launch gives it
/// (<c>title.command</c>, which the program documents). Any other version, and a server that stops answering, is
/// read from that state and from the transcript the program writes: Chat then shows what is done, not what is
/// being written, lists no command and answers no question.
/// </para>
/// </summary>
internal sealed partial class AntigravityLink : ITerminalAgentRelay
{
    /// <summary>The largest update of the stream that is read, in bytes: the first one holds the whole conversation.</summary>
    internal const int MaximumUpdateBytes = 64 * 1024 * 1024;
    /// <summary>The most bytes of the log read at once, and of an answer to a call.</summary>
    internal const int MaximumLogBytes = 1024 * 1024, MaximumAnswerBytes = 16 * 1024 * 1024;
    /// <summary>How often the log is looked at.</summary>
    internal static readonly TimeSpan LogPace = TimeSpan.FromMilliseconds(250);
    /// <summary>How long a call to the server may take.</summary>
    internal static readonly TimeSpan CallPatience = TimeSpan.FromSeconds(10);
    /// <summary>How often the server is asked whether it still answers.</summary>
    internal static readonly TimeSpan PulsePace = TimeSpan.FromSeconds(5);
    /// <summary>
    /// How many times <see cref="PulsePace"/> a stream may take to begin with its first update, and an update to
    /// arrive once it started. Between two updates a stream is silent for as long as nothing happens.
    /// </summary>
    internal const int PulsesOfPatience = 6;
    /// <summary>How many looks in a row must find no editor before Console is said to wait for an answer.</summary>
    internal const int LooksWithoutEditor = 4;
    /// <summary>How many looks in a row must find no state that can be read before nothing is known of the program, or one of another conversation than its server tells.</summary>
    internal const int LooksWithoutState = 8;
    /// <summary>The prompt of the program. The one of its shell mode has another mark. Its empty editor can name the mode of the program.</summary>
    internal static readonly AgentPrompt Prompt = new('>', Free: 1, Fills: false, static text => ModeHint().IsMatch(text));
    /// <summary>What the address of a link starts with, and the files of the folder of its launch.</summary>
    internal const string Scheme = "antigravity:", LogName = "agy.log", StateName = "agy.state";
    /// <summary>The most commands and skills listed.</summary>
    internal const int MaximumCommands = 400;
    private const string Service = "/exa.language_server_pb.LanguageServerService/";
    /// <summary>The versions of the program whose server this was run with.</summary>
    internal static readonly IReadOnlyList<string> ServerVersions = ["1.6.4"];
    /// <summary>How long the server of a version that has one is waited for before the program is read without it.</summary>
    internal static readonly TimeSpan ServerPatience = TimeSpan.FromSeconds(15);
    /// <summary>The most bytes of the state the program tells, and of a transcript read at once.</summary>
    internal const int MaximumStateBytes = 256 * 1024, MaximumTranscriptBytes = 32 * 1024 * 1024;

    /// <summary>How the conversation of a launch is read.</summary>
    internal enum Route
    {
        /// <summary>Not known yet: the program did not say its version.</summary>
        Undecided,
        /// <summary>From the server of the program.</summary>
        Server,
        /// <summary>From the state the program tells and the transcript it writes.</summary>
        Documented,
    }

    private readonly Lock _gate = new();
    private readonly string _token, _folder, _private;
    private readonly TimeSpan _pulse, _patience;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AntigravityConversation _conversation = new(static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource<TerminalAgent> _agent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Task[] _workers;
    // Both change under the lock with the conversation: what one route read is never told once the other is used.
    private Route _route;
    private CancellationTokenSource? _streaming;
    // Each ends with its stream, which disposes of what cancels it; one that was replaced is still waited for.
    private readonly List<Task> _streams = [];
    private Task _typing = Task.CompletedTask;
    // Of the reader of the files alone.
    private readonly AppendedFile _log;
    private AppendedFile? _transcript;
    private string? _shown, _told;
    private long _introduced, _transcriptEpoch = -1;
    private int _withoutState, _unnamed, _withoutEditor, _elsewhere;
    // When the transcript that is followed was found not to be there yet, in milliseconds since 1970.
    private long? _absent;
    private long _sequence;
    private Task? _cleanup;

    /// <summary>What a test does with an update that was read, before it is told to the conversation.</summary>
    internal Action<JsonElement>? Updating { get; set; }

    private AntigravityLink(string folder, string token, string @private, TimeSpan pulse)
    {
        (_folder, _token, _private, _pulse, _patience) = (folder, token, @private, pulse, pulse * PulsesOfPatience);
        _log = new AppendedFile(Path.Combine(@private, LogName), MaximumLogBytes);
        _workers = [Task.Run(FollowAsync), Task.Run(PumpCommandsAsync)];
    }

    /// <inheritdoc />
    public string Url => Scheme + _private;

    /// <inheritdoc />
    public string? Folder => _private;

    /// <summary>Prepares the link of one launch: nothing is opened until the program writes its log.</summary>
    /// <param name="folder">The folder the agent starts in.</param>
    /// <param name="token">What the server of the program is told to ask of its callers.</param>
    /// <param name="private">The folder of the launch, in which the program writes its log and its state.</param>
    internal static AntigravityLink Start(string folder, string token, string @private) => Start(folder, token, @private, PulsePace);

    /// <summary>Prepares the link of one launch.</summary>
    /// <param name="folder">The folder the agent starts in.</param>
    /// <param name="token">What the server of the program is told to ask of its callers.</param>
    /// <param name="private">The folder of the launch.</param>
    /// <param name="pulse">How often the server is asked whether it answers, and how long it has to.</param>
    internal static AntigravityLink Start(string folder, string token, string @private, TimeSpan pulse)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentException.ThrowIfNullOrEmpty(@private);
        return new AntigravityLink(folder, token, @private, pulse);
    }

    /// <summary>Which way a program is read, from what is known of it.</summary>
    /// <param name="version">The version it said it is, or null while it said none.</param>
    /// <param name="server">Whether its log said where its server listens.</param>
    /// <param name="waited">How long ago it said its version.</param>
    internal static Route Choose(string? version, bool server, TimeSpan waited)
    {
        if (version is null) return Route.Undecided;
        if (!ServerVersions.Contains(version)) return Route.Documented;
        return server ? Route.Server : waited > ServerPatience ? Route.Documented : Route.Undecided;
    }

    /// <summary>
    /// The settings the launch gives the program: the command it tells its state to, which writes it in a file. It
    /// prints nothing, so the program sets no title.
    /// </summary>
    internal static string Settings(string state)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);
        var command = OperatingSystem.IsWindows()
            ? "findstr \"^\" > \"" + state + "\""
            : "cat > '" + state.Replace("'", "'\\''", StringComparison.Ordinal) + ".tmp' && mv -f '" + state.Replace("'", "'\\''", StringComparison.Ordinal) + ".tmp' '" + state.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return new JsonObject { ["title"] = new JsonObject { ["type"] = "command", ["command"] = command } }.ToJsonString();
    }

    /// <inheritdoc />
    public void Bind(TerminalAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agent.TrySetResult(agent);
    }

    [GeneratedRegex(@"Language server listening on random port at (\d{1,5}) for HTTP")]
    private static partial Regex PortLine();

    [GeneratedRegex(@"\] Streaming conversation ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\s*$")]
    private static partial Regex ShownLine();

    [GeneratedRegex(@"\A[A-Z][A-Za-z -]{0,40} mode: .{0,120} \(shift\+tab to cycle\)\z")]
    private static partial Regex ModeHint();

    [GeneratedRegex(@"\A\s*▸ (.+) \(alt\+m to send immediately\)\s*\z")]
    private static partial Regex KeptLine();

    /// <summary>
    /// How many times a screen shows a message among those the program keeps for after the answer it works on: exactly
    /// the message, on the rows right above the rule of its editor. The same words anywhere else are of a conversation.
    /// </summary>
    internal static int Kept(TerminalScreenText screen, string message)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(message);
        // The program says under its editor that it keeps messages. Without that, such a row is of a conversation.
        if (AgentEditor.Read(screen, Prompt.Mark) is not { } editor || !screen.Rows.Skip(screen.CursorRow + 1).Any(static row => row.TrimStart().StartsWith("Press up to edit queued messages", StringComparison.Ordinal))) return 0;
        var count = 0;
        for (var row = screen.CursorRow - editor.Row - 2; row >= 0 && KeptLine().Match(screen.Rows[row]) is { Success: true } kept; row--)
        {
            if (kept.Groups[1].Value == message.Trim()) count++;
        }
        return count;
    }

    // The log says where the server listens, once, and each conversation the interface starts to show; the state
    // file says what the program is and, without the server, what its interface shows.
    private async Task FollowAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            var agent = await _agent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(LogPace);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var log = _log.Fresh();
                if (log.State == AppendedState.Rewritten) log = _log.Record();
                foreach (var line in log.Lines)
                {
                    if (!_port.Task.IsCompleted && PortLine().Match(line) is { Success: true } port && int.TryParse(port.Groups[1].Value, out var number) && number is > 0 and < 65536) _port.TrySetResult(number);
                    if (ShownLine().Match(line) is { Success: true } conversation) _shown = conversation.Groups[1].Value;
                }
                var told = Told();
                Route route;
                lock (_gate) route = _route;
                if (route == Route.Undecided)
                {
                    if (told is not null && _conversation.Version is null)
                    {
                        using var document = JsonDocument.Parse(told);
                        _conversation.Introduced(document.RootElement);
                        _introduced = Environment.TickCount64;
                    }
                    route = Choose(_conversation.Version, _port.Task.IsCompletedSuccessfully, TimeSpan.FromMilliseconds(Environment.TickCount64 - _introduced));
                    if (route == Route.Undecided || !agent.Linked()) continue;
                    Carry(output =>
                    {
                        _route = route;
                        _conversation.Limited = route == Route.Documented;
                        // The program runs its interface: Chat can write, also before the first conversation.
                        if (route == Route.Server) _conversation.Shown(null, output);
                    });
                    _ready.TrySetResult();
                }
                if (route == Route.Server && _shown is { } shown) Show(shown);
                // What contradicts the conversation that is open stops what is sent to it at once; it is left later.
                Carry(output =>
                {
                    var unnamed = _withoutState > 0 || Told(told, _conversation.IsNameless);
                    _unnamed = unnamed ? _unnamed + 1 : 0;
                    _conversation.Doubted(unnamed || (route == Route.Server && Elsewhere(told)), output);
                });
                if (route == Route.Server && Astray(told)) (route, _) = (Route.Documented, LeaveServer(CancellationToken.None));
                if (route == Route.Documented) Read(agent, told);
                Carry(_conversation.Tick);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
    }

    // Whether the conversation the server is asked for is no longer known to be the one the interface shows: the
    // program says that it shows another one, or does not say which, for longer than one change takes to be in its log
    // and its state. The log says nothing while nothing changes, so that it can be read is no sign of life.
    private bool Astray(string? told)
    {
        if (IsUnnamed(told)) return true;
        lock (_gate) _elsewhere = Elsewhere(told) ? _elsewhere + 1 : 0;
        return _elsewhere >= LooksWithoutState;
    }

    // Whether the program did not say for a while which conversation it shows.
    private bool IsUnnamed([NotNullWhen(false)] string? told) => told is null || _unnamed >= LooksWithoutState;

    private bool Elsewhere(string? told) => Told(told, _conversation.IsElsewhere);

    private static bool Told(string? told, Func<JsonElement, bool> says)
    {
        if (told is null) return false;
        using var document = JsonDocument.Parse(told);
        return says(document.RootElement);
    }

    // What the command of the settings last wrote: the state of the program, as one JSON object. Null when there is
    // none that can be read, also when there was one: what it said is then no longer known to be so. One look can find
    // the file while it is written.
    private string? Told()
    {
        try
        {
            var path = Path.Combine(_private, StateName);
            if (AppendedFile.Length(path) is > 0 and <= MaximumStateBytes)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[(int)Math.Min(stream.Length, MaximumStateBytes)];
                stream.ReadExactly(bytes);
                using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
                if (AntigravityConversation.IsState(document.RootElement))
                {
                    _withoutState = 0;
                    return _told = document.RootElement.GetRawText();
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        if (++_withoutState >= LooksWithoutState) _told = null;
        return _told;
    }

    // Without the server: the state says which conversation is shown, and its transcript is the record.
    private void Read(TerminalAgent agent, string? told)
    {
        if (IsUnnamed(told))
        {
            Carry(_conversation.Lost);
            return;
        }
        // A question the state does not tell of stands where the editor was.
        _withoutEditor = agent.Editor(Prompt.Mark) is null ? _withoutEditor + 1 : 0;
        long epoch = 0;
        string? path = null;
        Carry(output =>
        {
            using (var document = JsonDocument.Parse(told)) _conversation.Told(document.RootElement, output);
            _conversation.Covered(_withoutEditor >= LooksWithoutEditor, output);
            (epoch, path) = (_conversation.Epoch, _conversation.Transcript);
        });
        if (path is null) return;
        if (_transcript is not null && _transcriptEpoch == epoch)
        {
            var fresh = _transcript.Fresh();
            // One that is there only now and began before is the record of a conversation that goes on, not of a new one.
            if (fresh.State == AppendedState.Rewritten || (fresh.Lines.Count > 0 && _absent is { } absent && AntigravityConversation.BeginBefore(fresh.Lines, absent))) Carry(_conversation.Reopen);
            else if (fresh.Lines.Count > 0)
            {
                _absent = null;
                Carry(output => _conversation.Lines(fresh.Lines, record: false, cut: false, output));
            }
            return;
        }
        var file = new AppendedFile(path, MaximumTranscriptBytes);
        var record = file.Record();
        // The record is not known until its file can be read: the host waits for it. A conversation the program just
        // started has no file until its first message: nothing was said in it. One that held something has lost its file.
        bool held;
        lock (_gate) held = _conversation.HasRecord;
        if (record.State == AppendedState.Unreadable || (held && !AntigravityConversation.IsRecord(record.Lines))) return;
        (_transcript, _transcriptEpoch, _absent) = (file, epoch, record.State == AppendedState.Missing ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : null);
        Carry(output => _conversation.Lines(record.Lines, record: true, record.Cut, output));
    }

    private void Show(string conversation)
    {
        lock (_gate)
        {
            if (_route != Route.Server || _conversation.Conversation == conversation) return;
            _streaming?.Cancel();
            var streaming = _streaming = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            Carry(output => _conversation.Shown(conversation, output));
            _streams.RemoveAll(static stream => stream.IsCompleted);
            _streams.Add(Task.Run(async () =>
            {
                try { await StreamAsync(conversation, streaming.Token).ConfigureAwait(false); }
                finally
                {
                    lock (_gate)
                    {
                        if (_streaming == streaming) _streaming = null;
                        streaming.Dispose();
                    }
                }
            }));
        }
    }

    // The server no longer tells what the interface shows: Chat stops rather than show what may be old, and the
    // program is read from what it tells and writes from then on. False when it was left already.
    private bool LeaveServer(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!CarryStream(cancellationToken, output =>
            {
                _conversation.Lost(output);
                _conversation.Limited = true;
                _route = Route.Documented;
            })) return false;
            _streaming?.Cancel();
            return true;
        }
    }

    // Reads the stream of one conversation while it is the one shown, whatever it is replaced by.
    private bool CarryStream(CancellationToken cancellationToken, Action<AntigravityOutput> read)
    {
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested || _route != Route.Server) return false;
            Carry(read);
            return true;
        }
    }

    // The state of one conversation, told as it changes for as long as the interface shows it. A stream says nothing
    // while nothing happens, so the server is asked beside it whether it still answers.
    private async Task StreamAsync(string conversation, CancellationToken cancellationToken)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pulse = PulseAsync(stalled);
        var opened = false;
        try
        {
            var over = false;
            for (var attempt = 0; attempt < 5 && !over; attempt++)
            {
                var read = false;
                try
                {
                    var body = Encoding.UTF8.GetBytes(new JsonObject { ["conversationId"] = conversation }.ToJsonString());
                    var framed = new byte[5 + body.Length];
                    BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(1), (uint)body.Length);
                    body.CopyTo(framed, 5);
                    using var request = Request("StreamAgentStateUpdates", new ByteArrayContent(framed), "application/connect+json");
                    request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
                    // The answer and its first update come at once: a server that holds them back tells nothing.
                    using var beginning = CancellationTokenSource.CreateLinkedTokenSource(stalled.Token);
                    beginning.CancelAfter(_patience);
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, beginning.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) break;
                    await using var stream = await response.Content.ReadAsStreamAsync(beginning.Token).ConfigureAwait(false);
                    var header = new byte[5];
                    while (true)
                    {
                        // Only the first byte of an update that follows can be long in coming.
                        await stream.ReadExactlyAsync(header.AsMemory(0, 1), read ? stalled.Token : beginning.Token).ConfigureAwait(false);
                        using var patience = CancellationTokenSource.CreateLinkedTokenSource(stalled.Token);
                        patience.CancelAfter(_patience);
                        await stream.ReadExactlyAsync(header.AsMemory(1), patience.Token).ConfigureAwait(false);
                        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
                        // An update that is not read leaves the conversation as it was: this route is of no use any more.
                        if (length > MaximumUpdateBytes) { over = true; break; }
                        var message = new byte[(int)length];
                        await stream.ReadExactlyAsync(message, patience.Token).ConfigureAwait(false);
                        // The last frame says how the stream ended, and holds no update.
                        if ((header[0] & 2) != 0) break;
                        using var document = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = 256 });
                        Updating?.Invoke(document.RootElement);
                        // The first update is the conversation as it is now. After another stream, what changed in between was told to nobody.
                        if (!read && opened && !CarryStream(cancellationToken, _conversation.Reopen)) return;
                        (read, opened) = (true, true);
                        if (!CarryStream(cancellationToken, output => _conversation.Update(conversation, document.RootElement, output))) return;
                    }
                }
                catch (OperationCanceledException) when (stalled.IsCancellationRequested) { break; }
                catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException) { }
                if (over) break;
                // What was told may be old from here on, until another stream tells it again.
                if (read && !CarryStream(cancellationToken, _conversation.Lost)) return;
                if (read) attempt = 0;
                // A conversation that was just created may not be there yet; one whose stream ended is asked for again.
                try { await Task.Delay(TimeSpan.FromSeconds(1), stalled.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            LeaveServer(cancellationToken);
        }
        finally
        {
            await stalled.CancelAsync().ConfigureAwait(false);
            await pulse.ConfigureAwait(false);
        }
    }

    // Ends a stream whose server does not answer as it does when it works, twice in a row.
    private async Task PulseAsync(CancellationTokenSource stalled)
    {
        try
        {
            for (var missed = 0; missed < 2;)
            {
                await Task.Delay(_pulse, stalled.Token).ConfigureAwait(false);
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(stalled.Token);
                patience.CancelAfter(_pulse);
                try
                {
                    using var answer = (await CallAsync("Heartbeat", [], patience.Token).ConfigureAwait(false)).Answer;
                    missed = answer?.RootElement.ValueKind == JsonValueKind.Object ? 0 : missed + 1;
                }
                catch (OperationCanceledException) when (!stalled.IsCancellationRequested) { missed++; }
            }
            await stalled.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or HttpRequestException) { }
    }

    private HttpRequestMessage Request(string method, HttpContent content, string type)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port.Task.Result}{Service}{method}") { Content = content };
        request.Headers.TryAddWithoutValidation("x-codeium-csrf-token", _token);
        return request;
    }

    // One call that is answered at once: what it answered, or null when it did not as expected. A call the server turned
    // down, or that did not reach it, did nothing; of any other nobody knows.
    private async Task<(JsonDocument? Answer, bool Refused)> CallAsync(string method, JsonObject body, CancellationToken cancellationToken)
    {
        if (!_port.Task.IsCompletedSuccessfully) return (null, true);
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(CallPatience);
            using var request = Request(method, new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString())), "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, patience.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (null, (int)response.StatusCode is >= 400 and < 500);
            if (response.Content.Headers.ContentLength > MaximumAnswerBytes) return (null, false);
            await using var stream = await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);
            using var bounded = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, patience.Token).ConfigureAwait(false)) > 0)
            {
                if (bounded.Length + count > MaximumAnswerBytes) return (null, false);
                bounded.Write(buffer, 0, count);
            }
            return (JsonDocument.Parse(bounded.GetBuffer().AsMemory(0, (int)bounded.Length), new JsonDocumentOptions { MaxDepth = 256 }), false);
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConnectionError) { return (null, true); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException) { return (null, false); }
    }

    // What Chat asks: taken from the agent as the program of another agent takes it, and answered the same way.
    private async Task PumpCommandsAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            var agent = await _agent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                agent.Seen();
                var commands = await agent.PollAsync(cancellationToken).ConfigureAwait(false);
                if (commands.Count == 0) continue;
                using var document = JsonDocument.Parse(commands.ToJsonString());
                foreach (var command in document.RootElement.EnumerateArray()) await BeginAsync(agent, command.Clone(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException) { }
    }

    private async Task BeginAsync(TerminalAgent agent, JsonElement command, CancellationToken cancellationToken)
    {
        var id = command.TryGetProperty("id", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
        var type = command.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
        if (id is null) return;
        IReadOnlyList<(string Name, string Description)> listed = [];
        // Without the server nothing lists the commands: Chat offers none, and one that is typed is put in Console.
        bool served;
        lock (_gate) served = _route == Route.Server;
        if (served && (type == "commands" || (type == "send" && ClaudeConversation.CommandOf(Text(command, "text") ?? string.Empty) is not null))) listed = await CommandsAsync(cancellationToken).ConfigureAwait(false);
        if (type == "commands")
        {
            var query = command.TryGetProperty("query", out var typed) && typed.ValueKind == JsonValueKind.String ? typed.GetString() ?? string.Empty : string.Empty;
            var items = new JsonArray();
            foreach (var item in listed.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).OrderBy(item => item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
                items.Add(new JsonObject { ["value"] = item.Name, ["label"] = item.Name, ["description"] = item.Description });
            using var result = JsonDocument.Parse(new JsonObject { ["status"] = "ok", ["items"] = items }.ToJsonString());
            agent.Result(id, result.RootElement);
            return;
        }
        var begun = Carry(output => _conversation.Begin(command, agent.TellsPastes(), listed.Select(static item => item.Name).ToHashSet(StringComparer.Ordinal), output));
        if (begun.Typed is { } message) _typing = TypeAsync(agent, message, cancellationToken);
        foreach (var (answered, interaction) in begun.Interactions)
        {
            // It is asked again right before it leaves: a call that answers names the step, not the question.
            bool asked;
            lock (_gate) asked = _conversation.Answers(answered);
            var (done, refused) = asked ? await CallAsync("HandleCascadeUserInteraction", interaction, cancellationToken).ConfigureAwait(false) : (null, true);
            // The server says nothing but an empty object when it took one. The step then says what came of it.
            using (done) Carry(output => _conversation.Answered(answered, done is { RootElement: { ValueKind: JsonValueKind.Object } said } && !said.EnumerateObject().Any() ? "taken" : refused ? "refused" : "uncertain", output));
        }
    }

    private async Task TypeAsync(TerminalAgent agent, TypedMessage message, CancellationToken cancellationToken)
    {
        void Tell(Action<AntigravityOutput> tell) => Carry(output =>
        {
            if (_conversation.Sends(message.Command)) tell(output);
        });
        try
        {
            await TypedMessage.TypeAsync(message, agent, Prompt, (status, reason) => Tell(output => _conversation.End(status, reason, output)), Kept, () => Tell(_conversation.Queued), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    // The commands the server lists for the conversation, and the skills of the folder: what a message can name.
    private async Task<IReadOnlyList<(string Name, string Description)>> CommandsAsync(CancellationToken cancellationToken)
    {
        var found = new List<(string, string)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? conversation;
        lock (_gate) conversation = _conversation.Conversation;
        void Add(JsonElement item, string? name, string? description)
        {
            if (found.Count < MaximumCommands && name is { Length: > 0 and <= 200 } && !name.Any(static letter => char.IsWhiteSpace(letter) || char.IsControl(letter)) && names.Add(name))
                found.Add((name, description is null ? string.Empty : description.Length > 200 ? description[..200] : description));
        }
        // Both at once: the user waits for the list.
        var given = CallAsync("GetAllSkills", new JsonObject { ["workspaceUris"] = new JsonArray(new Uri(_folder).AbsoluteUri) }, cancellationToken);
        if (conversation is not null)
        {
            using var commands = (await CallAsync("GetSlashCommands", new JsonObject { ["cascadeId"] = conversation }, cancellationToken).ConfigureAwait(false)).Answer;
            if (commands is not null && commands.RootElement.ValueKind == JsonValueKind.Object && commands.RootElement.TryGetProperty("commands", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object) Add(item, Text(info, "name"), Text(item, "description") ?? Text(item, "title"));
                }
            }
        }
        using var skills = (await given.ConfigureAwait(false)).Answer;
        if (skills is not null && skills.RootElement.ValueKind == JsonValueKind.Object && skills.RootElement.TryGetProperty("skills", out var all) && all.ValueKind == JsonValueKind.Array)
        {
            foreach (var skill in all.EnumerateArray())
            {
                // The skills the program brings are for the agent to read by itself; those of the folder and of the user are the ones a message names.
                if (skill.ValueKind == JsonValueKind.Object && !(skill.TryGetProperty("isBuiltin", out var builtin) && builtin.ValueKind == JsonValueKind.True)) Add(skill, Text(skill, "name"), Text(skill, "description"));
            }
        }
        return found;
    }

    private AntigravityOutput Carry(Action<AntigravityOutput> read)
    {
        lock (_gate)
        {
            var output = new AntigravityOutput();
            read(output);
            CarryOut(output);
            return output;
        }
    }

    private void CarryOut(AntigravityOutput output)
    {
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

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Stops listening to the program. Every caller waits for the same end.</summary>
    public ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_gate) cleanup = _cleanup ??= Task.Run(CleanAsync);
        return new ValueTask(cleanup);
    }

    private async Task CleanAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        // The files that do not answer do not hold up the end of the application.
        Task[] streams;
        lock (_gate) streams = [.. _streams];
        await Task.WhenAny(Task.WhenAll([.. _workers, _typing, .. streams]), Task.Delay(ClaudeLink.EndPatience)).ConfigureAwait(false);
        _http.Dispose();
    }
}
