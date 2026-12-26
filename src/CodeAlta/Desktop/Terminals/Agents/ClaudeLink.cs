using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>
/// The link of one launch of Claude Code. Claude Code has nothing that reports from inside its interface, so the
/// host listens to what it documents for that: its hooks, given for this launch with <c>--settings</c>, posted to an
/// address of the loopback that only this launch knows; and its transcript, read as it grows.
/// <para>
/// The program is the program of the terminal, which owns it: the link starts nothing. A message of Chat is pasted
/// in that terminal, while it shows its editor (<see cref="AgentEditor"/>). A hook that asks permission is held while
/// Claude Code shows the same question in Console, so that Chat can answer it; an answer given in Console ends it.
/// </para>
/// </summary>
internal sealed class ClaudeLink : ITerminalAgentRelay
{
    /// <summary>The largest hook that is read, in bytes: a hook carries what a tool answered.</summary>
    internal const int MaximumHookBytes = 16 * 1024 * 1024;
    /// <summary>The most bytes of the transcript read at once.</summary>
    internal const int MaximumReadBytes = 8 * 1024 * 1024;
    /// <summary>How many hooks are served at once.</summary>
    internal const int MaximumConcurrentHooks = 64;
    /// <summary>How often the transcript is looked at.</summary>
    internal static readonly TimeSpan ReadPace = TimeSpan.FromMilliseconds(300);
    /// <summary>How long a hook waits for the transcript to be read before it, when its file does not answer.</summary>
    internal static readonly TimeSpan CatchUpPatience = TimeSpan.FromSeconds(1);
    /// <summary>How long the files that list the commands are read at most before there are none.</summary>
    internal static readonly TimeSpan ListPatience = TimeSpan.FromSeconds(3);
    /// <summary>How long the end of a link waits for what it still does.</summary>
    internal static readonly TimeSpan EndPatience = TimeSpan.FromSeconds(3);
    /// <summary>The prompt of Claude Code. The one of its shell mode has another mark. It shows a hint after a message was queued, and before the first one.</summary>
    internal static readonly AgentPrompt Prompt = new('❯', Free: 2, Fills: true, static text => text.StartsWith("Press up to edit queued messages", StringComparison.Ordinal)
        || (text.StartsWith("Try \"", StringComparison.Ordinal) && text.EndsWith('"')));
    /// <summary>What the hooks post to.</summary>
    internal const string HookPath = "/hook";
    /// <summary>How long a hook that asks permission is held at most, in seconds; Claude Code is given the same time.</summary>
    internal const int QuestionPatience = 3600;
    /// <summary>The most commands listed from the files of the folders.</summary>
    internal const int MaximumCommands = 400;

    private readonly Lock _gate = new();
    private readonly HttpListener _listener;
    private readonly string _token, _folder;
    private readonly string? _private;
    private readonly ClaudeConversation _conversation = new(static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource<TerminalAgent> _agent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _hooks = new(MaximumConcurrentHooks);
    // The hooks that are served: the end of the link waits for them.
    private readonly List<Task> _serving = [];
    // Files are read by one at a time, never under the lock of the conversation: a file that does not answer holds up
    // what reads files, and nothing else.
    private readonly SemaphoreSlim _files = new(1);
    private AppendedFile? _file;
    private long _fileEpoch = -1, _unread = -1;
    private (string Folder, long At, IReadOnlyList<ClaudeCommand> Commands)? _listed;
    private Task<IReadOnlyList<ClaudeCommand>>? _listing;
    private readonly Task[] _workers;
    private Task _typing = Task.CompletedTask, _reading = Task.CompletedTask;
    private long _sequence, _question;
    private Task? _cleanup;

    /// <summary>What a test does where a file is about to be read, in the place of a file that does not answer.</summary>
    internal Action? Reading { get; set; }

    private ClaudeLink(HttpListener listener, string url, string token, string folder, string? @private)
    {
        (_listener, Url, _token, _folder, _private) = (listener, url, token, folder, @private);
        _workers = [Task.Run(AcceptAsync), Task.Run(PumpCommandsAsync), Task.Run(FollowAsync)];
    }

    /// <inheritdoc />
    public string Url { get; }

    /// <inheritdoc />
    public string? Folder => _private;

    /// <summary>Opens the address the hooks of one launch post to.</summary>
    /// <param name="folder">The folder the agent starts in.</param>
    /// <param name="token">What every hook names itself with.</param>
    /// <param name="private">The folder of the launch, or null.</param>
    /// <returns>The link, or null when no address could be opened.</returns>
    internal static ClaudeLink? Start(string folder, string token, string? @private)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentException.ThrowIfNullOrEmpty(token);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            // Only the loopback: nothing outside this machine reaches the address.
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try { listener.Start(); }
            catch (HttpListenerException) { listener.Close(); continue; }
            return new ClaudeLink(listener, $"http://127.0.0.1:{port}{HookPath}", token, folder, @private);
        }
        return null;
    }

    /// <inheritdoc />
    public void Bind(TerminalAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agent.TrySetResult(agent);
    }

    private async Task AcceptAsync()
    {
        var cancellationToken = _closing.Token;
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { return; }
            if (!_hooks.Wait(0, CancellationToken.None))
            {
                Answer(context, 503);
                continue;
            }
            var serving = Task.Run(async () =>
            {
                try { await HandleAsync(context, cancellationToken).ConfigureAwait(false); }
                catch (Exception)
                {
                    // Whatever was posted, only that request is lost.
                    try { context.Response.Abort(); }
                    catch (ObjectDisposedException) { }
                }
                finally { _hooks.Release(); }
            }, CancellationToken.None);
            lock (_gate)
            {
                _serving.RemoveAll(static served => served.IsCompleted);
                _serving.Add(serving);
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var credential = request.Headers["Authorization"] is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : null;
        if (request.HttpMethod != "POST" || request.Url?.AbsolutePath != HookPath || !IPAddress.IsLoopback(request.RemoteEndPoint.Address) || credential is null
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(credential), Encoding.UTF8.GetBytes(_token)))
        {
            Answer(context, 403);
            return;
        }
        if (request.ContentLength64 is < 0 or > MaximumHookBytes)
        {
            // Claude Code goes on without the hook: the transcript still says what happened.
            Answer(context, 413);
            return;
        }
        var bytes = new byte[(int)request.ContentLength64];
        using (var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            reading.CancelAfter(DesktopTerminalAgents.ReadPatience);
            await request.InputStream.ReadExactlyAsync(bytes, reading.Token).ConfigureAwait(false);
        }
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 256 });
        var hook = document.RootElement;
        var asks = hook.ValueKind == JsonValueKind.Object && hook.TryGetProperty("hook_event_name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() == "PermissionRequest";
        var question = asks ? "q" + Interlocked.Increment(ref _question).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        var held = question is null ? null : new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The program can be faster than what starts it: what it says first waits for the agent it is said of.
        await _agent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        // What ends a message on its way ends it now, however long the transcript takes to be read.
        var coming = ClaudeComing.Nothing;
        Carry(output => coming = _conversation.Coming(hook, output));
        // What Claude Code recorded before it posted the hook comes first: the message of the user before the
        // answer the hook shows, a result before what follows it.
        try { await CatchUpAsync(CatchUpPatience, cancellationToken).ConfigureAwait(false); }
        catch (Exception) when (coming != ClaudeComing.Nothing)
        {
            // This hook is lost, and what Chat sends does not wait for it.
            Carry(_ => _conversation.Came(coming));
            throw;
        }
        if (question is not null) _held[question] = held!;
        try
        {
            Carry(output =>
            {
                _conversation.Came(coming);
                _conversation.Hook(hook, question, output);
                // One of a conversation that was left is no question of this one.
                if (question is not null && !_conversation.Asks(question)) output.Settled.Add(question);
            });
        }
        catch (Exception) when (question is not null)
        {
            // It could not be read: its request ends, and Console asks alone.
            _held.TryRemove(question, out _);
            Carry(output => _conversation.Answered(question, output));
            throw;
        }
        if (!asks)
        {
            Answer(context, 200);
            return;
        }
        // Claude Code shows the question in Console meanwhile. The request ends when it is known to be answered there,
        // or after a long while: it is then answered without a decision, which leaves the question to Console. It is
        // answered with a decision when the user took it in Chat.
        JsonObject? decided = null;
        try { decided = await held!.Task.WaitAsync(TimeSpan.FromSeconds(QuestionPatience), cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { }
        // One that came at the last moment is not lost.
        if (!_held.TryRemove(question!, out _) && decided is null && held!.Task.IsCompletedSuccessfully) decided = held.Task.Result;
        if (decided is not { } chosen)
        {
            Carry(output => _conversation.Answered(question!, output));
            Answer(context, 200);
            return;
        }
        // Said first: what Claude Code does with it can be told before this goes on.
        Carry(output => _conversation.Given(question!, true, output));
        if (!Answer(context, 200, new JsonObject { ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PermissionRequest", ["decision"] = chosen } }.ToJsonString()))
            Carry(output => _conversation.Given(question!, false, output));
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
                foreach (var command in document.RootElement.EnumerateArray()) await BeginAsync(agent, command.Clone(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException) { }
    }

    private async Task BeginAsync(TerminalAgent agent, JsonElement command, CancellationToken cancellationToken)
    {
        var id = Text(command, "id");
        var type = Text(command, "type");
        if (id is null) return;
        if (type == "branch")
        {
            var count = command.TryGetProperty("count", out var asked) && asked.ValueKind == JsonValueKind.Number && asked.TryGetInt32(out var number) ? Math.Clamp(number, 1, TerminalAgent.MaximumRows) : TerminalAgent.MaximumLoadedRows;
            // The answer is given whenever the file is read: what else is asked does not wait for it.
            _ = ReadAsync(() => Record(agent, id, count), Timeout.InfiniteTimeSpan, cancellationToken);
            return;
        }
        // A question that is no longer in Console was answered there: what is chosen here would decide nothing.
        if (type == "answer" && agent.Editor(Prompt.Mark) is not null)
        {
            Result(agent, id, new JsonObject { ["status"] = "refused", ["reason"] = "not_asked" });
            return;
        }
        // Only what names a command is looked up.
        IReadOnlyList<ClaudeCommand> listed = type == "commands" || (type == "send" && ClaudeConversation.CommandOf(Text(command, "text") ?? string.Empty) is not null) ? await CommandsAsync(cancellationToken).ConfigureAwait(false) : [];
        if (type == "commands")
        {
            var query = Text(command, "query") ?? string.Empty;
            var items = new JsonArray();
            foreach (var item in listed.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).OrderBy(item => item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
                items.Add(new JsonObject { ["value"] = item.Name, ["label"] = item.Hint.Length > 0 ? item.Name + " " + item.Hint : item.Name, ["description"] = item.Description });
            Result(agent, id, new JsonObject { ["status"] = "ok", ["items"] = items });
            return;
        }
        if (Carry(output => _conversation.Begin(command, agent.TellsPastes(), listed.Select(static item => item.Name).ToHashSet(StringComparer.Ordinal), output)).Typed is { } message)
            _typing = TypeAsync(agent, message, cancellationToken);
    }

    // What the files list, read again when it is older than what someone types in a moment. Folders that do not answer list nothing.
    private async Task<IReadOnlyList<ClaudeCommand>> CommandsAsync(CancellationToken cancellationToken)
    {
        string folder;
        lock (_gate) folder = _conversation.Folder ?? _folder;
        if (_listed is { } known && known.Folder == folder && Environment.TickCount64 - known.At <= 2_000) return known.Commands;
        if (_listing is null || _listing.IsCompleted) _listing = Task.Run(() => ClaudeCommands.Read(folder, MaximumCommands), CancellationToken.None);
        try
        {
            var commands = await _listing.WaitAsync(ListPatience, cancellationToken).ConfigureAwait(false);
            _listed = (folder, Environment.TickCount64, commands);
            return commands;
        }
        catch (TimeoutException) { return []; }
    }

    private async Task TypeAsync(TerminalAgent agent, TypedMessage message, CancellationToken cancellationToken)
    {
        // After Enter, Claude Code says itself that it took the message.
        try
        {
            await TypedMessage.TypeAsync(message, agent, Prompt, (status, reason) => Carry(output =>
            {
                if (_conversation.Sends(message.Command)) _conversation.End(status, reason, output);
            }), null, static () => { }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    // The transcript is read as it grows: Claude Code appends whole lines, and says nothing when it does.
    private async Task FollowAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            var agent = await _agent.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(ReadPace);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                Carry(output =>
                {
                    _conversation.Tick(output);
                    if (_conversation.Asking) _conversation.Looked(agent.Editor(Prompt.Mark) is not null, output);
                });
                await CatchUpAsync(CatchUpPatience, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
    }

    // Reads what the transcript has that was not read. A file that does not answer holds up whoever reads files after it
    // for no longer than this, and nobody who does not.
    private Task CatchUpAsync(TimeSpan patience, CancellationToken cancellationToken) => ReadAsync(CatchUp, patience, cancellationToken);

    // Files are read by one at a time, in a task of its own: whoever asked waits for it as long as it says, not longer.
    private async Task ReadAsync(Action read, TimeSpan patience, CancellationToken cancellationToken)
    {
        var started = Environment.TickCount64;
        try
        {
            if (!await _files.WaitAsync(patience, cancellationToken).ConfigureAwait(false)) return;
            var reading = Task.Run(() =>
            {
                try
                {
                    Reading?.Invoke();
                    read();
                }
                finally { _files.Release(); }
            }, CancellationToken.None);
            lock (_gate) _reading = reading;
            var left = patience == Timeout.InfiniteTimeSpan ? patience : TimeSpan.FromMilliseconds(Math.Max(1, patience.TotalMilliseconds - (Environment.TickCount64 - started)));
            await reading.WaitAsync(left, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
    }

    private void CatchUp()
    {
        try
        {
            long epoch;
            string? path;
            lock (_gate) (epoch, path) = (_conversation.Epoch, _conversation.Transcript);
            if (path is null) return;
            if (_unread == epoch)
            {
                // The record was not there when it was asked for: the host asks again once it is.
                if (AppendedFile.Length(path) is null) return;
                _unread = -1;
                Carry(epoch, _conversation.Reload);
                return;
            }
            // Before the record was read, everything in the file is a part of it.
            if (_file is null || _fileEpoch != epoch) return;
            var read = _file.Fresh();
            if (read.State == AppendedState.Rewritten) Carry(epoch, _conversation.Rewritten);
            else if (read.Lines.Count > 0) Carry(epoch, output => _conversation.Lines(read.Lines, output));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    // The last rows of the transcript, for the host. What is appended is told from exactly there on.
    private void Record(TerminalAgent agent, string command, int count)
    {
        long epoch;
        string? path;
        bool recorded;
        lock (_gate) (epoch, path, recorded) = (_conversation.Epoch, _conversation.Transcript, _conversation.Recorded);
        var file = path is null ? null : new AppendedFile(path, MaximumReadBytes);
        var read = file?.Record() ?? new AppendedLines(AppendedState.Missing, []);
        // A conversation that was just started has no file until its first message. One that goes on has one.
        if (read.State == AppendedState.Unreadable || (read.State == AppendedState.Missing && recorded))
        {
            _unread = epoch;
            Result(agent, command, new JsonObject { ["status"] = "failed", ["reason"] = "unreadable" });
            return;
        }
        lock (_gate)
        {
            // Another conversation asked for its own.
            if (_conversation.Epoch != epoch) { Result(agent, command, new JsonObject { ["status"] = "failed", ["reason"] = "changed" }); return; }
            (_file, _fileEpoch) = (file, epoch);
            var entries = _conversation.Record(read.Lines);
            var rows = new JsonArray();
            foreach (var entry in entries.Skip(Math.Max(0, entries.Count - count)).ToArray())
            {
                entries.Remove(entry);
                rows.Add(entry);
            }
            Result(agent, command, new JsonObject { ["status"] = "ok", ["entries"] = rows, ["more"] = read.Cut || entries.Count > 0 });
        }
    }

    private ClaudeOutput Carry(Action<ClaudeOutput> read)
    {
        lock (_gate)
        {
            var output = new ClaudeOutput();
            read(output);
            CarryOut(output);
            return output;
        }
    }

    // What a file held is told of the conversation it was read for.
    private void Carry(long epoch, Action<ClaudeOutput> read) => Carry(output =>
    {
        if (_conversation.Epoch == epoch) read(output);
    });

    private void CarryOut(ClaudeOutput output)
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
        foreach (var question in output.Settled)
        {
            if (_held.TryRemove(question, out var waiting)) waiting.TrySetResult(null);
        }
        foreach (var (command, result) in output.Results) Result(agent, command, result);
        foreach (var (question, decision) in output.Decisions)
        {
            // The conversation says what comes of it. A request that is gone was answered elsewhere.
            if (!_held.TryRemove(question, out var waiting) || !waiting.TrySetResult(decision)) Carry(gone => _conversation.Answered(question, gone));
        }
    }

    private static void Result(TerminalAgent agent, string command, JsonObject result)
    {
        using var document = JsonDocument.Parse(result.ToJsonString());
        agent.Result(command, document.RootElement);
    }

    private static bool Answer(HttpListenerContext context, int status, string body = "{}")
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes);
            context.Response.Close();
            return true;
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // Claude Code went away before its answer.
            return false;
        }
    }

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Closes the address. Every caller waits for the same end.</summary>
    public ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_gate) cleanup = _cleanup ??= Task.Run(CleanAsync);
        return new ValueTask(cleanup);
    }

    private async Task CleanAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        try { _listener.Close(); }
        catch (ObjectDisposedException) { }
        foreach (var waiting in _held.Values) waiting.TrySetResult(null);
        // No hook is taken from here on. A file that does not answer does not hold up the end of the application.
        await Task.WhenAny(_workers[0], Task.Delay(EndPatience)).ConfigureAwait(false);
        Task[] serving;
        lock (_gate) serving = [.. _serving];
        await Task.WhenAny(Task.WhenAll([.. _workers, .. serving, _typing, _reading]), Task.Delay(EndPatience)).ConfigureAwait(false);
    }
}

/// <summary>A command Claude Code runs when a message names it.</summary>
/// <param name="Name">Its name, without the slash.</param>
/// <param name="Description">What it says it does.</param>
/// <param name="Hint">What it says follows its name.</param>
internal sealed record ClaudeCommand(string Name, string Description, string Hint);

/// <summary>
/// The commands and skills Claude Code documents as files: those of the folder it works in and those of the user.
/// It is a part of what the running program offers: its own commands and those of its plugins are in no file the
/// host reads, and are not listed.
/// </summary>
internal static class ClaudeCommands
{
    /// <summary>The most files of a folder that are looked at.</summary>
    internal const int MaximumFiles = 2000;

    /// <summary>Reads the commands of a folder and of the user, the folder first.</summary>
    internal static IReadOnlyList<ClaudeCommand> Read(string folder, int maximum)
        => Read(folder, Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), maximum);

    /// <summary>Reads the commands of a folder and of a configuration folder of Claude Code, the folder first.</summary>
    internal static IReadOnlyList<ClaudeCommand> Read(string folder, string user, int maximum)
    {
        var found = new List<ClaudeCommand>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in (ReadOnlySpan<string>)[Path.Combine(folder, ".claude"), user])
        {
            try
            {
                var commands = Path.Combine(root, "commands");
                if (Directory.Exists(commands))
                {
                    foreach (var file in Directory.EnumerateFiles(commands, "*.md").Take(MaximumFiles).Order(StringComparer.Ordinal)) Add(Path.GetFileNameWithoutExtension(file), file, skill: false);
                }
                var skills = Path.Combine(root, "skills");
                if (Directory.Exists(skills))
                {
                    foreach (var skill in Directory.EnumerateDirectories(skills).Take(MaximumFiles).Order(StringComparer.Ordinal)) Add(Path.GetFileName(skill), Path.Combine(skill, "SKILL.md"), skill: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return found;

        void Add(string name, string file, bool skill)
        {
            if (found.Count >= maximum || Length(file) is not { } length) return;
            var fields = length == 0 ? [] : Header(file);
            if (skill && fields.GetValueOrDefault("name") is { Length: > 0 } given) name = given;
            if (fields.GetValueOrDefault("user-invocable") == "false" || name.Length == 0 || name.Any(static letter => char.IsWhiteSpace(letter) || char.IsControl(letter)) || !names.Add(name)) return;
            var description = fields.GetValueOrDefault("description") ?? string.Empty;
            found.Add(new ClaudeCommand(name, description.Length > 200 ? description[..200] : description, fields.GetValueOrDefault("argument-hint") ?? string.Empty));
        }
    }

    private static long? Length(string file)
    {
        try { return AppendedFile.Length(file); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    // The fields a file starts with, between two lines of dashes: one per line, a name, a colon, a value.
    private static Dictionary<string, string> Header(string file)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[(int)Math.Min(8 * 1024, stream.Length)];
            stream.ReadExactly(bytes);
            var lines = Encoding.UTF8.GetString(bytes).Split('\n');
            if (lines.Length == 0 || lines[0].Trim() != "---") return fields;
            foreach (var line in lines.Skip(1))
            {
                if (line.Trim() == "---") break;
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0 || char.IsWhiteSpace(line[0])) continue;
                var value = line[(colon + 1)..].Trim();
                if (value.Length >= 2 && value[0] == value[^1] && value[0] is '"' or '\'') value = value[1..^1];
                fields[line[..colon].Trim()] = value;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return fields;
    }
}
