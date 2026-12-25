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
    /// <summary>The decisions of questions the link holds, by the name of the question: what the hook is answered, for which command.</summary>
    public List<(string Question, JsonObject Decision, string Command)> Decisions { get; } = [];
    /// <summary>The questions that are over without a decision of Chat: their hooks are let go.</summary>
    public List<string> Settled { get; } = [];
    /// <summary>What is typed in the terminal, when something is.</summary>
    public TypedMessage? Typed { get; set; }
}

/// <summary>
/// What the host understands of a running Claude Code: the hooks it posts (its own interface, given for one launch
/// with <c>--settings</c>) and the lines it appends to its transcript. It holds no connection and reads no file: the
/// link gives it each hook and each new line, and carries out what it answers.
/// <para>
/// The hooks say what happens now (a prompt was taken, a tool runs, the answer grows by lines, something is asked);
/// the transcript is the record. The two share no identifier: a line replaces the oldest row being shown whose text
/// it starts with, and the oldest one when there is none.
/// </para>
/// <para>
/// A message of Chat is pasted in the terminal and Enter is pressed, as the user would. It counts as delivered when
/// Claude Code says it took that prompt (<c>UserPromptSubmit</c>), and as uncertain when it does not say so in time.
/// </para>
/// </summary>
internal sealed class ClaudeConversation
{
    /// <summary>The most messages being written, or tool calls, that are followed at once.</summary>
    internal const int MaximumRemembered = 512;
    private const int MaximumText = 256 * 1024, MaximumToolText = 16 * 1024;

    // The most messages that are shown and have no line yet, parts of one that wait for the part before them, lines
    // that came before what shows them, and sessions that were left.
    private const int MaximumUnrecorded = 64, MaximumWaiting = 64, MaximumAhead = 8, MaximumRetired = 64;

    private sealed class Writing(long live)
    {
        public readonly long Live = live;
        public readonly StringBuilder Text = new();
        // Every part is a request of its own, and they can come in another order than they were written in.
        public readonly SortedDictionary<int, (string Delta, bool Final)> Waiting = [];
        public int Next;
        public bool Shown, Final, Recorded;
    }

    // A question that is open. Its hook does not name the call it is about: the call is the one Claude Code told of
    // just before, with the same tool and the same input.
    private sealed record Question(string Id, string? Owner, string Tool, string? Call, JsonObject? Shown, string? Input, IReadOnlyList<string> Labels);

    private readonly Func<long> _milliseconds;
    private readonly Dictionary<string, Writing> _writing = new(StringComparer.Ordinal);
    private readonly List<Writing> _unrecorded = [];
    private readonly List<string> _ahead = [];
    private readonly Dictionary<string, (string Name, string Arguments)> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Owner, string Tool, string Input)> _calls = new(StringComparer.Ordinal);
    // The oldest first, which is the one Console shows.
    private readonly List<Question> _questions = [];
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly List<string> _retired = [];
    private string? _session, _path, _model;
    private long _epoch, _live;
    private int _outstanding;
    private bool _open, _announced;
    private TypedMessage? _sending;

    /// <summary>Creates the reader of one launch.</summary>
    /// <param name="milliseconds">The clock, in milliseconds since 1970.</param>
    internal ClaudeConversation(Func<long> milliseconds)
    {
        ArgumentNullException.ThrowIfNull(milliseconds);
        _milliseconds = milliseconds;
    }

    /// <summary>The transcript of the conversation that is open, or null.</summary>
    internal string? Transcript => _open ? _path : null;

    /// <summary>Which conversation is open: it changes with it, and when the same one is rewritten.</summary>
    internal long Epoch => _epoch;

    /// <summary>Whether the conversation has a record from before it was opened: without its file, it is not known.</summary>
    internal bool Recorded { get; private set; }

    /// <summary>Whether something is asked.</summary>
    internal bool Asking => _questions.Count > 0;

    /// <summary>Whether a question is open.</summary>
    internal bool Asks(string question) => _questions.Exists(asked => asked.Id == question);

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
        var session = Text(hook, "session_id");
        var owner = Text(hook, "agent_id") is { Length: > 0 } agent ? agent : null;
        if (session is not null && session != _session)
        {
            // What is still said of a session that was left opens nothing. Only resuming brings one back.
            if (name == "SessionEnd") { Retire(session); return; }
            if (_retired.Contains(session) && !(name == "SessionStart" && Text(hook, "source") == "resume")) return;
        }
        // The start of the session that something else already told of.
        var late = name == "SessionStart" && _open && session == _session && !_announced && Text(hook, "source") != "compact";
        if (late) _announced = true;
        else if (name == "SessionStart" || (session is not null && session != _session))
        {
            // Another conversation, or the same one rewritten (compacted, resumed): what was shown belongs to the one before.
            var source = name == "SessionStart" ? Text(hook, "source") ?? "start" : "changed";
            Close(output, source);
            if (_session is not null && _session != session) Retire(_session);
            if (session is not null) _retired.Remove(session);
            (_session, _path, _announced) = (session, Text(hook, "transcript_path"), name == "SessionStart");
            Folder = Text(hook, "cwd") ?? Folder;
            _model = Text(hook, "model") ?? _model;
            Recorded = source is "resume" or "compact";
            Open(output);
            if (!_open) return;
        }
        if (!_open || name == "SessionStart") return;
        if (Text(hook, "model") is { } model && model != _model && owner is null)
        {
            _model = model;
            Emit(output, "model", new JsonObject { ["model"] = new JsonObject { ["id"] = model } });
        }
        var before = Shown();
        if (name == "PreToolUse" && Text(hook, "tool_use_id") is { Length: > 0 } called && Text(hook, "tool_name") is { } asks)
        {
            if (_calls.Count >= MaximumRemembered) _calls.Clear();
            _calls[called] = (owner, asks, Mark(hook));
        }
        else if (name is "PostToolUse" or "PostToolUseFailure" or "PermissionDenied") Settle(owner, Text(hook, "tool_use_id"), Text(hook, "tool_name"), output);
        else if (name == "PermissionRequest" && question is not null)
        {
            var tool = Text(hook, "tool_name") ?? string.Empty;
            var input = Mark(hook);
            var call = _calls.FirstOrDefault(known => known.Value == (owner, tool, input) && !_questions.Exists(open => open.Call == known.Key)).Key;
            // What a sub-agent asks stands in the same Console. It was not tried whether it can be answered for it.
            var (shown, given, labels) = owner is null ? Asked(question, hook) : (null, null, []);
            _questions.Add(new Question(question, owner, tool, call, shown, given, labels));
            // The key that would send a message would now answer this instead.
            if (_sending is { Entered: false } waiting) End(waiting.Pasted ? "uncertain" : "refused", waiting.Pasted ? "pasted_not_submitted" : "asking", output);
        }
        // What a sub-agent does else is its own conversation: the rows are those of the main one.
        if (owner is null)
        {
            switch (name)
            {
                case "SessionEnd":
                    // The program says why: another conversation follows (clear, resume), or it ends.
                    Close(output, Text(hook, "reason") ?? "end");
                    return;
                case "UserPromptSubmit":
                    // What was shown of the turn before and has no line by now gets none.
                    if (!Busy) Withdraw(_unrecorded, output);
                    _ahead.Clear();
                    _outstanding++;
                    if (_sending is { Enter: true, Entered: true } sent && Text(hook, "prompt") is { } taken && (Same(taken, sent.Text) || Same(Unwrapped(taken), sent.Text))) End(sent.Busy ? "queued" : "delivered", null, output);
                    break;
                case "Stop" or "StopFailure" or "Interrupt":
                    _outstanding = name == "Interrupt" ? 0 : Math.Max(0, _outstanding - 1);
                    // The turn that asked is over, however its questions were answered. An interruption ends its sub-agents too.
                    foreach (var asked in _questions.Where(asked => name == "Interrupt" || asked.Owner is null).ToArray()) Settle(asked, output);
                    Unwritten(output);
                    break;
                case "MessageDisplay":
                    Display(hook, output);
                    break;
                case "PreToolUse":
                    if (Text(hook, "tool_use_id") is { Length: > 0 } started && Text(hook, "tool_name") is { } running
                        && Remember(started, running, hook.TryGetProperty("tool_input", out var arguments) ? arguments : default) is { } told)
                    {
                        Emit(output, "tool_start", new JsonObject { ["toolCallId"] = started, ["name"] = running, ["args"] = told });
                        _running.Add(started);
                    }
                    break;
            }
        }
        if (before != Shown()) State(output);
    }

    private void Open(ClaudeOutput output)
    {
        _epoch++;
        _open = _session is not null;
        if (!_open) return;
        var opened = new JsonObject { ["sessionId"] = _session, ["sessionFile"] = _path, ["leafId"] = null, ["busy"] = false, ["asking"] = false };
        if (_model is not null) opened["model"] = new JsonObject { ["id"] = _model };
        Emit(output, "open", opened);
    }

    private void Retire(string session)
    {
        if (_retired.Contains(session)) return;
        if (_retired.Count >= MaximumRetired) _retired.RemoveAt(0);
        _retired.Add(session);
    }

    /// <summary>The transcript is no longer what was read of it: what was shown belongs to the conversation before.</summary>
    internal void Rewritten(ClaudeOutput output)
    {
        if (!_open) return;
        var outstanding = _outstanding;
        Close(output, "rewritten");
        Recorded = true;
        Open(output);
        if ((_outstanding = outstanding) > 0) State(output);
    }

    /// <summary>The record could not be read when the host asked for it, and now it can.</summary>
    internal void Reload(ClaudeOutput output)
    {
        if (_open) Emit(output, "lost", []);
    }

    // What the host was told of what goes on.
    private (bool Busy, bool Asking, string? Question) Shown() => (Busy, Asking, _questions.Count > 0 ? _questions[0].Id : null);

    private static string Mark(JsonElement hook)
        => hook.TryGetProperty("tool_input", out var input) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input.GetRawText()))) : string.Empty;

    // The call a question is about ended: it was answered, in whatever way.
    private void Settle(string? owner, string? call, string? tool, ClaudeOutput output)
    {
        var over = _questions.Find(asked => asked.Call is not null && asked.Call == call) ?? _questions.Find(asked => asked.Call is null && asked.Owner == owner && asked.Tool == tool);
        if (over is not null) Settle(over, output);
    }

    private void Settle(Question question, ClaudeOutput output)
    {
        if (_questions.Remove(question)) output.Settled.Add(question.Id);
    }

    /// <summary>Console shows its editor and no question: whatever was asked was answered there.</summary>
    internal void Unasked(ClaudeOutput output)
    {
        if (_questions.Count == 0) return;
        foreach (var question in _questions.ToArray()) Settle(question, output);
        State(output);
    }

    // What a question asks, in words Chat can show, when one answer settles it: a tool that asks to run, or one
    // question with one choice. Anything else is answered in Console.
    private static (JsonObject? Shown, string? Input, IReadOnlyList<string> Labels) Asked(string question, JsonElement hook)
    {
        var tool = Text(hook, "tool_name") ?? string.Empty;
        var input = hook.TryGetProperty("tool_input", out var given) && given.ValueKind == JsonValueKind.Object ? given : default;
        if (tool == "AskUserQuestion")
        {
            if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() != 1) return (null, null, []);
            var one = questions[0];
            if (Flag(one, "multiSelect") || Text(one, "question") is not { Length: > 0 } asked || !one.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) return (null, null, []);
            var labels = new List<string>();
            foreach (var option in options.EnumerateArray())
            {
                if (Text(option, "label") is not { Length: > 0 and <= TerminalAgent.MaximumOptionText } label || labels.Contains(label)) return (null, null, []);
                labels.Add(label);
            }
            var heading = Text(one, "header") ?? string.Empty;
            return labels.Count is 0 or > TerminalAgent.MaximumOptions || asked.Length > TerminalAgent.MaximumQuestionText || heading.Length > TerminalAgent.MaximumOptionText ? (null, null, [])
                : (new JsonObject { ["id"] = question, ["kind"] = "choice", ["title"] = heading, ["text"] = asked, ["options"] = Options(labels) }, input.GetRawText(), labels);
        }
        // A plan to approve has its own screen, with more than yes and no; an action Chat cannot show whole is approved where it can be read.
        return tool is "ExitPlanMode" or "" || Whole(input) is not { } text ? (null, null, [])
            : (new JsonObject { ["id"] = question, ["kind"] = "permission", ["title"] = tool, ["text"] = text }, null, []);
    }

    /// <summary>The options of a choice, each named by its place.</summary>
    internal static JsonArray Options(IReadOnlyList<string> labels)
        => new([.. labels.Select(static (label, index) => (JsonNode)new JsonObject { ["id"] = "o" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), ["label"] = label })]);

    /// <summary>The place an option names, or -1.</summary>
    internal static int OptionAt(string id, int count)
        => id.Length > 1 && id[0] == 'o' && int.TryParse(id.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index < count ? index : -1;

    /// <summary>
    /// Everything a tool is asked to do, for someone who decides whether it may: the command of a shell first, then
    /// every other field by its name. Null when there is nothing, or too much to show whole.
    /// </summary>
    internal static string? Whole(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        var text = new StringBuilder();
        foreach (var field in input.EnumerateObject().OrderBy(static field => field.Name.Equals("command", StringComparison.OrdinalIgnoreCase) || field.Name.Equals("commandLine", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            var value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()! : field.Value.GetRawText();
            var named = field.Name.Equals("command", StringComparison.OrdinalIgnoreCase) || field.Name.Equals("commandLine", StringComparison.OrdinalIgnoreCase);
            text.Append(text.Length > 0 ? "\n" : string.Empty).Append(named ? string.Empty : field.Name + (value.Contains('\n', StringComparison.Ordinal) ? ":\n" : ": ")).Append(value);
            if (text.Length > TerminalAgent.MaximumQuestionText) return null;
        }
        return string.IsNullOrWhiteSpace(text.ToString()) ? null : text.ToString();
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
        var before = Shown();
        foreach (var line in lines) Entries(line, entries, fresh: true, output);
        if (entries.Count > 0) Emit(output, "recorded", new JsonObject { ["entries"] = entries });
        if (before != Shown()) State(output);
    }

    /// <summary>The rows of lines of the transcript, for the record as a whole.</summary>
    internal JsonArray Record(IEnumerable<string> lines)
    {
        var entries = new JsonArray();
        foreach (var line in lines) Entries(line, entries, fresh: false, output: null);
        // What is shown since the conversation was opened may be at the end of its record already.
        for (var index = entries.Count - 1; index >= 0 && _unrecorded.Count > 0 && entries[index]!["role"]!.GetValue<string>() != "user"; index--)
        {
            if (entries[index]!["role"]!.GetValue<string>() == "assistant" && Pair(entries[index]!["text"]!.GetValue<string>(), exactly: true) is { } live) entries[index]!["live"] = live;
        }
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
        // A command of the interface (its menus, its settings) runs in Console: it is put there, not sent.
        output.Typed = _sending = new TypedMessage(id, text, enter: CommandOf(text) is not { } named || commands.Contains(named), Busy, _milliseconds());
    }

    // The answer the user chose in Chat is what the hook of the question is answered with. Claude Code then closes
    // the same question in Console. The link says what came of it, once the hook was answered.
    private void Answer(string command, string question, string answer, ClaudeOutput output)
    {
        if (_questions.Count == 0 || _questions[0].Id != question || _questions[0].Shown is not { } shown) { output.Results.Add((command, Refused("not_asked"))); return; }
        JsonObject decision;
        if (_questions[0].Input is { } given)
        {
            if (OptionAt(answer, _questions[0].Labels.Count) is var chosen && chosen < 0) { output.Results.Add((command, Refused("invalid"))); return; }
            if (JsonNode.Parse(given) is not JsonObject input) { output.Results.Add((command, Refused("unreadable"))); return; }
            input["answers"] = new JsonObject { [shown["text"]!.GetValue<string>()] = _questions[0].Labels[chosen] };
            decision = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
        }
        else if (answer == "allow") decision = new JsonObject { ["behavior"] = "allow" };
        else if (answer == "deny") decision = new JsonObject { ["behavior"] = "deny", ["message"] = "The user denied this in CodeAlta." };
        else { output.Results.Add((command, Refused("invalid"))); return; }
        _questions.RemoveAt(0);
        output.Decisions.Add((question, decision, command));
        State(output);
    }

    /// <summary>Whether a message is still on its way: it is not once anything was answered for it.</summary>
    internal bool Sends(string command) => _sending?.Command == command;

    /// <summary>Enter was pressed after the message on its way.</summary>
    internal void Entered() => _sending?.Press(_milliseconds());

    /// <summary>What came of the message on its way.</summary>
    internal void End(string status, string? reason, ClaudeOutput output)
    {
        if (_sending is not { } sent) return;
        _sending = null;
        var result = new JsonObject { ["status"] = status };
        if (reason is not null) result["reason"] = reason;
        output.Results.Add((sent.Command, result));
    }

    /// <summary>Lets go of what waited too long.</summary>
    internal void Tick(ClaudeOutput output)
    {
        // Enter was pressed, and nobody knows whether it sent the text.
        if (_sending?.IsLate(_milliseconds()) == true) End("uncertain", "not_confirmed", output);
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

    /// <summary>Whether two texts are the same message, whatever became of its blanks and its line ends on the way.</summary>
    internal static bool Same(string left, string right) => Solid(left) == Solid(right);

    private static string Solid(string text) => string.Concat(text.Where(static letter => !char.IsWhiteSpace(letter) && !char.IsControl(letter)));

    private void Display(JsonElement hook, ClaudeOutput output)
    {
        if (Text(hook, "message_id") is not { Length: > 0 } message) return;
        if (!_writing.TryGetValue(message, out var writing))
        {
            if (_writing.Count >= MaximumRemembered) return;
            writing = _writing[message] = new Writing(++_live);
        }
        var index = hook.TryGetProperty("index", out var place) && place.ValueKind == JsonValueKind.Number && place.TryGetInt32(out var number) ? number : writing.Next;
        // A part that was read is not read again; one that comes early waits for those before it.
        if (writing.Final || index < writing.Next || writing.Waiting.Count >= MaximumWaiting) return;
        writing.Waiting[index] = (Text(hook, "delta") ?? string.Empty, Flag(hook, "final"));
        var read = false;
        while (writing.Waiting.Remove(writing.Next, out var part))
        {
            writing.Next++;
            writing.Final |= part.Final;
            read |= part.Delta.Length > 0;
            writing.Text.Append(part.Delta, 0, Math.Min(part.Delta.Length, Math.Max(0, MaximumText - writing.Text.Length)));
        }
        if (!read || writing.Recorded) return;
        var text = writing.Text.ToString();
        if (!writing.Shown)
        {
            // Claude Code can record a message before the hook that shows it: its row is there already.
            if (_ahead.FindIndex(recorded => Solid(recorded).StartsWith(Solid(text), StringComparison.Ordinal)) is var ahead and >= 0)
            {
                _ahead.RemoveAt(ahead);
                writing.Recorded = true;
                return;
            }
            writing.Shown = true;
            if (_unrecorded.Count >= MaximumUnrecorded) Withdraw([_unrecorded[0]], output);
            _unrecorded.Add(writing);
            if (_outstanding == 0) _outstanding = 1;
            Emit(output, "message_start", new JsonObject { ["live"] = writing.Live, ["role"] = "assistant", ["text"] = text, ["timestamp"] = _milliseconds() });
        }
        else Emit(output, "message_update", new JsonObject { ["live"] = writing.Live, ["role"] = "assistant", ["text"] = text });
    }

    // The number of the message that is shown and that a line records, or null when none is.
    private long? Pair(string text, bool exactly)
    {
        var solid = Solid(text);
        var shown = _unrecorded.Find(writing => solid.StartsWith(Solid(writing.Text.ToString()), StringComparison.Ordinal)) ?? (exactly ? null : _unrecorded.FirstOrDefault());
        if (shown is null) return null;
        _unrecorded.Remove(shown);
        shown.Recorded = true;
        return shown.Live;
    }

    private void Withdraw(IReadOnlyList<Writing> messages, ClaudeOutput output)
    {
        foreach (var writing in messages.ToArray())
        {
            _unrecorded.Remove(writing);
            Emit(output, "message_discard", new JsonObject { ["live"] = writing.Live });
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
        Withdraw([.. _unrecorded.Where(static writing => !writing.Final)], output);
    }

    private void Close(ClaudeOutput output, string reason)
    {
        // The conversation changed while the message was on its way: nobody knows which one took it.
        if (_sending is { } sent) End(sent.Pasted ? "uncertain" : "refused", sent.Pasted ? "changed" : "stale", output);
        foreach (var question in _questions.ToArray()) Settle(question, output);
        if (_open) Emit(output, "closing", new JsonObject { ["reason"] = reason });
        _open = false;
        _outstanding = 0;
        _writing.Clear();
        _unrecorded.Clear();
        _tools.Clear();
        _running.Clear();
        _calls.Clear();
        _ahead.Clear();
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
    private void Entries(string line, JsonArray entries, bool fresh, ClaudeOutput? output)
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
                            if (output is not null) Settle(null, call, null, output);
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
            if (fresh && Pair(answer.ToString(), exactly: false) is { } live) entry["live"] = live;
            else if (fresh)
            {
                if (_ahead.Count >= MaximumAhead) _ahead.RemoveAt(0);
                _ahead.Add(answer.ToString());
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
        var trimmed = Unwrapped(text).Trim();
        if (trimmed.Length == 0) return null;
        if (Tag(trimmed, "command-name") is { } command)
        {
            var arguments = Tag(trimmed, "command-args");
            return string.IsNullOrWhiteSpace(arguments) ? command : command + " " + arguments.Trim();
        }
        return trimmed[0] == '<' && (trimmed.StartsWith("<local-command-", StringComparison.Ordinal) || trimmed.StartsWith("<system-reminder>", StringComparison.Ordinal)
            || trimmed.StartsWith("<task-notification>", StringComparison.Ordinal) || trimmed.StartsWith("<command-message>", StringComparison.Ordinal)) ? null : trimmed;
    }

    /// <summary>A prompt as it was written: Claude Code puts a long paste between two lines that name it, for the model.</summary>
    private static string Unwrapped(string text)
    {
        const string opening = "<pasted_content id=\"";
        var plain = new StringBuilder();
        var read = 0;
        while (text.IndexOf(opening, read, StringComparison.Ordinal) is var start and >= 0)
        {
            var named = text.IndexOf("\">\n", start, StringComparison.Ordinal);
            if (named < 0) break;
            var closing = "\n</pasted_content id=\"" + text[(start + opening.Length)..named] + "\">";
            var end = text.IndexOf(closing, named + 2, StringComparison.Ordinal);
            if (end < 0) break;
            // What was typed before the paste is kept, without the empty line that sets the paste apart.
            var typed = text.AsSpan(read, start - read);
            plain.Append(typed.EndsWith("\n\n") ? typed[..^2] : typed);
            if (end > named + 3) plain.Append(text, named + 3, end - named - 3);
            read = end + closing.Length;
        }
        return read == 0 ? text : plain.Append(text, read, text.Length - read).ToString();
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
