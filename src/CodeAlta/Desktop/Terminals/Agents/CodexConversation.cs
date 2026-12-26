using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What reading one message, or starting one command, makes the relay do.</summary>
internal sealed class CodexOutput
{
    /// <summary>What the conversation became, in the words every agent reports to the host with.</summary>
    public List<JsonObject> Events { get; } = [];
    /// <summary>Requests of the host to the app-server.</summary>
    public List<JsonObject> Requests { get; } = [];
    /// <summary>Answers to commands of the host, by the identifier of the command.</summary>
    public List<(string Command, JsonObject Result)> Results { get; } = [];
    /// <summary>Why the conversation can no longer be followed, when a message showed that; null otherwise.</summary>
    public string? Broken { get; set; }
}

/// <summary>
/// What the host understands of the messages between the interface of Codex and its app-server (the protocol of
/// <c>codex app-server</c>, version 2), and what it asks the app-server itself. It holds no connection: the relay
/// gives it each message and carries out what it answers.
/// <para>
/// The conversation the Console shows is the thread the interface last started, resumed or forked, as its own
/// requests say; the threads the interface opens for itself (a title, a summary) are marked ephemeral by the
/// app-server and are not conversations.
/// </para>
/// <para>
/// When it can no longer be sure of what the interface shows (a message it cannot follow, more pending requests than
/// it keeps), it stops: the conversation is retired and nothing more is sent, while the messages go on being passed.
/// </para>
/// </summary>
internal sealed class CodexConversation
{
    /// <summary>The turns asked of the app-server when the record is read.</summary>
    internal const int LoadedTurns = 30;
    /// <summary>How often, in milliseconds, a message being written is told again.</summary>
    internal const int UpdatePace = 80;
    /// <summary>The most requests, questions or messages being written that are followed at once.</summary>
    internal const int MaximumRemembered = 512;
    /// <summary>The most requests of the host the app-server has not answered yet.</summary>
    internal const int MaximumOwn = 64;
    /// <summary>How long, in milliseconds, an answer to a request of the host is waited for: as long as the host waits for its command.</summary>
    internal static readonly int OwnPatience = (int)TerminalAgent.CommandPatience.TotalMilliseconds;
    /// <summary>The most pages of turns read for one record.</summary>
    internal const int MaximumPages = 8;
    private const int MaximumText = 256 * 1024, MaximumToolText = 16 * 1024, MaximumId = 512;

    private sealed record Asked(string Method, string? Thread, long Number);
    private sealed record Own(string Command, long At, Func<JsonElement, CodexOutput, JsonObject?> Answer);
    private sealed class Writing(long live, bool answer)
    {
        public readonly long Live = live;
        public readonly bool Answer = answer;
        public readonly StringBuilder Text = new();
        public long Told;
    }

    private readonly string _prefix;
    private readonly Func<long> _milliseconds, _elapsed;
    private readonly Dictionary<string, Asked> _asked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _prompts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Own> _own = new(StringComparer.Ordinal);
    // Requests of the host whose answer it no longer waits for: the interface is not told those answers either.
    private readonly HashSet<string> _late = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Writing> _writing = new(StringComparer.Ordinal);
    private string? _thread, _turn, _path, _model;
    private long _epoch, _live, _number, _switches, _switched;
    private bool _open, _busy, _waiting, _recorded, _unusable;

    /// <summary>Whether the conversation can no longer be followed: nothing is read or sent any more.</summary>
    internal bool Broken { get; private set; }

    /// <summary>Creates the reader of one launch.</summary>
    /// <param name="prefix">What starts the identifiers of the requests of the host: the interface uses none that starts so.</param>
    /// <param name="milliseconds">The clock, in milliseconds since 1970.</param>
    /// <param name="elapsed">The clock the host counts the patience for its commands with, in milliseconds.</param>
    internal CodexConversation(string prefix, Func<long> milliseconds, Func<long> elapsed)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        ArgumentNullException.ThrowIfNull(milliseconds);
        ArgumentNullException.ThrowIfNull(elapsed);
        (_prefix, _milliseconds, _elapsed) = (prefix, milliseconds, elapsed);
    }

    private bool Asking => _waiting || _prompts.Values.Any(thread => thread is null || thread == _thread);

    // Whether the interface asked for another conversation and was not answered yet: which one it shows is not known.
    private bool Switching => _asked.Values.Any(asked => asked.Method != "thread/unsubscribe" || (asked.Thread is not null && asked.Thread == _thread));

    /// <summary>Reads a message the interface sends the app-server. It is always passed on.</summary>
    internal void FromInterface(JsonElement message, CodexOutput output)
    {
        if (Broken) return;
        // Whatever the shape of a message, it only costs Chat its conversation.
        try { Interface(message, output); }
        catch (InvalidOperationException) { output.Broken = "shape"; }
        if (output.Broken is not null) Break(output);
    }

    private void Interface(JsonElement message, CodexOutput output)
    {
        // Several messages in one are not followed one by one.
        if (message.ValueKind != JsonValueKind.Object) { output.Broken = "frame"; return; }
        if (!TryKey(message, "id", output, out var id) || id is null) return;
        if (Text(message, "method") is { } method)
        {
            // The host names its requests so: of an answer to such a name it is not known whose it is.
            if (id.StartsWith("s:" + _prefix, StringComparison.Ordinal)) { output.Broken = "reserved_id"; return; }
            // What says which conversation the interface shows. A thread it opens for itself is none.
            if (method is "thread/start" or "thread/fork" && message.TryGetProperty("params", out var own) && own.ValueKind == JsonValueKind.Object && own.TryGetProperty("ephemeral", out var aside) && aside.ValueKind == JsonValueKind.True) return;
            if (method is "thread/start" or "thread/resume" or "thread/fork" or "thread/unsubscribe")
            {
                if (_asked.Count >= MaximumRemembered) { output.Broken = "overflow"; return; }
                _asked[id] = new Asked(method, message.TryGetProperty("params", out var parameters) ? Text(parameters, "threadId") : null, ++_switches);
            }
            return;
        }
        // The user answered, in Console, something the app-server asked.
        if (_prompts.Remove(id)) State(output);
    }

    /// <summary>Reads a message of the app-server.</summary>
    /// <returns>False when the message answers a request of the host: the interface never asked, and is not told.</returns>
    internal bool FromServer(JsonElement message, CodexOutput output)
    {
        var forwarded = true;
        try { forwarded = Server(message, output); }
        catch (InvalidOperationException)
        {
            if (!Broken) output.Broken = "shape";
        }
        if (output.Broken is not null) Break(output);
        return forwarded;
    }

    private bool Server(JsonElement message, CodexOutput output)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            if (!Broken) output.Broken = "frame";
            return true;
        }
        var method = Text(message, "method");
        var known = TryKey(message, "id", Broken ? new CodexOutput() : output, out var id);
        if (id is not null && method is null)
        {
            Expire();
            if (_own.Remove(id, out var own))
            {
                JsonObject? result;
                try { result = own.Answer(message, output); }
                catch (InvalidOperationException) { result = new JsonObject { ["status"] = "uncertain", ["reason"] = "unreadable_answer" }; }
                if (result is not null) output.Results.Add((own.Command, result));
                return false;
            }
            // An answer the host no longer waits for.
            if (_late.Remove(id)) return false;
            if (!Broken && _asked.Remove(id, out var asked) && message.TryGetProperty("result", out var answer)) Answered(asked, answer, output);
            return true;
        }
        if (Broken || !known) return true;
        var parameters = message.TryGetProperty("params", out var given) && given.ValueKind == JsonValueKind.Object ? given : default;
        var thread = Text(parameters, "threadId");
        if (id is not null && method is not null)
        {
            // Something the user has to answer, which the interface shows in Console.
            if (method.Contains("requestApproval", StringComparison.Ordinal) || method.Contains("requestUserInput", StringComparison.Ordinal)
                || method.Contains("elicitation", StringComparison.Ordinal) || method.EndsWith("Approval", StringComparison.Ordinal))
            {
                // A question that is forgotten would let a message be sent behind it.
                if (_prompts.Count >= MaximumRemembered) { output.Broken = "overflow"; return true; }
                _prompts[id] = thread;
                State(output);
            }
            return true;
        }
        if (method == "serverRequest/resolved")
        {
            if (parameters.ValueKind == JsonValueKind.Object && TryKey(parameters, "requestId", output, out var request) && request is not null && _prompts.Remove(request)) State(output);
            return true;
        }
        if (!_open || thread is null || thread != _thread) return true;
        switch (method)
        {
            case "thread/status/changed":
                if (parameters.TryGetProperty("status", out var status)) Status(status);
                State(output);
                break;
            case "thread/settings/updated":
                if (parameters.TryGetProperty("threadSettings", out var settings) && Text(settings, "model") is { } model && model != _model)
                {
                    _model = model;
                    Emit(output, "model", new JsonObject { ["model"] = new JsonObject { ["id"] = model } });
                }
                break;
            case "turn/started":
                _turn = parameters.TryGetProperty("turn", out var started) ? Text(started, "id") : null;
                _busy = true;
                _recorded = true;
                State(output);
                break;
            case "turn/completed":
                if (parameters.TryGetProperty("turn", out var completed) && Text(completed, "id") == _turn) _turn = null;
                Discard(output, static _ => true);
                break;
            case "item/started":
                // The turn that runs, when nothing said which one it is.
                if (_busy) _turn ??= Text(parameters, "turnId");
                if (parameters.TryGetProperty("item", out var begun)) Started(begun, output);
                break;
            case "item/agentMessage/delta":
                if (Text(parameters, "itemId") is { } item && _writing.TryGetValue(item, out var writing) && Text(parameters, "delta") is { } delta)
                {
                    // No more than a row keeps, whatever one piece holds.
                    var room = MaximumText - writing.Text.Length;
                    if (room > 0) writing.Text.Append(delta.AsSpan(0, Math.Min(room, delta.Length)));
                    var now = _milliseconds();
                    // The whole message so far, at most every UpdatePace: one that is lost is repaired by the next.
                    if (now - writing.Told >= UpdatePace)
                    {
                        writing.Told = now;
                        Emit(output, "message_update", new JsonObject { ["live"] = writing.Live, ["role"] = "assistant", ["text"] = writing.Text.ToString() });
                    }
                }
                break;
            case "item/completed":
                if (parameters.TryGetProperty("item", out var ended)) Completed(ended, output);
                break;
            case "thread/closed":
                Close(output, "closed");
                break;
            case "thread/compacted" or "thread/reverted":
                Rewritten(output);
                break;
        }
        return true;
    }

    // What precedes was rewritten: it is another conversation for what was written for the one before, in the same
    // thread. The turn that runs goes on.
    private void Rewritten(CodexOutput output)
    {
        var running = _turn;
        Close(output, "rewritten");
        _turn = running;
        _recorded = true;
        Open(output);
    }

    /// <summary>Stops following the conversation: it is retired, and nothing is sent to it any more.</summary>
    internal void Break(CodexOutput output)
    {
        if (Broken) return;
        Broken = true;
        Close(output, "broken");
        _asked.Clear();
        _prompts.Clear();
    }

    private void Answered(Asked asked, JsonElement answer, CodexOutput output)
    {
        if (asked.Method == "thread/unsubscribe")
        {
            // The interface left the conversation and showed no other one yet.
            if (asked.Thread is not null && asked.Thread == _thread) Close(output, "left");
            return;
        }
        // The interface shows another conversation, and which one is not said.
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("thread", out var thread) || thread.ValueKind != JsonValueKind.Object || Text(thread, "id") is not { } id)
        {
            output.Broken = "shape";
            return;
        }
        if (thread.TryGetProperty("ephemeral", out var ephemeral) && ephemeral.ValueKind == JsonValueKind.True) return;
        // Answered after what was asked later: which of the two the interface shows is not known until it asks again.
        if (asked.Number < _switched)
        {
            Close(output, "unknown");
            _thread = null;
            return;
        }
        _switched = asked.Number;
        var same = _open && id == _thread;
        if (!same)
        {
            Close(output, "replaced");
            _thread = id;
            _turn = null;
            // A thread that was just started has no record yet, and the app-server refuses to read one.
            _recorded = asked.Method != "thread/start";
            _busy = _waiting = _unusable = false;
        }
        else
        {
            // One that was just started can have a record by now. What was being written, and in which turn, is told anew.
            _recorded |= asked.Method != "thread/start";
            _turn = null;
            Discard(output, static _ => true);
        }
        // What the app-server says of the thread now, also of one that is already shown.
        _path = Text(thread, "path") ?? _path;
        _model = Text(answer, "model") ?? Text(thread, "model") ?? _model;
        if (thread.TryGetProperty("status", out var status)) Status(status);
        if (thread.TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array && turns.GetArrayLength() > 0)
        {
            var last = turns[turns.GetArrayLength() - 1];
            if (Text(last, "status") == "inProgress") (_turn, _busy) = (Text(last, "id"), true);
        }
        if (!same)
        {
            Open(output);
            return;
        }
        // The same conversation, read again by the interface: its state is told again and its rows are read again.
        State(output);
        if (_model is not null) Emit(output, "model", new JsonObject { ["model"] = new JsonObject { ["id"] = _model } });
        Emit(output, "lost", []);
    }

    private void Open(CodexOutput output)
    {
        _epoch++;
        _open = true;
        _writing.Clear();
        var opened = new JsonObject { ["sessionId"] = _thread, ["sessionFile"] = _path, ["leafId"] = null, ["busy"] = _busy, ["asking"] = Asking };
        if (_model is not null) opened["model"] = new JsonObject { ["id"] = _model };
        Emit(output, "open", opened);
    }

    private void Close(CodexOutput output, string reason)
    {
        if (!_open) return;
        Emit(output, "closing", new JsonObject { ["reason"] = reason });
        _open = false;
        _turn = null;
        _writing.Clear();
        // What the host asked of the conversation that is left is answered by nobody the host listens to.
        foreach (var (key, own) in _own.ToArray())
        {
            _own.Remove(key);
            _late.Add(key);
            output.Results.Add((own.Command, Refused("stale")));
        }
    }

    private void Status(JsonElement status)
    {
        var type = Text(status, "type");
        _busy = type == "active";
        // A thread the app-server does not hold, or that failed, takes no message.
        _unusable = type is "notLoaded" or "systemError";
        _waiting = _busy && status.TryGetProperty("activeFlags", out var flags) && flags.ValueKind == JsonValueKind.Array && flags.GetArrayLength() > 0;
        if (!_busy) _turn = null;
    }

    private void State(CodexOutput output)
    {
        if (_open) Emit(output, "state", new JsonObject { ["busy"] = _busy, ["asking"] = Asking });
    }

    private void Started(JsonElement item, CodexOutput output)
    {
        if (Text(item, "id") is not { Length: <= MaximumId } id) return;
        switch (Text(item, "type"))
        {
            case "userMessage" or "agentMessage" when !_writing.ContainsKey(id):
                // More than are followed: those that were being written are withdrawn, not left as they are.
                if (_writing.Count >= MaximumRemembered) Discard(output, static _ => true);
                var entry = Entry(item)!;
                var answer = entry["role"]!.GetValue<string>() == "assistant";
                // An answer that starts while another is still being written replaces it: the app-server gave that one up.
                if (answer) Discard(output, static written => written.Answer);
                var writing = _writing[id] = new Writing(++_live, answer);
                writing.Text.Append(entry["text"]!.GetValue<string>());
                Emit(output, "message_start", new JsonObject { ["live"] = writing.Live, ["role"] = entry["role"]!.GetValue<string>(), ["text"] = writing.Text.ToString(), ["timestamp"] = _milliseconds() });
                break;
            case "userMessage" or "agentMessage":
                break;
            default:
                if (Tool(item) is var (name, arguments, _, _)) Emit(output, "tool_start", new JsonObject { ["toolCallId"] = id, ["name"] = name, ["args"] = arguments });
                break;
        }
    }

    // What was being written and was never recorded (an answer cut short by a message that joined the turn) is
    // not in the thread: its row is withdrawn.
    private void Discard(CodexOutput output, Func<Writing, bool> which)
    {
        foreach (var (id, writing) in _writing.ToArray())
        {
            if (!which(writing)) continue;
            _writing.Remove(id);
            Emit(output, "message_discard", new JsonObject { ["live"] = writing.Live });
        }
    }

    private void Completed(JsonElement item, CodexOutput output)
    {
        // Codex says a compaction as an item of the turn that made it: the context before it is replaced.
        if (Text(item, "type") == "contextCompaction")
        {
            Rewritten(output);
            return;
        }
        if (Text(item, "id") is not { } id || Entry(item) is not { } entry) return;
        entry["timestamp"] ??= _milliseconds();
        if (_writing.Remove(id, out var writing)) entry["live"] = writing.Live;
        if (Tool(item) is var (name, _, text, failed)) Emit(output, "tool_end", new JsonObject { ["toolCallId"] = id, ["name"] = name, ["isError"] = failed, ["text"] = text });
        Emit(output, "recorded", new JsonObject { ["leafId"] = id, ["entries"] = new JsonArray(entry) });
    }

    // An item of a thread as a recorded entry of the conversation, or null for what is not shown (reasoning, plans, hooks).
    private static JsonObject? Entry(JsonElement item)
    {
        if (Text(item, "id") is not { } id) return null;
        JsonObject? entry = null;
        switch (Text(item, "type"))
        {
            case "userMessage":
                var said = new StringBuilder();
                if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in content.EnumerateArray())
                    {
                        if (Text(part, "type") == "text") said.Append(Text(part, "text"));
                        else if (Text(part, "type") is "skill" or "mention") said.Append('$').Append(Text(part, "name")).Append(' ');
                    }
                }
                entry = new JsonObject { ["role"] = "user", ["text"] = Clip(said.ToString(), MaximumText) };
                break;
            case "agentMessage":
                entry = new JsonObject { ["role"] = "assistant", ["text"] = Clip(Text(item, "text") ?? string.Empty, MaximumText) };
                break;
            default:
                if (Tool(item) is var (name, arguments, text, failed))
                {
                    entry = new JsonObject { ["role"] = "toolResult", ["toolCallId"] = id, ["toolName"] = name, ["isError"] = failed, ["text"] = Clip(text.Length == 0 ? arguments : arguments + "\n" + text, MaximumToolText) };
                }
                break;
        }
        if (entry is null) return null;
        entry["id"] = id;
        foreach (var time in (ReadOnlySpan<string>)["completedAtMs", "startedAtMs"])
        {
            if (item.TryGetProperty(time, out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var milliseconds)) { entry["timestamp"] = milliseconds; break; }
        }
        return entry;
    }

    // An item that is the work of a tool: its name, what it was given, what came of it, whether it failed.
    private static (string Name, string Arguments, string Text, bool Failed)? Tool(JsonElement item)
    {
        var failed = Text(item, "status") is "failed" or "declined";
        switch (Text(item, "type"))
        {
            case "commandExecution":
                var exit = item.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) ? number : 0;
                return ("shell", Clip(Text(item, "command") ?? string.Empty, MaximumToolText), Clip(Text(item, "aggregatedOutput") ?? string.Empty, MaximumToolText), failed || exit != 0);
            case "fileChange":
                var paths = item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array
                    ? string.Join("\n", changes.EnumerateArray().Select(static change => Text(change, "path")).Where(static path => path is not null)) : string.Empty;
                return ("apply_patch", Clip(paths, MaximumToolText), Text(item, "status") ?? string.Empty, failed);
            case "mcpToolCall":
                var outcome = item.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ? error.GetRawText() : item.TryGetProperty("result", out var result) && result.ValueKind != JsonValueKind.Null ? result.GetRawText() : string.Empty;
                return ((Text(item, "server") ?? "mcp") + "." + (Text(item, "tool") ?? string.Empty), Raw(item, "arguments"), Clip(outcome, MaximumToolText), failed);
            case "dynamicToolCall":
                return (Text(item, "tool") ?? "tool", Raw(item, "arguments"), Raw(item, "contentItems"), failed || item.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False);
            case "webSearch":
                return ("web_search", Clip(Text(item, "query") ?? string.Empty, MaximumToolText), string.Empty, false);
            default:
                return null;
        }
    }

    /// <summary>Starts a command of the host: it is answered at once, or once the app-server answered what it makes the host ask.</summary>
    internal void Begin(JsonElement command, CodexOutput output)
    {
        if (Text(command, "id") is not { } id) return;
        var epoch = command.TryGetProperty("epoch", out var named) && named.ValueKind == JsonValueKind.Number && named.TryGetInt64(out var number) ? number : -1;
        // Everything is about one conversation: the one the host names must be the one the interface shows now.
        if (Broken)
        {
            output.Results.Add((id, Refused("unavailable")));
            return;
        }
        Expire();
        if (output.Broken is not null)
        {
            Break(output);
            output.Results.Add((id, Refused("unavailable")));
            return;
        }
        if (!_open || epoch != _epoch || _thread is not { } thread)
        {
            output.Results.Add((id, Refused("stale")));
            return;
        }
        // The time it was given to the host's queue: the host counts from there, on the same clock.
        var given = command.TryGetProperty("given", out var queued) && queued.ValueKind == JsonValueKind.Number && queued.TryGetInt64(out var since) ? since : _elapsed();
        switch (Text(command, "type"))
        {
            case "branch":
                var count = command.TryGetProperty("count", out var asked) && asked.ValueKind == JsonValueKind.Number && asked.TryGetInt32(out var rows) ? Math.Clamp(rows, 1, 200) : 50;
                if (!_recorded)
                {
                    output.Results.Add((id, new JsonObject { ["status"] = "ok", ["entries"] = new JsonArray(), ["more"] = false }));
                    break;
                }
                Load(output, id, thread, count, null, [], 1, given);
                break;
            case "commands":
                // The app-server lists no command of the interface: there is nothing to offer that the user could not be misled by.
                output.Results.Add((id, new JsonObject { ["status"] = "unavailable" }));
                break;
            case "send":
                var text = Text(command, "text") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumText) output.Results.Add((id, Refused("invalid")));
                else if (Asking) output.Results.Add((id, Refused("asking")));
                else if (Switching) output.Results.Add((id, Refused("changing")));
                else if (_unusable) output.Results.Add((id, Refused("unavailable")));
                // A command of the interface runs in the interface only: sent as a message, the model would read its name.
                else if (IsCommand(text)) output.Results.Add((id, Refused("console_command")));
                else if (_busy && _turn is null) output.Results.Add((id, Refused("working")));
                else Send(output, id, thread, text, _turn, given);
                break;
            default:
                output.Results.Add((id, Refused("unknown_command")));
                break;
        }
    }

    private void Send(CodexOutput output, string id, string thread, string text, string? turn, long at)
    {
        var input = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        // While a turn runs, the message joins it, as Enter does in the interface. Otherwise it starts one.
        var parameters = new JsonObject { ["threadId"] = thread, ["input"] = input };
        if (turn is not null) parameters["expectedTurnId"] = turn;
        // The message is sent once. Whatever the answer, nothing is sent again here: the user decides.
        Ask(output, id, turn is null ? "turn/start" : "turn/steer", parameters, (answer, _) =>
        {
            if (answer.TryGetProperty("error", out var error))
            {
                // A request the app-server says it did not accept was not delivered; of any other error, nobody knows.
                var rejected = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var number) && number == -32600;
                return new JsonObject { ["status"] = rejected ? "failed" : "uncertain", ["reason"] = Clip(Text(error, "message") ?? "error", 300) };
            }
            // Delivered when the app-server names the turn the message is in, as it does for a message it took.
            var named = answer.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                && (turn is null ? result.TryGetProperty("turn", out var started) && Text(started, "id") is not null : Text(result, "turnId") is not null);
            return named ? new JsonObject { ["status"] = "delivered" } : new JsonObject { ["status"] = "uncertain", ["reason"] = "unreadable_answer" };
        }, at);
    }

    // Reads the record a page of turns at a time, the latest first, until it has the rows asked for.
    private void Load(CodexOutput output, string id, string thread, int count, string? cursor, List<JsonObject> newer, int page, long at)
    {
        var parameters = new JsonObject { ["threadId"] = thread, ["limit"] = LoadedTurns, ["itemsView"] = "full" };
        if (cursor is not null) parameters["cursor"] = cursor;
        Ask(output, id, "thread/turns/list", parameters, (answer, then) =>
        {
            if (!answer.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("data", out var turns) || turns.ValueKind != JsonValueKind.Array)
                return new JsonObject { ["status"] = "failed", ["reason"] = "unreadable" };
            // The turns come the latest first; the conversation is told the oldest first.
            var entries = new List<JsonObject>();
            foreach (var turn in turns.EnumerateArray().Reverse())
            {
                if (!turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    // What is being written is shown by its own row until it is recorded.
                    if (Text(item, "id") is { } written && _writing.ContainsKey(written)) continue;
                    if (Entry(item) is { } entry) entries.Add(entry);
                }
            }
            entries.AddRange(newer);
            var next = result.TryGetProperty("nextCursor", out var following) && following.ValueKind == JsonValueKind.String ? following.GetString() : null;
            // Turns can hold nothing that is shown: older ones are read until the rows are there, within a bound.
            if (next is not null && entries.Count < count && page < MaximumPages)
            {
                Load(then, id, thread, count, next, entries, page + 1, at);
                return null;
            }
            var rows = new JsonArray();
            foreach (var entry in entries.Skip(Math.Max(0, entries.Count - count))) rows.Add(entry);
            return new JsonObject { ["status"] = "ok", ["entries"] = rows, ["more"] = next is not null || entries.Count > count };
        }, at);
    }

    // Everything asked for one command is waited for from the time the command was given.
    private void Ask(CodexOutput output, string command, string method, JsonObject parameters, Func<JsonElement, CodexOutput, JsonObject?> answer, long at)
    {
        // An answer that comes late is kept from the interface too: there is room for each before it is asked.
        if (_own.Count >= MaximumOwn || _own.Count + _late.Count >= MaximumRemembered)
        {
            output.Results.Add((command, new JsonObject { ["status"] = "failed", ["reason"] = "busy" }));
            return;
        }
        var id = _prefix + (++_number).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _own["s:" + id] = new Own(command, at, answer);
        output.Requests.Add(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters });
    }

    // A request the app-server did not answer in the time the host waits for its command is no longer waited for:
    // the host said what it knows of it, and a late answer changes nothing.
    private void Expire()
    {
        var now = _elapsed();
        foreach (var (key, own) in _own.ToArray())
        {
            if (now - own.At >= OwnPatience && _own.Remove(key)) _late.Add(key);
        }
    }

    private void Emit(CodexOutput output, string type, JsonObject body)
    {
        body["type"] = type;
        body["epoch"] = _epoch;
        output.Events.Add(body);
    }

    /// <summary>
    /// Whether a message is one command name with what follows it, as the interface reads a line that starts with a
    /// slash. A path (<c>/home/user</c>) has a second slash in its first word and is a message.
    /// </summary>
    internal static bool IsCommand(string text)
    {
        if (text.Length < 2 || text[0] != '/' || !char.IsAsciiLetter(text[1])) return false;
        var end = 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return text.AsSpan(1, end - 1).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_:") < 0;
    }

    private static JsonObject Refused(string reason) => new() { ["status"] = "refused", ["reason"] = reason };

    private static string Clip(string text, int limit) => text.Length > limit ? text[..limit] : text;

    private static string Raw(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? Clip(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText(), MaximumToolText) : string.Empty;

    // The identifier of a request by its value, however it is written: the app-server writes an answer its own way.
    // A number and the text of the same digits are two identifiers.
    // Returns false for an identifier that is too long to be kept, which is then followed by nobody.
    private static bool TryKey(JsonElement holder, string name, CodexOutput output, out string? key)
    {
        key = null;
        if (!holder.TryGetProperty(name, out var id)) return true;
        if (id.ValueKind == JsonValueKind.String) key = "s:" + id.GetString();
        else if (id.ValueKind == JsonValueKind.Number) key = "n:" + (id.TryGetInt64(out var number) ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : id.GetRawText());
        else return true;
        if (key.Length <= MaximumId) return true;
        key = null;
        output.Broken = "identifier";
        return false;
    }

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
