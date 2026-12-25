using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What reading one update of Antigravity CLI, or starting one command, makes the link do.</summary>
internal sealed class AntigravityOutput
{
    /// <summary>What the conversation became, in the words every agent reports to the host with.</summary>
    public List<JsonObject> Events { get; } = [];
    /// <summary>Answers to commands of the host, by the identifier of the command.</summary>
    public List<(string Command, JsonObject Result)> Results { get; } = [];
    /// <summary>What is typed in the terminal: a text, pasted, and whether Enter follows it.</summary>
    public List<(string Text, bool Enter)> Typed { get; } = [];
    /// <summary>Answers to questions of the agent, each with the command that gave it: the body of the call that answers.</summary>
    public List<(string Command, JsonObject Interaction)> Interactions { get; } = [];
}

/// <summary>
/// What the host understands of a running Antigravity CLI (<c>agy</c>): the state of the conversation its interface
/// shows, as the server inside that same process streams it (<c>StreamAgentStateUpdates</c>). It holds no connection:
/// the link gives it each update and carries out what it answers.
/// <para>
/// A conversation is a list of steps, each told again as a whole when it changes. A step that is done is the record;
/// one that is being generated is a message being written; one that waits is a question.
/// </para>
/// <para>
/// A message of Chat is pasted in the terminal, as the user would type it, so that it is taken with the model, the
/// mode and the permissions the interface shows. It counts as delivered when its step appears.
/// </para>
/// <para>
/// A version of the program the server was not run with is read from what the program documents instead: the state
/// it tells a command of its settings (<see cref="Told"/>) and the transcript it writes, one line for each step that
/// is done (<see cref="Lines"/>). That tells no text while it is written and nothing of what a question asks.
/// </para>
/// </summary>
internal sealed class AntigravityConversation
{
    /// <summary>How long, in milliseconds, the agent is given to show a pasted message as a step.</summary>
    internal const int SubmitPatience = 8_000;
    /// <summary>The most steps that are kept for the record.</summary>
    internal const int MaximumSteps = TerminalAgent.MaximumRows;
    private const int MaximumText = 256 * 1024, MaximumToolText = 16 * 1024;
    private const string Done = "CORTEX_STEP_STATUS_DONE", Waiting = "CORTEX_STEP_STATUS_WAITING";

    private sealed class Step
    {
        public long Live;
        public bool Started, Recorded, Told;
        public JsonObject? Entry;
    }

    private sealed record Asked(int Index, JsonObject Shown, string? Question, Dictionary<string, string> Options);

    private readonly Func<long> _milliseconds;
    private readonly SortedDictionary<int, Step> _steps = [];
    private readonly List<Asked> _questions = [];
    private string? _conversation, _trajectory;
    private long _epoch, _live;
    private bool _open, _busy, _loaded, _cut, _pending;
    private string? _transcript;
    private readonly Queue<string> _called = [];
    private (string Command, int Count)? _reading;
    private (string Command, string Text, long At, int From, bool Busy, bool IsCommand, bool Entered)? _sending;

    /// <summary>Creates the reader of one launch.</summary>
    /// <param name="milliseconds">The clock, in milliseconds since 1970.</param>
    internal AntigravityConversation(Func<long> milliseconds)
    {
        ArgumentNullException.ThrowIfNull(milliseconds);
        _milliseconds = milliseconds;
    }

    /// <summary>The conversation the interface shows, once it has one.</summary>
    internal string? Conversation => _conversation;

    /// <summary>The transcript of the conversation the interface shows, when the program told where it writes it.</summary>
    internal string? Transcript => _transcript;

    /// <summary>The version the program said it is, once it said so.</summary>
    internal string? Version { get; private set; }

    private bool Asking => _questions.Count > 0 || _pending;

    /// <summary>
    /// The interface shows a conversation: the first one of the process, or another. Before its first prompt the
    /// interface has none, and Chat can already write: the first conversation is then the one that was open.
    /// </summary>
    /// <param name="conversation">Its identifier, or null when the program just started.</param>
    /// <param name="output">What the link then does.</param>
    internal void Shown(string? conversation, AntigravityOutput output)
    {
        if (_open && conversation == _conversation) return;
        var first = _open && _conversation is null && conversation is not null;
        if (!first)
        {
            Close(output, "changed");
            _epoch++;
            _open = true;
        }
        (_conversation, _trajectory, _loaded, _cut, _pending, _transcript) = (conversation, null, conversation is null, false, false, null);
        _steps.Clear();
        _questions.Clear();
        _called.Clear();
        if (first) Emit(output, "lost", []);
        else Emit(output, "open", new JsonObject { ["sessionId"] = conversation, ["sessionFile"] = null, ["leafId"] = null, ["busy"] = false, ["asking"] = false });
        _busy = false;
    }

    /// <summary>The program stopped answering: nothing more is known of what its interface shows.</summary>
    internal void Lost(AntigravityOutput output) => Close(output, "lost");

    /// <summary>Reads what the program says it is, in what it tells the command of its settings.</summary>
    internal void Introduced(JsonElement told) => Version = Text(told, "version") is { Length: > 0 and <= 64 } version ? version : Version;

    /// <summary>
    /// Reads the state the program tells the command of its settings, when nothing else tells it: the conversation
    /// its interface shows, where its transcript is written, whether it works and whether it waits for an answer.
    /// </summary>
    internal void Told(JsonElement told, AntigravityOutput output)
    {
        if (told.ValueKind != JsonValueKind.Object) return;
        var conversation = Text(told, "conversation_id") is { Length: > 0 and <= 128 } id ? id : null;
        // A conversation is not left for none: the program has none only before its first prompt.
        if (!_open || conversation is not null) Shown(conversation, output);
        if (conversation is not null && conversation == _conversation) _transcript = Text(told, "transcript_path") is { Length: > 0 } path && Path.IsPathFullyQualified(path) ? path : _transcript;
        var (busy, asking) = (_busy, Asking);
        _busy = Text(told, "agent_state") is "working" or "tool_use" or "reviewing";
        _pending = told.TryGetProperty("tool_confirmation_pending", out var pending) && pending.ValueKind == JsonValueKind.True;
        if (_sending is var (sent, _, _, _, _, isCommand, entered) && entered && isCommand && _busy && !busy) Delivered(sent, output);
        if (busy != _busy || asking != Asking) State(output);
    }

    /// <summary>Reads lines of the transcript of the conversation the interface shows: one for each step that is done.</summary>
    /// <param name="lines">The lines, as written.</param>
    /// <param name="record">Whether they are the transcript as it was found: the record, not something that just happened.</param>
    /// <param name="cut">Whether the transcript has more before these lines than was read.</param>
    /// <param name="output">What the link then does.</param>
    internal void Lines(IEnumerable<string> lines, bool record, bool cut, AntigravityOutput output)
    {
        if (!_open || _conversation is null) return;
        var entries = new JsonArray();
        foreach (var line in lines)
        {
            if (line.Length is 0 or > 4 * 1024 * 1024) continue;
            try
            {
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
                Line(document.RootElement, output, entries);
            }
            catch (JsonException) { }
        }
        if (record)
        {
            _cut |= cut;
            _loaded = true;
            if (_reading is var (command, count))
            {
                _reading = null;
                output.Results.Add((command, Record(count)));
            }
        }
        else if (entries.Count > 0) Emit(output, "recorded", new JsonObject { ["entries"] = entries });
    }

    // One line of the transcript: a step that is done, in the short words the program writes it with.
    private void Line(JsonElement line, AntigravityOutput output, JsonArray entries)
    {
        if (line.ValueKind != JsonValueKind.Object || !line.TryGetProperty("step_index", out var at) || at.ValueKind != JsonValueKind.Number || !at.TryGetInt32(out var index) || index < 0) return;
        if (_steps.TryGetValue(index, out var known) && known.Recorded) return;
        var type = Text(line, "type") ?? string.Empty;
        var content = Text(line, "content") ?? string.Empty;
        var id = "s" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsonObject? entry = null;
        if (type == "USER_INPUT")
        {
            var said = Requested(content);
            if (_sending is var (command, text, _, from, _, isCommand, _) && index >= from && (isCommand || Plain(said) == Plain(text))) Delivered(command, output);
            if (said.Trim().Length > 0) entry = Entry(id, "user", said, Text(line, "created_at"));
        }
        else if (type == "PLANNER_RESPONSE")
        {
            // The tools an answer calls are named here, and their results follow in the same order.
            if (line.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    if (_called.Count < 64) _called.Enqueue(Text(call, "name") ?? string.Empty);
                }
            }
            if (content.Length > 0) entry = Entry(id, "assistant", content, Text(line, "created_at"));
        }
        else if (type == "ERROR_MESSAGE")
        {
            if (content.Length > 0) entry = Entry(id, "assistant", content, Text(line, "created_at"));
        }
        else if (Text(line, "source") == "MODEL")
        {
            var failed = Text(line, "status") != "DONE";
            entry = Entry(id, "toolResult", Clip((failed ? Text(line, "error") : null) ?? content, MaximumToolText), Text(line, "created_at"));
            entry["toolCallId"] = id;
            entry["toolName"] = _called.TryDequeue(out var name) && name.Length > 0 ? name : type.ToLowerInvariant();
            entry["isError"] = failed;
        }
        if (entry is null) return;
        if (known is null)
        {
            known = _steps[index] = new Step();
            while (_steps.Count > MaximumSteps)
            {
                _steps.Remove(_steps.First().Key);
                _cut = true;
            }
        }
        known.Recorded = true;
        known.Entry = entry;
        entries.Add(entry.DeepClone());
    }

    // What the user wrote, without what the program adds around it for the model.
    private static string Requested(string content)
    {
        const string open = "<USER_REQUEST>\n", close = "\n</USER_REQUEST>";
        var start = content.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return content;
        var end = content.IndexOf(close, start + open.Length, StringComparison.Ordinal);
        return end < 0 ? content[(start + open.Length)..] : content[(start + open.Length)..end];
    }

    /// <summary>Reads one update of the stream of a conversation.</summary>
    internal void Update(string conversation, JsonElement message, AntigravityOutput output)
    {
        if (!_open || conversation != _conversation || !message.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object) return;
        _trajectory = Text(update, "trajectoryId") ?? _trajectory;
        var (busy, asking, question) = (_busy, Asking, _questions.Count > 0 ? _questions[0].Index : -1);
        if (Text(update, "status") is { } status) _busy = status == "CASCADE_RUN_STATUS_RUNNING";
        var first = !_loaded;
        var entries = new JsonArray();
        if (update.TryGetProperty("mainTrajectoryUpdate", out var main) && main.TryGetProperty("stepsUpdate", out var steps) && steps.ValueKind == JsonValueKind.Object
            && steps.TryGetProperty("indices", out var indices) && indices.ValueKind == JsonValueKind.Array && steps.TryGetProperty("steps", out var given) && given.ValueKind == JsonValueKind.Array
            && indices.GetArrayLength() == given.GetArrayLength())
        {
            var at = 0;
            foreach (var step in given.EnumerateArray())
            {
                var index = indices[at++];
                if (index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var number) && number >= 0) Read(number, step, output, entries, live: !first);
            }
        }
        if (first)
        {
            // The first update is the conversation as it is: the record, not something that just happened.
            _loaded = true;
            if (_reading is var (command, count))
            {
                _reading = null;
                output.Results.Add((command, Record(count)));
            }
        }
        else if (entries.Count > 0) Emit(output, "recorded", new JsonObject { ["entries"] = entries });
        if (_sending is var (sent, _, _, _, _, isCommand, entered) && entered && isCommand && _busy && !busy) Delivered(sent, output);
        if (busy != _busy || asking != Asking || question != (_questions.Count > 0 ? _questions[0].Index : -1)) State(output);
    }

    // Reads one step. One of the first update is told to nobody: it is the record, which the host asks for.
    private void Read(int index, JsonElement step, AntigravityOutput output, JsonArray entries, bool live)
    {
        if (!_steps.TryGetValue(index, out var known))
        {
            known = _steps[index] = new Step();
            while (_steps.Count > MaximumSteps)
            {
                _steps.Remove(_steps.First().Key);
                _cut = true;
            }
        }
        var type = Text(step, "type") ?? string.Empty;
        var status = Text(step, "status") ?? string.Empty;
        var ended = status is Done or "CORTEX_STEP_STATUS_ERROR" or "CORTEX_STEP_STATUS_CANCELED";
        var id = "s" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var metadata = step.TryGetProperty("metadata", out var given) ? given : default;
        var time = Text(metadata, "completedAt") ?? Text(metadata, "createdAt");
        // A question: a step that waits for the user, with what it asks.
        _questions.RemoveAll(asked => asked.Index == index);
        if (status == Waiting && step.TryGetProperty("requestedInteraction", out var interaction) && interaction.ValueKind == JsonValueKind.Object && _questions.Count < 64)
        {
            _questions.Add(Question(index, id, step, interaction));
            _questions.Sort(static (left, right) => left.Index.CompareTo(right.Index));
        }
        if (known.Recorded) return;
        JsonObject? entry = null;
        if (type == "CORTEX_STEP_TYPE_USER_INPUT")
        {
            if (!step.TryGetProperty("userInput", out var input)) return;
            var said = Text(input, "userResponse") ?? Said(input);
            if (_sending is var (command, text, _, from, _, isCommand, _) && index >= from && (isCommand || Plain(said) == Plain(text))) Delivered(command, output);
            if (ended && said.Trim().Length > 0) entry = Entry(id, "user", said, time);
        }
        else if (type == "CORTEX_STEP_TYPE_PLANNER_RESPONSE")
        {
            var answer = step.TryGetProperty("plannerResponse", out var response) ? Text(response, "modifiedResponse") ?? Text(response, "response") ?? string.Empty : string.Empty;
            if (ended)
            {
                if (answer.Length > 0)
                {
                    entry = Entry(id, "assistant", answer, time);
                    if (known.Started) entry["live"] = known.Live;
                }
                else if (known.Started) Emit(output, "message_discard", new JsonObject { ["live"] = known.Live });
            }
            else if (answer.Length > 0 && live)
            {
                if (!known.Started) (known.Started, known.Live) = (true, ++_live);
                Emit(output, known.Told ? "message_update" : "message_start", new JsonObject { ["live"] = known.Live, ["role"] = "assistant", ["text"] = Clip(answer, MaximumText), ["timestamp"] = _milliseconds() });
                known.Told = true;
            }
        }
        else if (type == "CORTEX_STEP_TYPE_ERROR_MESSAGE")
        {
            var error = step.TryGetProperty("errorMessage", out var message) && message.TryGetProperty("error", out var said) ? said : default;
            if (ended && (Text(error, "userErrorMessage") ?? Text(error, "shortError")) is { Length: > 0 } text) entry = Entry(id, "assistant", text, time);
        }
        else if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("toolCall", out var call) && Text(call, "id") is { Length: > 0 } callId)
        {
            var name = Text(call, "name") ?? string.Empty;
            var arguments = Clip(Arguments(step, call), MaximumToolText);
            if (ended)
            {
                var failed = status != Done;
                var result = Result(step);
                entry = Entry(id, "toolResult", Clip(result.Length == 0 ? arguments : arguments + "\n" + result, MaximumToolText), time);
                entry["toolCallId"] = callId;
                entry["toolName"] = name;
                entry["isError"] = failed;
            }
            else if (!known.Started && live)
            {
                known.Started = true;
                Emit(output, "tool_start", new JsonObject { ["toolCallId"] = callId, ["name"] = name, ["args"] = arguments });
            }
        }
        if (entry is null) return;
        known.Recorded = true;
        known.Entry = entry;
        entries.Add(entry.DeepClone());
    }

    // What a step asks, in words Chat can show, when one answer settles it; without them it is answered in Console.
    private static Asked Question(int index, string id, JsonElement step, JsonElement interaction)
    {
        var none = new Asked(index, [], null, []);
        if (interaction.TryGetProperty("permission", out var permission) && permission.ValueKind == JsonValueKind.Object)
        {
            var resource = permission.TryGetProperty("resource", out var given) ? given : default;
            var tool = step.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("toolCall", out var call) ? Text(call, "name") : null;
            return new Asked(index, new JsonObject { ["id"] = id, ["kind"] = "permission", ["title"] = tool ?? Text(resource, "action") ?? string.Empty,
                ["text"] = Clip(Text(resource, "target") ?? Text(permission, "actionDescription") ?? string.Empty, TerminalAgent.MaximumQuestionText) }, null, []);
        }
        if (interaction.TryGetProperty("askQuestion", out var ask) && ask.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array && questions.GetArrayLength() == 1
            && Text(questions[0], "question") is { Length: > 0 } question && questions[0].TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            var labels = new JsonArray();
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var option in options.EnumerateArray())
            {
                if (Text(option, "id") is { Length: > 0 } optionId && Text(option, "text") is { Length: > 0 } label && ids.TryAdd(label, optionId)) labels.Add(label);
            }
            if (labels.Count is > 0 and <= TerminalAgent.MaximumOptions && labels.Count == options.GetArrayLength())
                return new Asked(index, new JsonObject { ["id"] = id, ["kind"] = "choice", ["title"] = string.Empty, ["text"] = question, ["options"] = labels }, question, ids);
        }
        return none;
    }

    /// <summary>Starts a command of the host that the link does not answer by itself.</summary>
    /// <param name="command">The command.</param>
    /// <param name="pastes">Whether the terminal tells the program a paste from typing.</param>
    /// <param name="commands">The names of the commands the agent runs from a message, as it lists them.</param>
    /// <param name="output">What the link then does.</param>
    internal void Begin(JsonElement command, bool pastes, IReadOnlySet<string> commands, AntigravityOutput output)
    {
        if (Text(command, "id") is not { } id) return;
        var epoch = command.TryGetProperty("epoch", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : -1;
        if (!_open || epoch != _epoch) { output.Results.Add((id, Refused("stale"))); return; }
        switch (Text(command, "type"))
        {
            case "branch":
                var count = command.TryGetProperty("count", out var asked) && asked.ValueKind == JsonValueKind.Number && asked.TryGetInt32(out var rows) ? Math.Clamp(rows, 1, MaximumSteps) : TerminalAgent.MaximumLoadedRows;
                // The record is the first update of the stream: the answer waits for it.
                if (_loaded) output.Results.Add((id, Record(count)));
                else
                {
                    if (_reading is var (waiting, _)) output.Results.Add((waiting, new JsonObject { ["status"] = "failed", ["reason"] = "superseded" }));
                    _reading = (id, count);
                }
                return;
            case "answer":
                Answer(id, Text(command, "question") ?? string.Empty, Text(command, "answer") ?? string.Empty, output);
                return;
            case "send":
                break;
            default:
                output.Results.Add((id, new JsonObject { ["status"] = "unavailable" }));
                return;
        }
        var text = Text(command, "text") ?? string.Empty;
        if (text.Trim().Length == 0) { output.Results.Add((id, Refused("empty"))); return; }
        if (Asking) { output.Results.Add((id, Refused("asking"))); return; }
        if (_sending is not null) { output.Results.Add((id, Refused("busy"))); return; }
        if (!pastes) { output.Results.Add((id, Refused("not_ready"))); return; }
        var pasted = text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r').Replace("\u001b", string.Empty, StringComparison.Ordinal);
        var named = ClaudeConversation.CommandOf(text);
        if (named is not null && !commands.Contains(named))
        {
            // A command of the interface runs in Console: it is put there, not sent.
            output.Typed.Add((pasted, false));
            output.Results.Add((id, new JsonObject { ["status"] = "console" }));
            return;
        }
        _sending = (id, text, _milliseconds(), _steps.Count == 0 ? 0 : _steps.Last().Key + 1, _busy, named is not null, false);
        output.Typed.Add((pasted, true));
    }

    /// <summary>Enter was pressed after the message: the interface took it, to run it now or after what the agent does.</summary>
    internal void Entered(AntigravityOutput output)
    {
        if (_sending is not var (command, text, at, from, busy, isCommand, _)) return;
        // While it works, the interface keeps what is typed for after the answer, and shows no step until then.
        if (busy) { _sending = null; output.Results.Add((command, new JsonObject { ["status"] = "queued" })); }
        else _sending = (command, text, at, from, busy, isCommand, true);
    }

    /// <summary>The message was not sent: the terminal did not take it, or showed no place to type it and Enter was not pressed.</summary>
    internal void NotTyped(string reason, AntigravityOutput output)
    {
        if (_sending is not var (command, _, _, _, _, _, _)) return;
        _sending = null;
        output.Results.Add((command, Refused(reason)));
    }

    /// <summary>Lets go of what waited too long.</summary>
    internal void Tick(AntigravityOutput output)
    {
        if (_sending is var (command, _, at, _, _, _, _) && _milliseconds() - at > SubmitPatience)
        {
            _sending = null;
            output.Results.Add((command, new JsonObject { ["status"] = "uncertain", ["reason"] = "pasted_not_submitted" }));
        }
    }

    /// <summary>The call that answers a question did not go through: the question is still asked, in Console too.</summary>
    internal void NotAnswered(string command, AntigravityOutput output) => output.Results.Add((command, Refused("not_answered")));

    /// <summary>The call that answers a question went through.</summary>
    internal void WasAnswered(string command, AntigravityOutput output) => output.Results.Add((command, new JsonObject { ["status"] = "answered" }));

    // The body of the call that answers a question. One that is not exactly what the agent expects is read as a
    // refusal, so it is built from what the step said and nothing else.
    private void Answer(string command, string question, string answer, AntigravityOutput output)
    {
        if (_questions.Count == 0 || _questions[0].Shown["id"]?.GetValue<string>() != question || _trajectory is null || _conversation is null) { output.Results.Add((command, Refused("not_asked"))); return; }
        var asked = _questions[0];
        var interaction = new JsonObject { ["trajectoryId"] = _trajectory, ["stepIndex"] = asked.Index };
        if (asked.Question is not null)
        {
            if (!asked.Options.TryGetValue(answer, out var option)) { output.Results.Add((command, Refused("invalid"))); return; }
            interaction["askQuestion"] = new JsonObject { ["responses"] = new JsonArray(new JsonObject { ["question"] = asked.Question, ["selectedOptionIds"] = new JsonArray(option) }) };
        }
        else if (answer == "allow") interaction["permission"] = new JsonObject { ["allow"] = true };
        else if (answer == "deny") interaction["permission"] = new JsonObject { ["allow"] = false, ["userDenyInstruction"] = "The user denied this in CodeAlta." };
        else { output.Results.Add((command, Refused("invalid"))); return; }
        output.Interactions.Add((command, new JsonObject { ["cascadeId"] = _conversation, ["interaction"] = interaction }));
    }

    private void Delivered(string command, AntigravityOutput output)
    {
        if (_sending is not var (sending, _, _, _, _, _, _) || sending != command) return;
        _sending = null;
        output.Results.Add((command, new JsonObject { ["status"] = "delivered" }));
    }

    private JsonObject Record(int count)
    {
        var entries = new JsonArray();
        var recorded = _steps.Values.Where(static step => step.Recorded && step.Entry is not null).Select(static step => step.Entry!).ToArray();
        foreach (var entry in recorded.Skip(Math.Max(0, recorded.Length - count))) entries.Add(entry.DeepClone());
        return new JsonObject { ["status"] = "ok", ["entries"] = entries, ["more"] = _cut || recorded.Length > count };
    }

    private void Close(AntigravityOutput output, string reason)
    {
        if (_sending is var (command, _, _, _, _, _, _))
        {
            output.Results.Add((command, new JsonObject { ["status"] = "uncertain", ["reason"] = "changed" }));
            _sending = null;
        }
        if (_reading is var (reading, _))
        {
            output.Results.Add((reading, new JsonObject { ["status"] = "failed", ["reason"] = "changed" }));
            _reading = null;
        }
        if (_open) Emit(output, "closing", new JsonObject { ["reason"] = reason });
        _open = false;
    }

    private void State(AntigravityOutput output)
    {
        var state = new JsonObject { ["busy"] = _busy, ["asking"] = Asking };
        if (_questions.Count > 0 && _questions[0].Shown.Count > 0) state["question"] = _questions[0].Shown.DeepClone();
        Emit(output, "state", state);
    }

    private static string Said(JsonElement input)
    {
        var text = new StringBuilder();
        if (input.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (Text(item, "text") is { } piece) text.Append(piece);
                else if (item.TryGetProperty("item", out var inner) && inner.TryGetProperty("slashCommand", out var command) && command.TryGetProperty("info", out var info) && Text(info, "name") is { } name) text.Append('/').Append(name);
            }
        }
        return text.ToString();
    }

    // What a tool is asked, in the words the user knows it by.
    private static string Arguments(JsonElement step, JsonElement call)
    {
        if (step.TryGetProperty("runCommand", out var run) && (Text(run, "commandLine") ?? Text(run, "proposedCommandLine")) is { Length: > 0 } line) return line;
        if (Text(call, "argumentsJson") is not { Length: > 0 } json) return string.Empty;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in (ReadOnlySpan<string>)["CommandLine", "commandLine", "command", "AbsolutePath", "TargetFile", "path", "file_path", "Query", "query", "Url", "url"])
                {
                    if (Text(document.RootElement, name) is { Length: > 0 } value) return value;
                }
            }
        }
        catch (JsonException) { }
        return json;
    }

    private static string Result(JsonElement step)
    {
        if (step.TryGetProperty("error", out var error) && (Text(error, "shortError") ?? Text(error, "fullError")) is { Length: > 0 } failed) return failed;
        if (step.TryGetProperty("runCommand", out var run) && run.TryGetProperty("combinedOutput", out var combined) && Text(combined, "full") is { } full) return full.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        return string.Empty;
    }

    private static JsonObject Entry(string id, string role, string text, string? timestamp)
    {
        var entry = new JsonObject { ["id"] = id, ["role"] = role, ["text"] = Clip(text, MaximumText) };
        if (timestamp is not null) entry["timestamp"] = timestamp;
        return entry;
    }

    private void Emit(AntigravityOutput output, string type, JsonObject body)
    {
        body["type"] = type;
        body["epoch"] = _epoch;
        output.Events.Add(body);
    }

    // A message as the program keeps it: what was pasted of it, whatever its line ends were.
    private static string Plain(string text)
        => text.Replace("\u001b", string.Empty, StringComparison.Ordinal).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

    private static JsonObject Refused(string reason) => new() { ["status"] = "refused", ["reason"] = reason };

    private static string Clip(string text, int maximum) => text.Length <= maximum ? text : text[..maximum];

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
