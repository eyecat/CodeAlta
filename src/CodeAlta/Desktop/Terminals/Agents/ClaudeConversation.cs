using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What reading one hook, some lines of the transcript, or starting one command makes the link do.</summary>
internal sealed class ClaudeOutput
{
    /// <summary>What the conversation became, in the words every agent reports to the host with.</summary>
    public List<JsonObject> Events { get; } = [];
    /// <summary>Answers to commands of the host, by the identifier of the command.</summary>
    public List<(string Command, JsonObject Result)> Results { get; } = [];
    /// <summary>The decisions of questions the link holds, by the name of the question: what the hook is answered.</summary>
    public List<(string Question, JsonObject Decision)> Decisions { get; } = [];
    /// <summary>What is typed in the terminal: a text, pasted, and whether Enter follows it.</summary>
    public List<(string Text, bool Enter)> Typed { get; } = [];
    /// <summary>Whether the transcript is to be read from its start: another conversation was opened.</summary>
    public bool Reopened { get; set; }
}

/// <summary>
/// What the host understands of a running Claude Code: the hooks it posts (its own interface, given for one launch
/// with <c>--settings</c>) and the lines it appends to its transcript. It holds no connection and reads no file: the
/// link gives it each hook and each new line, and carries out what it answers.
/// <para>
/// The hooks say what happens now (a prompt was taken, a tool runs, the answer grows by lines, something is asked);
/// the transcript is the record. A row shown while it is written is replaced by its recorded line by its place in
/// the conversation, never by its text.
/// </para>
/// <para>
/// A message of Chat is pasted in the terminal and Enter is pressed, as the user would. It counts as delivered when
/// Claude Code says it took that prompt (<c>UserPromptSubmit</c>), and as uncertain when it does not say so in time.
/// </para>
/// </summary>
internal sealed class ClaudeConversation
{
    /// <summary>How long, in milliseconds, Claude Code is given to say it took a pasted message.</summary>
    internal const int SubmitPatience = 8_000;
    /// <summary>The most messages being written, or tool calls, that are followed at once.</summary>
    internal const int MaximumRemembered = 512;
    private const int MaximumText = 256 * 1024, MaximumToolText = 16 * 1024;

    private sealed class Writing(long live)
    {
        public readonly long Live = live;
        public readonly StringBuilder Text = new();
        public bool Final;
    }

    private readonly Func<long> _milliseconds;
    private readonly Dictionary<string, Writing> _writing = new(StringComparer.Ordinal);
    private readonly List<Writing> _unrecorded = [];
    private readonly Dictionary<string, (string Name, string Arguments)> _tools = new(StringComparer.Ordinal);
    // The questions that are open, the oldest first, each with what it asks when Chat can answer it.
    private readonly List<(string Id, JsonObject? Shown, string? Input)> _questions = [];
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private string? _session, _path, _model;
    private long _epoch, _live;
    private int _outstanding;
    private bool _open;
    private (string Command, string Text, long At, bool Busy)? _sending;

    /// <summary>Creates the reader of one launch.</summary>
    /// <param name="milliseconds">The clock, in milliseconds since 1970.</param>
    internal ClaudeConversation(Func<long> milliseconds)
    {
        ArgumentNullException.ThrowIfNull(milliseconds);
        _milliseconds = milliseconds;
    }

    /// <summary>The transcript of the conversation that is open, or null.</summary>
    internal string? Transcript => _open ? _path : null;

    /// <summary>The folder Claude Code said it works in, once it said so.</summary>
    internal string? Folder { get; private set; }

    private bool Busy => _outstanding > 0;

    /// <summary>Reads one hook of Claude Code.</summary>
    /// <param name="hook">What it posted.</param>
    /// <param name="question">What names the request, when the hook is one the link holds until it is answered.</param>
    /// <param name="output">What the link then does.</param>
    internal void Hook(JsonElement hook, string? question, ClaudeOutput output)
    {
        if (hook.ValueKind != JsonValueKind.Object || Text(hook, "hook_event_name") is not { } name) return;
        // What a sub-agent does is its own conversation: the rows are those of the main one.
        if (Text(hook, "agent_id") is { Length: > 0 }) return;
        var session = Text(hook, "session_id");
        if (name == "SessionStart" || (session is not null && session != _session && name != "SessionEnd"))
        {
            // Another conversation, or the same one rewritten (compacted, resumed): what was shown belongs to the one before.
            Close(output, name == "SessionStart" ? Text(hook, "source") ?? "start" : "changed");
            (_session, _path) = (session, Text(hook, "transcript_path"));
            Folder = Text(hook, "cwd") ?? Folder;
            _model = Text(hook, "model") ?? _model;
            _epoch++;
            _open = _session is not null;
            if (!_open) return;
            var opened = new JsonObject { ["sessionId"] = _session, ["sessionFile"] = _path, ["leafId"] = null, ["busy"] = false, ["asking"] = false };
            if (_model is not null) opened["model"] = new JsonObject { ["id"] = _model };
            Emit(output, "open", opened);
            output.Reopened = true;
            if (name == "SessionStart") return;
        }
        if (!_open) return;
        if (Text(hook, "model") is { } model && model != _model)
        {
            _model = model;
            Emit(output, "model", new JsonObject { ["model"] = new JsonObject { ["id"] = model } });
        }
        var (busy, asking, told) = (Busy, _questions.Count > 0, false);
        // Whatever follows a question says it was answered, but what only tells of it.
        if (name is not ("PermissionRequest" or "Notification" or "PreToolUse")) _questions.Clear();
        switch (name)
        {
            case "SessionEnd":
                // The program says why: another conversation follows (clear, resume), or it ends.
                Close(output, Text(hook, "reason") ?? "end");
                return;
            case "UserPromptSubmit":
                _outstanding++;
                if (_sending is var (command, sent, _, wasBusy) && (Text(hook, "prompt") ?? string.Empty).Contains(sent.Trim(), StringComparison.Ordinal))
                {
                    _sending = null;
                    output.Results.Add((command, new JsonObject { ["status"] = wasBusy ? "queued" : "delivered" }));
                }
                break;
            case "Stop" or "StopFailure":
                _outstanding = Math.Max(0, _outstanding - 1);
                Unwritten(output);
                break;
            case "Interrupt":
                _outstanding = 0;
                Unwritten(output);
                break;
            case "MessageDisplay":
                Display(hook, output);
                break;
            case "PreToolUse":
                if (Text(hook, "tool_use_id") is { Length: > 0 } call && Text(hook, "tool_name") is { } tool
                    && Remember(call, tool, hook.TryGetProperty("tool_input", out var input) ? input : default) is { } asked)
                {
                    Emit(output, "tool_start", new JsonObject { ["toolCallId"] = call, ["name"] = tool, ["args"] = asked });
                    _running.Add(call);
                }
                break;
            case "PermissionRequest":
                if (question is not null && _questions.Count < MaximumRemembered)
                {
                    var (shown, given) = Asked(question, hook);
                    _questions.Add((question, shown, given));
                    told = true;
                }
                break;
        }
        if (busy != Busy || asking != (_questions.Count > 0) || told) State(output);
    }

    // What a question asks, in words Chat can show, when one answer settles it: a tool that asks to run, or one
    // question with one choice. Anything else is answered in Console.
    private static (JsonObject? Shown, string? Input) Asked(string question, JsonElement hook)
    {
        var tool = Text(hook, "tool_name") ?? string.Empty;
        var input = hook.TryGetProperty("tool_input", out var given) && given.ValueKind == JsonValueKind.Object ? given : default;
        if (tool == "AskUserQuestion")
        {
            if (!input.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() != 1) return (null, null);
            var one = questions[0];
            if (Flag(one, "multiSelect") || Text(one, "question") is not { Length: > 0 } asked || !one.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) return (null, null);
            var labels = new JsonArray();
            foreach (var option in options.EnumerateArray())
            {
                if (Text(option, "label") is { Length: > 0 } label) labels.Add(label);
            }
            return labels.Count == 0 || labels.Count > TerminalAgent.MaximumOptions ? (null, null)
                : (new JsonObject { ["id"] = question, ["kind"] = "choice", ["title"] = Text(one, "header") ?? string.Empty, ["text"] = asked, ["options"] = labels }, input.GetRawText());
        }
        // A plan to approve has its own screen, with more than yes and no.
        if (tool is "ExitPlanMode" or "") return (null, null);
        return (new JsonObject { ["id"] = question, ["kind"] = "permission", ["title"] = tool, ["text"] = Clip(Arguments(input), TerminalAgent.MaximumQuestionText) }, null);
    }

    /// <summary>A request the link held was let go: Claude Code no longer waits for it.</summary>
    internal void Answered(string question, ClaudeOutput output)
    {
        if (_questions.RemoveAll(asked => asked.Id == question) > 0 && _open) State(output);
    }

    /// <summary>Reads lines Claude Code appended to the transcript, the oldest first.</summary>
    internal void Lines(IEnumerable<string> lines, ClaudeOutput output)
    {
        if (!_open) return;
        var entries = new JsonArray();
        foreach (var line in lines) Entries(line, entries, live: true);
        if (entries.Count > 0) Emit(output, "recorded", new JsonObject { ["entries"] = entries });
    }

    /// <summary>The rows of lines of the transcript, for the record as a whole.</summary>
    internal JsonArray Record(IEnumerable<string> lines)
    {
        var entries = new JsonArray();
        foreach (var line in lines) Entries(line, entries, live: false);
        return entries;
    }

    /// <summary>Starts a command of the host that the link does not answer by itself.</summary>
    /// <param name="command">The command.</param>
    /// <param name="pastes">Whether the terminal tells the program a paste from typing, which Claude Code asks for while it takes input.</param>
    /// <param name="commands">The names of the commands Claude Code runs from a message: those of the files of its folders.</param>
    /// <param name="output">What the link then does.</param>
    internal void Begin(JsonElement command, bool pastes, IReadOnlySet<string> commands, ClaudeOutput output)
    {
        if (Text(command, "id") is not { } id) return;
        var epoch = command.TryGetProperty("epoch", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : -1;
        if (!_open || epoch != _epoch) { output.Results.Add((id, Refused("stale"))); return; }
        if (Text(command, "type") == "answer")
        {
            Answer(id, Text(command, "question") ?? string.Empty, Text(command, "answer") ?? string.Empty, output);
            return;
        }
        if (Text(command, "type") != "send") { output.Results.Add((id, new JsonObject { ["status"] = "unavailable" })); return; }
        var text = Text(command, "text") ?? string.Empty;
        if (text.Trim().Length == 0) { output.Results.Add((id, Refused("empty"))); return; }
        if (_questions.Count > 0) { output.Results.Add((id, Refused("asking"))); return; }
        if (_sending is not null) { output.Results.Add((id, Refused("busy"))); return; }
        // Without it, the lines of a message would be typed, and each would be sent on its own.
        if (!pastes) { output.Results.Add((id, Refused("not_ready"))); return; }
        var pasted = text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r').Replace("\u001b", string.Empty, StringComparison.Ordinal);
        if (CommandOf(text) is { } named && !commands.Contains(named))
        {
            // A command of the interface (its menus, its settings) runs in Console: it is put there, not sent.
            output.Typed.Add((pasted, false));
            output.Results.Add((id, new JsonObject { ["status"] = "console" }));
            return;
        }
        _sending = (id, text, _milliseconds(), Busy);
        output.Typed.Add((pasted, true));
    }

    // The answer the user chose in Chat is what the hook of the question is answered with. Claude Code then closes
    // the same question in Console.
    private void Answer(string command, string question, string answer, ClaudeOutput output)
    {
        if (_questions.Count == 0 || _questions[0].Id != question || _questions[0].Shown is not { } shown) { output.Results.Add((command, Refused("not_asked"))); return; }
        JsonObject decision;
        if (shown["kind"]!.GetValue<string>() == "choice")
        {
            if (JsonNode.Parse(_questions[0].Input!) is not JsonObject input) { output.Results.Add((command, Refused("unreadable"))); return; }
            input["answers"] = new JsonObject { [shown["text"]!.GetValue<string>()] = answer };
            decision = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
        }
        else if (answer == "allow") decision = new JsonObject { ["behavior"] = "allow" };
        else if (answer == "deny") decision = new JsonObject { ["behavior"] = "deny", ["message"] = "The user denied this in CodeAlta." };
        else { output.Results.Add((command, Refused("invalid"))); return; }
        _questions.RemoveAt(0);
        output.Decisions.Add((question, decision));
        output.Results.Add((command, new JsonObject { ["status"] = "answered" }));
        State(output);
    }

    /// <summary>The message was not sent: the terminal did not take it, or showed no place to type it and Enter was not pressed.</summary>
    internal void NotTyped(string reason, ClaudeOutput output)
    {
        if (_sending is not var (command, _, _, _)) return;
        _sending = null;
        output.Results.Add((command, Refused(reason)));
    }

    /// <summary>Lets go of what waited too long.</summary>
    internal void Tick(ClaudeOutput output)
    {
        if (_sending is var (command, _, at, _) && _milliseconds() - at > SubmitPatience)
        {
            // The text is in the terminal, and nobody knows whether Enter sent it.
            _sending = null;
            output.Results.Add((command, new JsonObject { ["status"] = "uncertain", ["reason"] = "pasted_not_submitted" }));
        }
    }

    /// <summary>The name of the command a message is, when it is one: a slash, a name, and what follows.</summary>
    internal static string? CommandOf(string text)
    {
        var line = text.Trim();
        if (line.Length < 2 || line[0] != '/' || line.Contains('\n', StringComparison.Ordinal)) return null;
        var end = line.IndexOf(' ', StringComparison.Ordinal);
        var name = end < 0 ? line[1..] : line[1..end];
        return name.Length > 0 && name.All(static letter => char.IsLetterOrDigit(letter) || letter is '-' or '_' or ':' or '.') ? name : null;
    }

    private void Display(JsonElement hook, ClaudeOutput output)
    {
        if (Text(hook, "message_id") is not { Length: > 0 } message) return;
        var delta = Text(hook, "delta") ?? string.Empty;
        var final = hook.TryGetProperty("final", out var last) && last.ValueKind == JsonValueKind.True;
        if (!_writing.TryGetValue(message, out var writing))
        {
            if (_writing.Count >= MaximumRemembered || (delta.Length == 0 && final)) return;
            writing = _writing[message] = new Writing(++_live);
            _unrecorded.Add(writing);
            if (_outstanding == 0) _outstanding = 1;
            writing.Text.Append(delta, 0, Math.Min(delta.Length, MaximumText));
            Emit(output, "message_start", new JsonObject { ["live"] = writing.Live, ["role"] = "assistant", ["text"] = writing.Text.ToString(), ["timestamp"] = _milliseconds() });
        }
        else if (delta.Length > 0 && writing.Text.Length < MaximumText)
        {
            writing.Text.Append(delta, 0, Math.Min(delta.Length, MaximumText - writing.Text.Length));
            Emit(output, "message_update", new JsonObject { ["live"] = writing.Live, ["role"] = "assistant", ["text"] = writing.Text.ToString() });
        }
        if (final)
        {
            writing.Final = true;
            _writing.Remove(message);
        }
    }

    // A message that was shown and that Claude Code never recorded (an answer cut short) was not part of the conversation.
    private void Unwritten(ClaudeOutput output)
    {
        _writing.Clear();
        // A tool that was started and has no result when the turn ends no longer runs; its result, if one is recorded, still takes its row.
        foreach (var call in _running) Emit(output, "tool_end", new JsonObject { ["toolCallId"] = call, ["name"] = _tools.GetValueOrDefault(call).Name, ["isError"] = false, ["text"] = _tools.GetValueOrDefault(call).Arguments });
        _running.Clear();
        // Those that ended wait for their line, which may come after the hook that ends the turn.
        foreach (var writing in _unrecorded.Where(static writing => !writing.Final).ToArray())
        {
            _unrecorded.Remove(writing);
            Emit(output, "message_discard", new JsonObject { ["live"] = writing.Live });
        }
    }

    private void Close(ClaudeOutput output, string reason)
    {
        if (_sending is var (command, _, _, _))
        {
            // The conversation changed while the message was on its way: nobody knows which one took it.
            output.Results.Add((command, new JsonObject { ["status"] = "uncertain", ["reason"] = "changed" }));
            _sending = null;
        }
        if (_open) Emit(output, "closing", new JsonObject { ["reason"] = reason });
        _open = false;
        _outstanding = 0;
        _writing.Clear();
        _unrecorded.Clear();
        _tools.Clear();
        _running.Clear();
        _questions.Clear();
    }

    private void State(ClaudeOutput output)
    {
        var state = new JsonObject { ["busy"] = Busy, ["asking"] = _questions.Count > 0 };
        // The oldest question is the one Console shows first.
        if (_questions.Count > 0 && _questions[0].Shown is { } shown) state["question"] = shown.DeepClone();
        Emit(output, "state", state);
    }

    // Answers what the tool is asked the first time the call is seen, null after.
    private string? Remember(string call, string tool, JsonElement input)
    {
        if (_tools.ContainsKey(call)) return null;
        if (_tools.Count >= MaximumRemembered) _tools.Clear();
        var arguments = Clip(Arguments(input), MaximumToolText);
        _tools[call] = (tool, arguments);
        return arguments;
    }

    // One line of the transcript is one message or one part of a message: a text, a tool call, the result of one.
    private void Entries(string line, JsonArray entries, bool live)
    {
        if (line.Length == 0) return;
        JsonDocument document;
        try { document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 256 }); }
        catch (JsonException) { return; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "uuid") is not { Length: > 0 } id || Flag(root, "isSidechain") || Flag(root, "isMeta")
                || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)) return;
            var type = Text(root, "type");
            var timestamp = Text(root, "timestamp");
            if (type == "user")
            {
                if (content.ValueKind == JsonValueKind.String)
                {
                    // A command the interface ran by itself (clearing, a menu) is no prompt: it has the name of none.
                    var text = content.GetString() ?? string.Empty;
                    if (Text(root, "promptId") is null && text.Contains("<command-name>", StringComparison.Ordinal)) return;
                    if (Said(text, Flag(root, "isCompactSummary")) is { } said) entries.Add(Entry(id, "user", said, timestamp));
                    return;
                }
                if (content.ValueKind != JsonValueKind.Array) return;
                var prompt = new StringBuilder();
                var index = 0;
                foreach (var part in content.EnumerateArray())
                {
                    switch (Text(part, "type"))
                    {
                        case "text":
                            if (Said(Text(part, "text") ?? string.Empty, false) is { } piece) prompt.Append(prompt.Length > 0 ? "\n" : string.Empty).Append(piece);
                            break;
                        case "tool_result" when Text(part, "tool_use_id") is { Length: > 0 } call:
                            var (tool, asked) = _tools.GetValueOrDefault(call, (string.Empty, string.Empty));
                            var answered = ResultOf(part);
                            var result = Entry(id + ":" + index++, "toolResult", Clip(answered.Length == 0 ? asked : asked + "\n" + answered, MaximumToolText), timestamp);
                            _running.Remove(call);
                            result["toolCallId"] = call;
                            result["toolName"] = tool;
                            result["isError"] = Flag(part, "is_error");
                            entries.Add(result);
                            break;
                    }
                }
                if (prompt.Length > 0) entries.Add(Entry(id, "user", prompt.ToString(), timestamp));
                return;
            }
            if (type != "assistant" || content.ValueKind != JsonValueKind.Array) return;
            var answer = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                switch (Text(part, "type"))
                {
                    case "text":
                        answer.Append(Text(part, "text"));
                        break;
                    case "tool_use" when Text(part, "id") is { Length: > 0 } call && Text(part, "name") is { } tool:
                        Remember(call, tool, part.TryGetProperty("input", out var input) ? input : default);
                        break;
                }
            }
            if (answer.Length == 0) return;
            var entry = Entry(id, "assistant", answer.ToString(), timestamp);
            // The oldest message that was shown and has no line yet is this one: Claude Code writes them in order.
            if (live && _unrecorded.Count > 0)
            {
                entry["live"] = _unrecorded[0].Live;
                _unrecorded.RemoveAt(0);
            }
            entries.Add(entry);
        }
    }

    private static JsonObject Entry(string id, string role, string text, string? timestamp)
    {
        var entry = new JsonObject { ["id"] = id, ["role"] = role, ["text"] = Clip(text, MaximumText) };
        if (timestamp is not null) entry["timestamp"] = timestamp;
        return entry;
    }

    // What the user said, as the user typed it. Claude Code records a command as tags around its name and what
    // followed it, and what it tells the model beside a message (reminders, the output of a local command) as tags too.
    private static string? Said(string text, bool summary)
    {
        if (summary) return null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;
        if (Tag(trimmed, "command-name") is { } command)
        {
            var arguments = Tag(trimmed, "command-args");
            return string.IsNullOrWhiteSpace(arguments) ? command : command + " " + arguments.Trim();
        }
        return trimmed[0] == '<' && (trimmed.StartsWith("<local-command-", StringComparison.Ordinal) || trimmed.StartsWith("<system-reminder>", StringComparison.Ordinal)
            || trimmed.StartsWith("<task-notification>", StringComparison.Ordinal) || trimmed.StartsWith("<command-message>", StringComparison.Ordinal)) ? null : trimmed;
    }

    private static string? Tag(string text, string name)
    {
        var start = text.IndexOf("<" + name + ">", StringComparison.Ordinal);
        if (start < 0) return null;
        start += name.Length + 2;
        var end = text.IndexOf("</" + name + ">", start, StringComparison.Ordinal);
        return end < 0 ? null : text[start..end];
    }

    private static string ResultOf(JsonElement part)
    {
        if (!part.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array) return string.Empty;
        var text = new StringBuilder();
        foreach (var piece in content.EnumerateArray())
        {
            if (Text(piece, "type") == "text") text.Append(text.Length > 0 ? "\n" : string.Empty).Append(Text(piece, "text"));
        }
        return text.ToString();
    }

    // What a tool is asked, in the words the user knows it by: the command of a shell, the path of a file.
    private static string Arguments(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return string.Empty;
        foreach (var name in (ReadOnlySpan<string>)["command", "file_path", "path", "pattern", "url", "query", "prompt", "description"])
        {
            if (Text(input, name) is { Length: > 0 } value) return value;
        }
        return input.GetRawText();
    }

    private void Emit(ClaudeOutput output, string type, JsonObject body)
    {
        body["type"] = type;
        body["epoch"] = _epoch;
        output.Events.Add(body);
    }

    private static JsonObject Refused(string reason) => new() { ["status"] = "refused", ["reason"] = reason };

    private static string Clip(string text, int maximum) => text.Length <= maximum ? text : text[..maximum];

    private static bool Flag(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
