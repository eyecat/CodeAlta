using System.Buffers.Binary;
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
    /// <summary>How long the terminal is given to show what was pasted, and how often it is looked at.</summary>
    internal static readonly TimeSpan EchoPatience = TimeSpan.FromSeconds(3), EchoPace = TimeSpan.FromMilliseconds(100);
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

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AntigravityLink> Links = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private readonly string _token, _folder, _log, _state, _launch;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Route _route;
    private string? _shown, _told, _reading;
    private long _introduced, _transcriptOffset;
    private readonly AntigravityConversation _conversation = new(static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource<TerminalAgent> _agent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _port = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = Timeout.InfiniteTimeSpan };
    private CancellationTokenSource? _streaming;
    private long _sequence, _offset;
    private Task? _cleanup;

    private AntigravityLink(string launch, string folder, string token, string log, string state)
    {
        (_launch, _folder, _token, _log, _state) = (launch, folder, token, log, state);
        Links[launch] = this;
        _ = Task.Run(FollowLogAsync);
        _ = Task.Run(PumpCommandsAsync);
    }

    /// <inheritdoc />
    public string Url => "antigravity:" + _log;

    /// <summary>Prepares the link of one launch: nothing is opened until the program writes its log.</summary>
    /// <param name="folder">The folder the agent starts in.</param>
    /// <param name="token">What the server of the program is told to ask of its callers.</param>
    /// <param name="log">The file the program is told to write its log in, deleted when the link ends.</param>
    /// <param name="state">The file the command of the settings writes the state of the program in, deleted when the link ends.</param>
    /// <param name="launch">What names the launch.</param>
    internal static AntigravityLink Start(string launch, string folder, string token, string log, string state)
    {
        ArgumentException.ThrowIfNullOrEmpty(launch);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrEmpty(token);
        ArgumentException.ThrowIfNullOrEmpty(log);
        ArgumentException.ThrowIfNullOrEmpty(state);
        return new AntigravityLink(launch, folder, token, log, state);
    }

    /// <summary>How the conversation of a launch is read, while its link lives.</summary>
    internal static Route RouteOf(string launch) => Links.TryGetValue(launch, out var link) ? link._route : Route.Undecided;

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

    // The log says where the server listens, once, and each conversation the interface starts to show; the state
    // file says what the program is and, without the server, what its interface shows.
    private async Task FollowLogAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            var agent = await _agent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(LogPace);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var line in Fresh(_log, ref _offset, MaximumLogBytes))
                {
                    if (!_port.Task.IsCompleted && PortLine().Match(line) is { Success: true } port && int.TryParse(port.Groups[1].Value, out var number) && number is > 0 and < 65536) _port.TrySetResult(number);
                    if (ShownLine().Match(line) is { Success: true } conversation) _shown = conversation.Groups[1].Value;
                }
                var told = Told();
                if (_route == Route.Undecided)
                {
                    if (told is not null && _conversation.Version is null)
                    {
                        using var document = JsonDocument.Parse(told);
                        _conversation.Introduced(document.RootElement);
                        _introduced = Environment.TickCount64;
                    }
                    var route = Choose(_conversation.Version, _port.Task.IsCompletedSuccessfully, TimeSpan.FromMilliseconds(Environment.TickCount64 - _introduced));
                    if (route == Route.Undecided || !agent.Linked()) continue;
                    _route = route;
                    // The program runs its interface: Chat can write, also before the first conversation.
                    if (route == Route.Server) Carry(output => _conversation.Shown(null, output));
                    _ready.TrySetResult();
                }
                if (_route == Route.Server && _shown is { } shown) Show(shown);
                if (_route == Route.Documented) Read(told);
                Carry(_conversation.Tick);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
    }

    // What the command of the settings last wrote: the state of the program, as one JSON object. Null when there is none.
    private string? Told()
    {
        try
        {
            var file = new FileInfo(_state);
            if (!file.Exists || file.Length is 0 or > MaximumStateBytes) return _told;
            var text = File.ReadAllText(_state, Encoding.UTF8);
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind == JsonValueKind.Object) _told = text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
        return _told;
    }

    // Without the server: the state says which conversation is shown, and its transcript is the record.
    private void Read(string? told)
    {
        if (told is null) return;
        lock (_gate)
        {
            var output = new AntigravityOutput();
            using (var document = JsonDocument.Parse(told)) _conversation.Told(document.RootElement, output);
            var transcript = _conversation.Transcript;
            if (transcript != _reading)
            {
                (_reading, _transcriptOffset) = (transcript, 0);
                if (transcript is not null)
                {
                    var cut = false;
                    try
                    {
                        // The end of a transcript that is too long to read whole, from the first whole line.
                        var length = new FileInfo(transcript).Length;
                        if (length > MaximumTranscriptBytes) (_transcriptOffset, cut) = (length - MaximumTranscriptBytes, true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                    var lines = Fresh(transcript, ref _transcriptOffset, MaximumTranscriptBytes);
                    _conversation.Lines(cut ? lines.Skip(1) : lines, record: true, cut, output);
                }
            }
            else if (transcript is not null) _conversation.Lines(Fresh(transcript, ref _transcriptOffset, MaximumTranscriptBytes), record: false, cut: false, output);
            CarryOut(output);
        }
    }

    private void Show(string conversation)
    {
        CancellationTokenSource? before;
        var streaming = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        lock (_gate)
        {
            if (_conversation.Conversation == conversation) { streaming.Dispose(); return; }
            (before, _streaming) = (_streaming, streaming);
            var output = new AntigravityOutput();
            _conversation.Shown(conversation, output);
            CarryOut(output);
        }
        before?.Cancel();
        _ = Task.Run(() => StreamAsync(conversation, streaming.Token));
    }

    // The whole lines the program appended to its log since the last look.
    private static List<string> Fresh(string path, ref long offset, int maximum)
    {
        var lines = new List<string>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < offset) offset = 0;
            if (stream.Length == offset) return lines;
            stream.Position = offset;
            var bytes = new byte[(int)Math.Min(maximum, stream.Length - offset)];
            stream.ReadExactly(bytes);
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < 0)
            {
                if (bytes.Length == maximum) offset += bytes.Length;
                return lines;
            }
            offset += end + 1;
            lines.AddRange(Encoding.UTF8.GetString(bytes, 0, end).Split('\n'));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return lines;
    }

    // The state of one conversation, told as it changes for as long as the interface shows it.
    private async Task StreamAsync(string conversation, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5 && !cancellationToken.IsCancellationRequested; attempt++)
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
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) break;
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var header = new byte[5];
                while (true)
                {
                    await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                    var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
                    if (length > MaximumUpdateBytes) return;
                    var message = new byte[(int)length];
                    await stream.ReadExactlyAsync(message, cancellationToken).ConfigureAwait(false);
                    // The last frame says how the stream ended, and holds no update.
                    if ((header[0] & 2) != 0) break;
                    using var document = JsonDocument.Parse(message, new JsonDocumentOptions { MaxDepth = 256 });
                    read = true;
                    Carry(output => _conversation.Update(conversation, document.RootElement, output));
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or EndOfStreamException or InvalidOperationException) { }
            if (read) attempt = 0;
            // A conversation that was just created may not be there yet; one whose stream ended is asked for again.
            try { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        // The server no longer tells this conversation: Chat stops rather than show what may be old, and the
        // program is read from what it tells and writes from then on.
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested || _conversation.Conversation != conversation) return;
            var output = new AntigravityOutput();
            _conversation.Lost(output);
            CarryOut(output);
            _route = Route.Documented;
        }
    }

    private HttpRequestMessage Request(string method, HttpContent content, string type)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port.Task.Result}{Service}{method}") { Content = content };
        request.Headers.TryAddWithoutValidation("x-codeium-csrf-token", _token);
        return request;
    }

    // One call that is answered at once. Null when the server did not answer as expected.
    private async Task<JsonDocument?> CallAsync(string method, JsonObject body, CancellationToken cancellationToken)
    {
        if (!_port.Task.IsCompletedSuccessfully) return null;
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(CallPatience);
            using var request = Request(method, new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString())), "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, patience.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumAnswerBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);
            using var bounded = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, patience.Token).ConfigureAwait(false)) > 0)
            {
                if (bounded.Length + count > MaximumAnswerBytes) return null;
                bounded.Write(buffer, 0, count);
            }
            return JsonDocument.Parse(bounded.GetBuffer().AsMemory(0, (int)bounded.Length), new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException) { return null; }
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
        if (type is "commands" or "send" && _route == Route.Server) listed = await CommandsAsync(cancellationToken).ConfigureAwait(false);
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
        AntigravityOutput output;
        lock (_gate)
        {
            output = new AntigravityOutput();
            _conversation.Begin(command, agent.TellsPastes(), listed.Select(static item => item.Name).ToHashSet(StringComparer.Ordinal), output);
            CarryOut(output);
        }
        foreach (var (text, enter) in output.Typed) _ = TypeAsync(agent, text, enter);
        foreach (var (answered, interaction) in output.Interactions)
        {
            using var done = await CallAsync("HandleCascadeUserInteraction", interaction, cancellationToken).ConfigureAwait(false);
            Carry(result => { if (done is null) _conversation.NotAnswered(answered, result); else _conversation.WasAnswered(answered, result); });
        }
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
        if (conversation is not null)
        {
            using var commands = await CallAsync("GetSlashCommands", new JsonObject { ["cascadeId"] = conversation }, cancellationToken).ConfigureAwait(false);
            if (commands is not null && commands.RootElement.ValueKind == JsonValueKind.Object && commands.RootElement.TryGetProperty("commands", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object) Add(item, Text(info, "name"), Text(item, "description") ?? Text(item, "title"));
                }
            }
        }
        using var skills = await CallAsync("GetAllSkills", new JsonObject { ["workspaceUris"] = new JsonArray(new Uri(_folder).AbsoluteUri) }, cancellationToken).ConfigureAwait(false);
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

    // The paste and the key are two writes, as they are for a user. Enter is pressed only once the terminal shows
    // what was pasted: a screen that takes no text would take Enter for its own answer.
    private async Task TypeAsync(TerminalAgent agent, string text, bool enter)
    {
        var line = text.Split('\r', 2)[0].Trim();
        string[] seen = [line.Length > ClaudeLink.EchoLength ? line[..ClaudeLink.EchoLength] : line, "[Pasted"];
        var before = agent.Shows(seen);
        var typed = agent.Type("\u001b[200~" + text.Replace("\u001b[201~", string.Empty, StringComparison.Ordinal) + "\u001b[201~");
        if (typed && !enter) return;
        var reason = "terminal";
        if (typed)
        {
            typed = false;
            reason = "not_at_prompt";
            try
            {
                for (var waited = TimeSpan.Zero; waited < EchoPatience && !typed; waited += EchoPace)
                {
                    await Task.Delay(EchoPace, _closing.Token).ConfigureAwait(false);
                    typed = agent.Shows(seen) > before;
                }
            }
            catch (OperationCanceledException) { return; }
            if (typed)
            {
                reason = "terminal";
                typed = agent.Type("\r");
            }
        }
        Carry(output => { if (typed) _conversation.Entered(output); else _conversation.NotTyped(reason, output); });
    }

    private void Carry(Action<AntigravityOutput> read)
    {
        lock (_gate)
        {
            var output = new AntigravityOutput();
            read(output);
            CarryOut(output);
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

    /// <summary>Stops listening to the program and deletes its log. Every caller waits for the same end.</summary>
    public ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_gate) cleanup = _cleanup ??= Task.Run(CleanAsync);
        return new ValueTask(cleanup);
    }

    private async Task CleanAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        _http.Dispose();
        Links.TryRemove(new KeyValuePair<string, AntigravityLink>(_launch, this));
        foreach (var file in (ReadOnlySpan<string>)[_log, _state, _state + ".tmp"])
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
