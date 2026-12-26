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
    /// <summary>The questions that are over without a decision of Chat: their hooks are let go.</summary>
    public List<string> Settled { get; } = [];
    /// <summary>What is typed in the terminal, when something is.</summary>
    public TypedMessage? Typed { get; set; }
}

/// <summary>What a hook that is not read yet holds up.</summary>
internal enum ClaudeComing
{
    /// <summary>Nothing.</summary>
    Nothing,
    /// <summary>It asks something in the session that is shown: no message is taken until it is read.</summary>
    Question,
    /// <summary>It can change which session is shown: no message and no answer is taken until it is read.</summary>
    Session,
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
    // that came before what shows them, and sessions that were left: with more than these, a session has to say that it starts.
    private const int MaximumUnrecorded = 64, MaximumWaiting = 64, MaximumAhead = 8, MaximumRetired = 4096;

    /// <summary>
    /// How many looks in a row must find the editor of Claude Code before a question is taken for over: one Chat
    /// answered, and any other.
    /// </summary>
    internal const int LooksAfterAnswer = 3, LooksWithoutQuestion = 10;
    /// <summary>The most calls Chat answers a question about in one launch: none is forgotten, and any more are answered in Console.</summary>
    internal const int MaximumAnswers = 4096;
    private const string Denial = "The user denied this in CodeAlta.";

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
    // just before, with the same tool and the same input. One that has no such call, or several, is Console's alone.
    private sealed class Question(string id, string? owner, string tool, string input)
    {
        public readonly string Id = id;
        public readonly (string? Owner, string Tool, string Input) About = (owner, tool, input);
        public string? Call;
        // What Chat can show of it, which it does once its call is known.
        public (JsonObject? Shown, string? Input, IReadOnlyList<string> Labels) Offer = (null, null, []);
        public JsonObject? Shown;
        public string? Input;
        public IReadOnlyList<string> Labels = [];
        // Whether Console was seen to show something else than the editor while this was the question it asks, and how
        // many looks in a row found the editor since.
        public bool Seen;
        public int Looks;
        // What Chat answered it with, and when the hook was given that; Claude Code then says what became of it.
        public (string Command, bool Allows, string? Label)? Answer;
        public long? Given;
        public bool Told;
    }

    private readonly Func<long> _milliseconds;
    private readonly Dictionary<string, Writing> _writing = new(StringComparer.Ordinal);
    private readonly List<Writing> _unrecorded = [];
    private readonly List<string> _ahead = [];
    private readonly Dictionary<string, (string Name, string Arguments)> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Owner, string Tool, string Input)> _calls = new(StringComparer.Ordinal);
    // The oldest first, which is the one Console shows.
    private readonly List<Question> _questions = [];
    // Those Console no longer shows since Chat answered them, until Claude Code says whose answer it took.
    private readonly List<Question> _closed = [];
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly HashSet<string> _retired = new(StringComparer.Ordinal);
    // The start of a session that was left before, told while the one that followed it had not ended: it is either
    // resumed or told late. What comes next says which.
    private (string Session, string? Path, string? Folder, string? Model)? _contested;
    private string? _session, _path, _model;
    private long _epoch, _live;
    // The calls Chat answered a question about. Another question that looks like it is not about the same call.
    // It is known for the whole launch: a conversation that is rewritten or resumed can tell the same call again.
    private readonly HashSet<string> _attempted = new(StringComparer.Ordinal);
    private int _outstanding, _coming, _changing;
    // Whether it is not known which session Console shows, since one that was left said that it starts.
    private bool _open, _announced, _unsure;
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

    /// <summary>
    /// A hook came that is not read yet: the transcript is read before it. One that asks something, or says that another
    /// session is shown, ends the message on its way at once, and none is taken until <see cref="Came"/>.
    /// </summary>
    /// <returns>What it holds up.</returns>
    internal ClaudeComing Coming(JsonElement hook, ClaudeOutput output)
    {
        var (name, session) = (Text(hook, "hook_event_name"), Text(hook, "session_id"));
        var asks = name == "PermissionRequest";
        var other = session is not null && session != _session;
        // What a session that was left asks is nothing, unless that session can be the one that is shown by the time it is read.
        var left = other && _retired.Contains(session!) && name != "SessionStart" && !(asks && (_unsure || _changing > 0));
        if (name is null || left || !(asks || other || name is "SessionStart" or "SessionEnd")) return ClaudeComing.Nothing;
        var coming = asks && !other ? ClaudeComing.Question : ClaudeComing.Session;
        if (coming == ClaudeComing.Question) _coming++;
        else _changing++;
        if (_sending is { } sent && sent.Withdraw(out var pasted)) End(pasted ? "uncertain" : "refused", pasted ? "pasted_not_submitted" : asks ? "asking" : "changing", output);
        return coming;
    }

    /// <summary>A hook <see cref="Coming"/> told of is read now.</summary>
    /// <param name="coming">What it held up.</param>
    internal void Came(ClaudeComing coming)
    {
        if (coming == ClaudeComing.Question) _coming--;
        else if (coming == ClaudeComing.Session) _changing--;
    }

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
            if (name == "SessionEnd")
            {
                Retire(session);
                // The one that was said to be back is over: which one is shown is known once the other says something.
                if (_contested?.Session == session) _contested = null;
                return;
            }
            if (_retired.Contains(session))
            {
                if (name == "SessionStart" && Text(hook, "source") == "resume")
                {
                    // Told again, it says no more than the first time.
                    if (_open || _unsure)
                    {
                        Close(output, "contested");
                        _unsure = true;
                        _contested = (session, Text(hook, "transcript_path"), Text(hook, "cwd"), Text(hook, "model"));
                        return;
                    }
                }
                // It takes a prompt: it is the one Console shows.
                else if (_contested?.Session == session && name == "UserPromptSubmit") Resume(output);
                else return;
            }
            else if (_retired.Count >= MaximumRetired && name != "SessionStart") return;
        }
        else if (_unsure && !_open && name != "SessionStart")
        {
            if (name == "SessionEnd")
            {
                if (_contested is null) _unsure = false;
                else Resume(output);
                return;
            }
            // The session that was shown goes on: the start was told late, and is not believed when this one ends either.
            (_contested, _unsure) = (null, false);
            Recorded = true;
            Open(output);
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
            (_contested, _unsure) = (null, false);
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
            // The question of this call was told first. A call that has one already, or that Chat answered, is told again.
            if (IsFree(called) && _questions.FindAll(asked => asked.Call is null && asked.About == _calls[called]) is [var early]) Bind(early, called);
        }
        else if (name is "PostToolUse" or "PostToolUseFailure" or "PermissionDenied")
            Settle(Text(hook, "tool_use_id"), allowed: name != "PermissionDenied", output, chosen: hook.TryGetProperty("tool_response", out var response) ? response : default);
        else if (name == "PermissionRequest" && question is not null)
        {
            var tool = Text(hook, "tool_name") ?? string.Empty;
            var input = Mark(hook);
            // What a sub-agent asks stands in the same Console. It was not tried whether it can be answered for it.
            var asked = new Question(question, owner, tool, input) { Offer = owner is null ? Asked(question, hook) : (null, null, []) };
            if (_calls.Where(known => known.Value == asked.About && IsFree(known.Key)).Select(static known => known.Key).ToArray() is [var call]) Bind(asked, call);
            _questions.Add(asked);
            // The key that would send a message would now answer this instead.
            if (_sending is { } waiting && waiting.Withdraw(out var pasted)) End(pasted ? "uncertain" : "refused", pasted ? "pasted_not_submitted" : "asking", output);
        }
        // What a sub-agent does else is its own conversation: the rows are those of the main one.
        if (owner is null)
        {
            switch (name)
            {
                case "SessionEnd":
                    // The program says why: another conversation follows (clear, resume), or it ends.
                    Close(output, Text(hook, "reason") ?? "end");
                    if (_contested is not null) Resume(output);
                    return;
                case "UserPromptSubmit":
                    // What was shown of the turn before and has no line by now gets none.
                    if (!Busy) Withdraw(_unrecorded, output);
                    _ahead.Clear();
                    _outstanding++;
                    if (_sending is { Enter: true, Entered: true } sent && Text(hook, "prompt") is { } taken && (IsMessage(taken, sent.Text, sent.Busy) || IsMessage(Unwrapped(taken), sent.Text, sent.Busy))) End(sent.Busy ? "queued" : "delivered", null, output);
                    break;
                case "Stop" or "StopFailure" or "Interrupt":
                    _outstanding = name == "Interrupt" ? 0 : Math.Max(0, _outstanding - 1);
                    // The turn that asked is over, however its questions were answered. An interruption ends its sub-agents too.
                    foreach (var asked in _questions.Concat(_closed).Where(asked => name == "Interrupt" || asked.About.Owner is null).ToArray()) Settle(asked, "uncertain", "not_confirmed", output);
                    foreach (var ended in _calls.Where(call => name == "Interrupt" || call.Value.Owner is null).Select(static call => call.Key).ToArray()) _calls.Remove(ended);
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

    // Whether a call can be the one of a question that has none: it is of no other, and Chat answered nothing about it.
    private bool IsFree(string call) => !_attempted.Contains(call) && !_questions.Exists(asked => asked.Call == call) && !_closed.Exists(asked => asked.Call == call);

    private static void Bind(Question question, string call)
    {
        question.Call = call;
        // An answer is remembered by the name of its call.
        if (call.Length <= 128) (question.Shown, question.Input, question.Labels) = question.Offer;
    }

    // Whether Chat has something to press for a question.
    private bool IsOffered(Question question) => question is { Shown: not null, Answer: null, Call: { } call } && _attempted.Count < MaximumAnswers && !_attempted.Contains(call);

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
        if (session.Length <= 128 && _retired.Count < MaximumRetired) _retired.Add(session);
    }

    // The session that was left before is the one Console shows.
    private void Resume(ClaudeOutput output)
    {
        if (_contested is not { } back) return;
        Close(output, "resumed");
        (_contested, _unsure) = (null, false);
        if (_session is not null) Retire(_session);
        _retired.Remove(back.Session);
        (_session, _path, _announced, Recorded) = (back.Session, back.Path, true, true);
        (Folder, _model) = (back.Folder ?? Folder, back.Model ?? _model);
        Open(output);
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
    private (bool Busy, bool Asking, string? Question, bool Offered) Shown() => (Busy, Asking, _questions.Count > 0 ? _questions[0].Id : null, _questions.Count > 0 && IsOffered(_questions[0]));

    private static string Mark(JsonElement hook)
        => hook.TryGetProperty("tool_input", out var input) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(input.GetRawText()))) : string.Empty;

    // A call ended, so the question about it is over. Whether the tool was allowed says whose answer Claude Code took;
    // its transcript says so itself, and is read first. For a choice, that it was answered does not say with what.
    private void Settle(string? call, bool? allowed, ClaudeOutput output, bool? byHook = null, JsonElement chosen = default)
    {
        if (call is null) return;
        _calls.Remove(call);
        if ((_questions.Find(asked => asked.Call == call) ?? _closed.Find(asked => asked.Call == call)) is not { } over) return;
        if (over is { Answer: { } answer, Given: not null })
        {
            bool? taken = allowed is null ? null : allowed == answer.Allows;
            // That the hook was believed does not say what was chosen.
            if (allowed == true && answer.Label is { } label) taken = Chosen(chosen, over.Shown!["text"]!.GetValue<string>()) is { } said ? said == label : null;
            if (byHook == false) taken = false;
            // Something else may still say it.
            if (taken is null && allowed == true && !over.Told) { Leave(over, output); return; }
            Settle(over, taken switch { true => "answered", false => "refused", null => "uncertain" }, taken switch { true => null, false => "answered_in_console", null => "not_confirmed" }, output);
        }
        else Settle(over, "refused", "answered_in_console", output);
    }

    // A question is over: its hook is let go, and an answer of Chat is told what came of it.
    private void Settle(Question question, string status, string? reason, ClaudeOutput output)
    {
        if (!_closed.Remove(question))
        {
            if (!_questions.Remove(question)) return;
            output.Settled.Add(question.Id);
        }
        if (question is { Answer: { } answer, Told: false }) output.Results.Add((answer.Command, Outcome(status, reason)));
    }

    // Console no longer asks, and nothing said yet whose answer was taken: there is nothing to press, and what comes of
    // the answer is still waited for.
    private void Leave(Question question, ClaudeOutput output)
    {
        if (!_questions.Remove(question)) return;
        output.Settled.Add(question.Id);
        if (!question.Told) _closed.Add(question);
    }

    // What a tool that asked one question says that question was answered.
    private static string? Chosen(JsonElement response, string question)
        => response.ValueKind == JsonValueKind.Object && response.TryGetProperty("answers", out var answers) && answers.ValueKind == JsonValueKind.Object
            && answers.EnumerateObject().ToArray() is [{ Value.ValueKind: JsonValueKind.String } only] && only.Name == question ? only.Value.GetString() : null;

    /// <summary>
    /// What a look at the terminal found. A question can end without a word (it was turned down in Console, or what
    /// it allowed runs for long); Console then shows the editor of Claude Code in its place. Only the question Console
    /// asks can end so, and only once it was seen there: those behind it, and one that was not drawn yet, stay.
    /// </summary>
    /// <param name="editor">Whether the terminal shows the editor of Claude Code.</param>
    /// <param name="output">What the link then does.</param>
    internal void Looked(bool editor, ClaudeOutput output)
    {
        var before = Shown();
        if (_questions.Count > 0)
        {
            var question = _questions[0];
            question.Seen |= !editor;
            question.Looks = editor && question.Seen ? question.Looks + 1 : 0;
            // It no longer stands in Console. The user can have been faster there than the answer of Chat.
            if (question.Looks >= (question.Given is not null ? LooksAfterAnswer : LooksWithoutQuestion))
            {
                if (question.Given is not null) Leave(question, output);
                else Settle(question, "refused", "answered_in_console", output);
            }
        }
        if (_open && before != Shown()) State(output);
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
            var (labels, descriptions) = (new List<string>(), new List<string>());
            foreach (var option in options.EnumerateArray())
            {
                if (Text(option, "label") is not { Length: > 0 and <= TerminalAgent.MaximumOptionText } label || labels.Exists(known => TerminalAgent.LooksSame(known, label))) return (null, null, []);
                if ((Text(option, "description") ?? string.Empty) is var description && description.Length > TerminalAgent.MaximumOptionText) return (null, null, []);
                labels.Add(label);
                descriptions.Add(description);
            }
            var heading = Text(one, "header") ?? string.Empty;
            return labels.Count is 0 or > TerminalAgent.MaximumOptions || asked.Length > TerminalAgent.MaximumQuestionText || heading.Length > TerminalAgent.MaximumOptionText ? (null, null, [])
                : (new JsonObject { ["id"] = question, ["kind"] = "choice", ["title"] = heading, ["text"] = asked, ["options"] = Options(labels, descriptions) }, input.GetRawText(), labels);
        }
        // A plan to approve has its own screen, with more than yes and no; an action Chat cannot show whole is approved where it can be read.
        return tool is "ExitPlanMode" or "" || Whole(input, "command") is not { } text ? (null, null, [])
            : (new JsonObject { ["id"] = question, ["kind"] = "permission", ["title"] = tool, ["text"] = text }, null, []);
    }

    /// <summary>The options of a choice, each named by its place.</summary>
    /// <param name="labels">What each says.</param>
    /// <param name="descriptions">What each means, in the same order; empty for none.</param>
    internal static JsonArray Options(IReadOnlyList<string> labels, IReadOnlyList<string> descriptions)
        => new([.. labels.Select((label, index) => (JsonNode)new JsonObject { ["id"] = "o" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), ["label"] = label, ["description"] = descriptions[index] })]);

    /// <summary>The place an option names, or -1.</summary>
    internal static int OptionAt(string id, int count)
        => id.Length > 1 && id[0] == 'o' && int.TryParse(id.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index < count ? index : -1;

    /// <summary>
    /// Everything a tool is asked to do, for someone who decides whether it may: the command of a shell first, after
    /// a dollar, then every other field by its name. The lines that follow the first one of a value are set in, so
    /// that no value looks like another field. Null when there is nothing, too much to show whole, or something that
    /// cannot be seen: two calls that are shown alike are alike.
    /// </summary>
    /// <param name="input">What the tool is given.</param>
    /// <param name="shell">The one name an agent gives the command of its shell: only that field goes without its name.</param>
    internal static string? Whole(JsonElement input, string shell)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        bool IsCommand(JsonProperty field) => field.Value.ValueKind == JsonValueKind.String && field.Name == shell;
        var text = new StringBuilder();
        foreach (var field in input.EnumerateObject().OrderBy(field => IsCommand(field) ? 0 : 1))
        {
            // A field can be given twice: the dollar is of the first.
            var command = text.Length == 0 && IsCommand(field);
            var value = field.Value.ValueKind == JsonValueKind.String ? Written(field.Value) : field.Value.GetRawText();
            if (value is null || text.Length + value.Length > TerminalAgent.MaximumQuestionText || TerminalAgent.HasHidden(value) || !field.Name.All(static letter => char.IsAsciiLetterOrDigit(letter) || letter is '_' or '-' or '.')) return null;
            var plain = field.Value.ValueKind == JsonValueKind.String && !command;
            // A text that reads as a number, a list or nothing is told from one by its quotes.
            if (plain && (value.Length == 0 || value != value.Trim() || value[0] is '"' or '{' or '[' or '-' || char.IsAsciiDigit(value[0]) || value is "true" or "false" or "null")) value = "\"" + value + "\"";
            text.Append(text.Length > 0 ? "\n" : string.Empty).Append(command ? "$ " : field.Name + ":" + (value.Contains('\n', StringComparison.Ordinal) ? "\n  " : " "))
                .Append(value.Replace("\n", "\n  ", StringComparison.Ordinal));
        }
        return text.Length == 0 || text.Length > TerminalAgent.MaximumQuestionText || text.ToString().Trim() == "$" ? null : text.ToString();
    }

    /// <summary>A request the link held was let go without an answer: Claude Code no longer waits for it.</summary>
    internal void Answered(string question, ClaudeOutput output)
    {
        if (_questions.Find(asked => asked.Id == question) is not { } over) return;
        Settle(over, "refused", "not_asked", output);
        if (_open) State(output);
    }

    /// <summary>
    /// The hook of a question is answered with what the user chose in Chat. That Claude Code did what it says is
    /// told later: by its transcript, by the tool that ran, or by Console, where the question is gone.
    /// </summary>
    /// <param name="question">The question.</param>
    /// <param name="given">Whether Claude Code was still there to take it.</param>
    /// <param name="output">What the link then does.</param>
    internal void Given(string question, bool given, ClaudeOutput output)
    {
        if (_questions.Find(asked => asked.Id == question) is not { } about) return;
        if (given) (about.Given, about.Looks) = (_milliseconds(), 0);
        else
        {
            Settle(about, "uncertain", "not_taken", output);
            if (_open) State(output);
        }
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
        _ahead.Clear();
        // What is shown since the conversation was opened may be at the end of its record already, and what is recorded
        // of the turn that goes on may be shown later.
        for (var index = entries.Count - 1; index >= 0 && entries[index]!["role"]!.GetValue<string>() != "user"; index--)
        {
            if (entries[index]!["role"]!.GetValue<string>() != "assistant") continue;
            var text = entries[index]!["text"]!.GetValue<string>();
            if (Pair(text, exactly: true) is { } live) entries[index]!["live"] = live;
            else if (_ahead.Count < MaximumAhead && !_writing.Values.Any(writing => writing.Recorded && Same(writing.Text.ToString(), text))) _ahead.Insert(0, text);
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
            // Which session Console shows by now is not known.
            if (_changing > 0) { output.Results.Add((id, Refused("changing"))); return; }
            Answer(id, Text(command, "question") ?? string.Empty, Text(command, "answer") ?? string.Empty, output);
            return;
        }
        if (Text(command, "type") != "send") { output.Results.Add((id, new JsonObject { ["status"] = "unavailable" })); return; }
        if (TypedMessage.Plain(Text(command, "text") ?? string.Empty) is not { } text) { output.Results.Add((id, Refused("control_characters"))); return; }
        if (text.Trim().Length == 0) { output.Results.Add((id, Refused("empty"))); return; }
        if (_questions.Count > 0) { output.Results.Add((id, Refused("asking"))); return; }
        if (_coming + _changing > 0) { output.Results.Add((id, Refused("changing"))); return; }
        if (_sending is not null) { output.Results.Add((id, Refused("busy"))); return; }
        // Without it, the lines of a message would be typed, and each would be sent on its own.
        if (!pastes) { output.Results.Add((id, Refused("not_ready"))); return; }
        // A command of the interface (its menus, its settings) runs in Console: it is put there, not sent.
        output.Typed = _sending = new TypedMessage(id, text, enter: CommandOf(text) is not { } named || commands.Contains(named), Busy, _milliseconds);
    }

    // The answer the user chose in Chat is what the hook of the question is answered with. Claude Code then closes
    // the same question in Console. The link says what came of it, once the hook was answered.
    private void Answer(string command, string question, string answer, ClaudeOutput output)
    {
        if (_questions.Count == 0 || _questions[0].Id != question || _questions[0].Shown is not { } shown || !IsOffered(_questions[0])) { output.Results.Add((command, Refused("not_asked"))); return; }
        JsonObject decision;
        string? label = null;
        if (_questions[0].Input is { } given)
        {
            if (OptionAt(answer, _questions[0].Labels.Count) is var chosen && chosen < 0) { output.Results.Add((command, Refused("invalid"))); return; }
            if (JsonNode.Parse(given) is not JsonObject input) { output.Results.Add((command, Refused("unreadable"))); return; }
            label = _questions[0].Labels[chosen];
            input["answers"] = new JsonObject { [shown["text"]!.GetValue<string>()] = label };
            decision = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input };
        }
        else if (answer == "allow") decision = new JsonObject { ["behavior"] = "allow" };
        else if (answer == "deny") decision = new JsonObject { ["behavior"] = "deny", ["message"] = Denial };
        else { output.Results.Add((command, Refused("invalid"))); return; }
        // One answer: from here on Chat has nothing to press for it, whatever becomes of it.
        // Whoever passes an answer on has just seen that Console shows no editor: it asks this.
        (_questions[0].Answer, _questions[0].Looks, _questions[0].Seen) = ((command, answer != "deny", label), 0, true);
        _attempted.Add(_questions[0].Call!);
        output.Decisions.Add((question, decision));
        State(output);
    }

    /// <summary>Whether a message is still on its way: it is not once anything was answered for it.</summary>
    internal bool Sends(string command) => _sending?.Command == command;

    /// <summary>Enter was pressed after the message on its way.</summary>
    internal void Entered()
    {
        _sending?.ClaimPaste();
        _sending?.ClaimEnter();
    }

    /// <summary>What came of the message on its way.</summary>
    internal void End(string status, string? reason, ClaudeOutput output)
    {
        if (_sending is not { } sent) return;
        _sending = null;
        sent.Finish();
        output.Results.Add((sent.Command, Outcome(status, reason)));
    }

    private static JsonObject Outcome(string status, string? reason)
    {
        var result = new JsonObject { ["status"] = status };
        if (reason is not null) result["reason"] = reason;
        return result;
    }

    /// <summary>Lets go of what waited too long.</summary>
    internal void Tick(ClaudeOutput output)
    {
        // Enter was pressed, and nobody knows whether it sent the text.
        if (_sending?.IsLate(_milliseconds()) == true) End("uncertain", "not_confirmed", output);
        // The hook was given an answer, and nothing said what came of it: the question still stands in Console, or the
        // tool runs for long.
        foreach (var question in _questions.Concat(_closed).ToArray())
        {
            if (question is not { Answer: { } answer, Given: { } given, Told: false } || _milliseconds() - given <= TypedMessage.Patience) continue;
            output.Results.Add((answer.Command, Outcome("uncertain", _closed.Remove(question) ? "not_reported" : "not_confirmed")));
            question.Told = true;
        }
    }

    /// <summary>
    /// The name of the command a message is, when it is one: a slash, a name, and what follows, on the same line or on
    /// others. Claude Code runs <c>/clear</c> also when a line of text follows it.
    /// </summary>
    internal static string? CommandOf(string text)
    {
        // What is not seen before a slash can be left out by the agent.
        var start = 0;
        while (start < text.Length && (char.IsWhiteSpace(text[start]) || TerminalAgent.Hidden(text[start]))) start++;
        var line = text[start..].TrimEnd();
        if (line.Length < 2 || line[0] != '/') return null;
        var end = 1;
        while (end < line.Length && !char.IsWhiteSpace(line[end])) end++;
        var name = string.Concat(line[1..end].Where(static letter => !TerminalAgent.Hidden(letter)));
        return name.Length > 0 && name.All(static letter => char.IsLetterOrDigit(letter) || letter is '-' or '_' or ':' or '.') ? name : null;
    }

    /// <summary>
    /// Whether what an agent says it was told is a message: the same text, but for its line ends and the blanks after
    /// it, which an agent leaves out. Those before it are left out by Antigravity, and by Claude Code in a message it
    /// keeps for later.
    /// </summary>
    internal static bool IsMessage(string said, string message, bool leavesOutFirst)
    {
        var text = said.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').AsSpan().TrimEnd();
        return text.SequenceEqual(message.AsSpan().TrimEnd()) || (leavesOutFirst && text.SequenceEqual(message.AsSpan().Trim()));
    }

    /// <summary>Whether two texts read the same, whatever their blanks and their line ends.</summary>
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
        if (_sending is { } sent)
        {
            var pasted = sent.Finish();
            End(pasted ? "uncertain" : "refused", pasted ? "changed" : "stale", output);
        }
        foreach (var question in _questions.Concat(_closed).ToArray()) Settle(question, question.Given is null ? "refused" : "uncertain", question.Given is null ? "stale" : "changed", output);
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
        if (_questions.Count > 0 && _questions[0].Shown is { } shown && IsOffered(_questions[0])) state["question"] = shown.DeepClone();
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
        try { Entries(document.RootElement, entries, fresh, output); }
        // A text that is no text (half of a letter) is in no row; the lines after it are.
        catch (InvalidOperationException) { }
        finally { document.Dispose(); }
    }

    private void Entries(JsonElement root, JsonArray entries, bool fresh, ClaudeOutput? output)
    {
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
                        if (output is not null) Decided(call, root, Flag(part, "is_error"), answered, output);
                        else _calls.Remove(call);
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

    // The result of a call: the transcript says beside it who decided whether the tool may run, and how.
    private void Decided(string call, JsonElement line, bool failed, string result, ClaudeOutput output)
    {
        var decided = line.TryGetProperty("permissionDecision", out var decision) ? decision : default;
        var allowed = Text(decided, "decision") is { } word ? word == "accept" : !failed ? true : result == Denial ? false : (bool?)null;
        Settle(call, allowed, output, Text(decided, "source") is { } source ? source == "hook" : null, line.TryGetProperty("toolUseResult", out var told) ? told : default);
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
            var id = start + opening.Length;
            var named = id;
            while (named < text.Length && named - id < 16 && char.IsAsciiHexDigitLower(text[named])) named++;
            var closing = "\n</pasted_content id=\"" + text[id..named] + "\">";
            // Only lines of exactly this form are taken out: what the user wrote about such a line stays.
            var end = named > id && (start == 0 || text[start - 1] == '\n') && string.CompareOrdinal(text, named, "\">\n", 0, 3) == 0 ? text.IndexOf(closing, named + 2, StringComparison.Ordinal) : -1;
            if (end < 0 || (end + closing.Length < text.Length && text[end + closing.Length] != '\n'))
            {
                plain.Append(text, read, id - read);
                read = id;
                continue;
            }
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
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? Written(value) : null;

    /// <summary>A text of JSON, or null for one that holds half of a letter and is no text.</summary>
    internal static string? Written(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }
}
