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
/// in that terminal. A hook that asks permission is held while Claude Code shows the same question in Console, so
/// that the host knows something is asked; an answer given in Console ends it.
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
    /// <summary>How long the terminal is given to show what was pasted, and how often it is looked at.</summary>
    internal static readonly TimeSpan EchoPatience = TimeSpan.FromSeconds(3), EchoPace = TimeSpan.FromMilliseconds(100);
    /// <summary>How much of the first line of a message is looked for on the screen.</summary>
    internal const int EchoLength = 16;
    /// <summary>How long a hook that asks permission is held at most, in seconds; Claude Code is given the same time.</summary>
    internal const int QuestionPatience = 3600;
    /// <summary>The most commands listed from the files of the folders.</summary>
    internal const int MaximumCommands = 400;

    private readonly Lock _gate = new();
    private readonly HttpListener _listener;
    private readonly string _token, _folder;
    private readonly string? _settings;
    private readonly ClaudeConversation _conversation = new(static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly CancellationTokenSource _closing = new();
    private readonly TaskCompletionSource<TerminalAgent> _agent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _hooks = new(MaximumConcurrentHooks);
    private long _sequence, _offset, _question;
    private string? _reading;
    private Task? _cleanup;

    private ClaudeLink(HttpListener listener, string url, string token, string folder, string? settings)
    {
        (_listener, Url, _token, _folder, _settings) = (listener, url, token, folder, settings);
        _ = Task.Run(AcceptAsync);
        _ = Task.Run(PumpCommandsAsync);
        _ = Task.Run(FollowAsync);
    }

    /// <inheritdoc />
    public string Url { get; }

    /// <summary>Opens the address the hooks of one launch post to.</summary>
    /// <param name="folder">The folder the agent starts in.</param>
    /// <param name="token">What every hook names itself with.</param>
    /// <param name="settings">The file the hooks are given in, deleted when the link ends; or null.</param>
    /// <returns>The link, or null when no address could be opened.</returns>
    internal static ClaudeLink? Start(string folder, string token, string? settings)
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
            return new ClaudeLink(listener, $"http://127.0.0.1:{port}", token, folder, settings);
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
            _ = Task.Run(async () =>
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
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var credential = request.Headers["Authorization"] is { } header && header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : null;
        if (request.HttpMethod != "POST" || request.Url?.AbsolutePath != "/hook" || !IPAddress.IsLoopback(request.RemoteEndPoint.Address) || credential is null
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
        if (question is not null) _held[question] = held!;
        lock (_gate)
        {
            // What Claude Code recorded before it posted the hook comes first: the message of the user before the
            // answer the hook shows, a result before what follows it.
            var before = new ClaudeOutput();
            Read(before);
            CarryOut(before);
            var output = new ClaudeOutput();
            _conversation.Hook(hook, question, output);
            CarryOut(output);
        }
        if (asks)
        {
            // Claude Code shows the question in Console meanwhile. The request ends when it was answered there, or
            // after a long while; it is then answered without a decision, which leaves the question to Console.
            // or when the user answered it in Chat, which the request is then answered with.
            JsonObject? decision = null;
            try { decision = await held!.Task.WaitAsync(TimeSpan.FromSeconds(QuestionPatience), cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { }
            _held.TryRemove(question!, out _);
            lock (_gate)
            {
                var output = new ClaudeOutput();
                _conversation.Answered(question!, output);
                CarryOut(output);
            }
            if (decision is not null)
            {
                Answer(context, 200, new JsonObject { ["hookSpecificOutput"] = new JsonObject { ["hookEventName"] = "PermissionRequest", ["decision"] = decision } }.ToJsonString());
                return;
            }
        }
        else
        {
            // Whatever comes after a question says it was answered.
            foreach (var (key, waiting) in _held.ToArray())
            {
                if (IsLater(hook) && _held.TryRemove(key, out _)) waiting.TrySetResult(null);
            }
        }
        Answer(context, 200);
    }

    // A hook that only tells of the question, or of the tool it is about, comes with it, not after it.
    private static bool IsLater(JsonElement hook)
        => hook.ValueKind == JsonValueKind.Object && hook.TryGetProperty("hook_event_name", out var name) && name.ValueKind == JsonValueKind.String
            && name.GetString() is not ("Notification" or "PreToolUse" or "PermissionRequest");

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
                foreach (var command in document.RootElement.EnumerateArray()) Begin(agent, command);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException) { }
    }

    private void Begin(TerminalAgent agent, JsonElement command)
    {
        var id = command.TryGetProperty("id", out var named) && named.ValueKind == JsonValueKind.String ? named.GetString() : null;
        var type = command.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
        if (id is null) return;
        string folder;
        lock (_gate) folder = _conversation.Folder ?? _folder;
        if (type == "branch")
        {
            var count = command.TryGetProperty("count", out var asked) && asked.ValueKind == JsonValueKind.Number && asked.TryGetInt32(out var number) ? Math.Clamp(number, 1, TerminalAgent.MaximumRows) : TerminalAgent.MaximumLoadedRows;
            lock (_gate)
            {
                var (lines, cut) = _conversation.Transcript is { } path ? Tail(path) : ([], false);
                var entries = _conversation.Record(lines);
                var rows = new JsonArray();
                foreach (var entry in entries.Skip(Math.Max(0, entries.Count - count)).ToArray())
                {
                    entries.Remove(entry);
                    rows.Add(entry);
                }
                Result(agent, id, new JsonObject { ["status"] = "ok", ["entries"] = rows, ["more"] = cut || entries.Count > 0 });
            }
            return;
        }
        var listed = ClaudeCommands.Read(folder, MaximumCommands);
        if (type == "commands")
        {
            var query = command.TryGetProperty("query", out var typed) && typed.ValueKind == JsonValueKind.String ? typed.GetString() ?? string.Empty : string.Empty;
            var items = new JsonArray();
            foreach (var item in listed.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).OrderBy(item => item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
                items.Add(new JsonObject { ["value"] = item.Name, ["label"] = item.Hint.Length > 0 ? item.Name + " " + item.Hint : item.Name, ["description"] = item.Description });
            Result(agent, id, new JsonObject { ["status"] = "ok", ["items"] = items });
            return;
        }
        ClaudeOutput output;
        lock (_gate)
        {
            output = new ClaudeOutput();
            _conversation.Begin(command, agent.TellsPastes(), listed.Select(static item => item.Name).ToHashSet(StringComparer.Ordinal), output);
            CarryOut(output);
        }
        foreach (var (text, enter) in output.Typed) _ = TypeAsync(agent, text, enter);
    }

    // The paste and the key are two writes, as they are for a user. Enter is pressed only once the terminal shows
    // what was pasted: a screen that takes no text (a question of the program nobody announced) would take Enter
    // for its own answer.
    private async Task TypeAsync(TerminalAgent agent, string text, bool enter)
    {
        var line = text.Split('\r', 2)[0].Trim();
        // Claude Code shows a long paste as a mark instead of its text.
        string[] seen = [line.Length > EchoLength ? line[..EchoLength] : line, "[Pasted text"];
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
        if (typed) return;
        lock (_gate)
        {
            var output = new ClaudeOutput();
            _conversation.NotTyped(reason, output);
            CarryOut(output);
        }
    }

    // The transcript is read as it grows: Claude Code appends whole lines, and says nothing when it does.
    private async Task FollowAsync()
    {
        var cancellationToken = _closing.Token;
        try
        {
            using var timer = new PeriodicTimer(ReadPace);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    var output = new ClaudeOutput();
                    _conversation.Tick(output);
                    Read(output);
                    CarryOut(output);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException) { }
    }

    private void Read(ClaudeOutput output)
    {
        if (_conversation.Transcript is { } path && path == _reading) _conversation.Lines(Fresh(path), output);
    }

    // The whole lines appended since the last look.
    private List<string> Fresh(string path)
    {
        var lines = new List<string>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // A file that became shorter is another file: it is read again from its start.
            if (stream.Length < _offset) _offset = 0;
            if (stream.Length == _offset) return lines;
            stream.Position = _offset;
            var bytes = new byte[(int)Math.Min(MaximumReadBytes, stream.Length - _offset)];
            stream.ReadExactly(bytes);
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < 0)
            {
                // A line longer than what is read at once is passed over.
                if (bytes.Length == MaximumReadBytes) _offset += bytes.Length;
                return lines;
            }
            _offset += end + 1;
            lines.AddRange(Encoding.UTF8.GetString(bytes, 0, end).Split('\n'));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return lines;
    }

    // The last lines of the transcript, for the record, and whether older ones were left out.
    private static (List<string> Lines, bool Cut) Tail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cut = stream.Length > MaximumReadBytes;
            stream.Position = cut ? stream.Length - MaximumReadBytes : 0;
            var bytes = new byte[(int)(stream.Length - stream.Position)];
            stream.ReadExactly(bytes);
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < 0) return ([], cut);
            // What starts in the middle of a line is not a line.
            var start = cut ? Array.IndexOf(bytes, (byte)'\n') + 1 : 0;
            return (start > end ? [] : [.. Encoding.UTF8.GetString(bytes, start, end - start).Split('\n')], cut);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ([], false); }
    }

    private void CarryOut(ClaudeOutput output)
    {
        if (output.Reopened)
        {
            // What the file holds now is the record; what is appended from here on is told as it comes.
            _reading = _conversation.Transcript;
            try { _offset = _reading is not null && File.Exists(_reading) ? new FileInfo(_reading).Length : 0; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { _offset = 0; }
        }
        foreach (var (question, decision) in output.Decisions)
        {
            if (_held.TryRemove(question, out var waiting)) waiting.TrySetResult(decision);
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
        foreach (var (command, result) in output.Results) Result(agent, command, result);
    }

    private static void Result(TerminalAgent agent, string command, JsonObject result)
    {
        using var document = JsonDocument.Parse(result.ToJsonString());
        agent.Result(command, document.RootElement);
    }

    private static void Answer(HttpListenerContext context, int status, string body = "{}")
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes);
            context.Response.Close();
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // Claude Code went away before its answer.
        }
    }

    /// <summary>Closes the address and deletes the file of the hooks. Every caller waits for the same end.</summary>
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
        if (_settings is null) return;
        try { File.Delete(_settings); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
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
                    foreach (var file in Directory.EnumerateFiles(commands, "*.md").Order(StringComparer.Ordinal)) Add(Path.GetFileNameWithoutExtension(file), file, skill: false);
                }
                var skills = Path.Combine(root, "skills");
                if (Directory.Exists(skills))
                {
                    foreach (var skill in Directory.EnumerateDirectories(skills).Order(StringComparer.Ordinal)) Add(Path.GetFileName(skill), Path.Combine(skill, "SKILL.md"), skill: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return found;

        void Add(string name, string file, bool skill)
        {
            if (found.Count >= maximum || !File.Exists(file)) return;
            var fields = Header(file);
            if (skill && fields.GetValueOrDefault("name") is { Length: > 0 } given) name = given;
            if (fields.GetValueOrDefault("user-invocable") == "false" || name.Length == 0 || name.Any(static letter => char.IsWhiteSpace(letter) || char.IsControl(letter)) || !names.Add(name)) return;
            var description = fields.GetValueOrDefault("description") ?? string.Empty;
            found.Add(new ClaudeCommand(name, description.Length > 200 ? description[..200] : description, fields.GetValueOrDefault("argument-hint") ?? string.Empty));
        }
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
