using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What reading one update of Antigravity CLI, or starting one command, makes the link do.</summary>
internal sealed class AntigravityOutput
{
    /// <summary>What the conversation became, in the words every agent reports to the host with.</summary>
    public List<JsonObject> Events { get; } = [];
    /// <summary>Answers to commands of the host, by the identifier of the command.</summary>
    public List<(string Command, JsonObject Result)> Results { get; } = [];
    /// <summary>What is typed in the terminal, when something is.</summary>
    public TypedMessage? Typed { get; set; }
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
internal sealed partial class AntigravityConversation
{
    /// <summary>The most steps that are kept for the record.</summary>
    internal const int MaximumSteps = TerminalAgent.MaximumRows;
    private const int MaximumText = 256 * 1024, MaximumToolText = 16 * 1024;
    /// <summary>The most questions Chat answers in one launch: none is forgotten, and any more are answered in Console.</summary>
    internal const int MaximumAnswers = 1024;
    // How far apart, in milliseconds, what is written at once can be dated.
    private const int TimeSlack = 2_000;
    private const string Done = "CORTEX_STEP_STATUS_DONE", Waiting = "CORTEX_STEP_STATUS_WAITING";

    private sealed class Step
    {
        public long Live;
        public bool Started, Recorded, Told;
        public JsonObject? Entry;
    }

    // A question of a step. A step can ask again, and something else: each question has a name of its own. What it is
    // (Key) names the conversation, the trajectory, the step, the call and how many answers the step took before (Before):
    // where an answer goes. It takes one answer, however what is asked is told again. What is asked (Form) is what the
    // user read: when it changes, it is asked anew. What the step says it asks (Request) comes back with what it took.
    private sealed record Asked(int Index, string Id, string Key, string Form, int Before, string Trajectory, string Call, string Request, JsonObject? Shown, string? Question, IReadOnlyList<string> Options);

    // What Chat answered a question with. It stays known for the whole launch, whatever became of it: a question that is
    // told again is not answered twice.
    private sealed class Answering(string command, bool? allows, string? option, Asked asked)
    {
        public readonly string Command = command;
        public readonly bool? Allows = allows;
        // The question the user read. The step can ask something else in the same place, which this answers nothing of.
        public readonly string Id = asked.Id;
        // How many answers the step had taken: what it took of this one is the next.
        public readonly int Before = asked.Before, Index = asked.Index;
        public readonly string Trajectory = asked.Trajectory, Call = asked.Call, Request = asked.Request;
        // Nobody asks for them once the host was told.
        public string? Option = option, Question = asked.Question;
        // When the server took the call; what the step then said of it; whether the host was told.
        public long? Taken;
        public (string Status, string? Reason)? Outcome;
        public bool Told { get; private set; }
        public void Tell() => (Told, Option, Question) = (true, null, null);
        public bool Ended => Told || (Taken is not null && Outcome is not null);
    }

    private readonly Func<long> _milliseconds;
    private readonly SortedDictionary<int, Step> _steps = [];
    private readonly List<Asked> _questions = [];
    private readonly Dictionary<string, Answering> _answers = new(StringComparer.Ordinal);
    private string? _conversation, _trajectory;
    private long _epoch, _live;
    private int _asked, _from;
    private bool _open, _busy, _loaded, _cut, _pending, _covered, _rewritten, _doubted, _named;
    // The conversations that were seen to hold something: a record of one that is gone is not an empty one.
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private string? _transcript, _transcriptOf;
    private readonly Queue<string> _called = [];
    // The host waits for the record, since when.
    private (string Command, int Count, long At)? _reading;
    private TypedMessage? _sending;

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

    /// <summary>Which conversation is open: it changes with it, and when the same one is rewritten.</summary>
    internal long Epoch => _epoch;

    /// <summary>Whether the program is read without its server, which tells less.</summary>
    internal bool Limited { get; set; }

    private bool Asking => _questions.Count > 0 || _pending || _covered;

    private (bool, bool, string?, bool) Now() => (_busy, Asking, _questions.Count > 0 ? _questions[0].Id : null, _questions.Count > 0 && _answers.ContainsKey(_questions[0].Key));

    /// <summary>
    /// The interface shows a conversation: the first one of the process, or another. Before its first prompt the
    /// interface has none, and Chat can already write. The conversation that then appears is another one all the same:
    /// it can be one that was resumed. Only a message of Chat that made it is still followed.
    /// </summary>
    /// <param name="conversation">Its identifier, or null when the program just started.</param>
    /// <param name="output">What the link then does.</param>
    internal void Shown(string? conversation, AntigravityOutput output)
    {
        if (_open && conversation == _conversation) return;
        Reset(conversation, keep: _open && _conversation is null && _sending is { Enter: true, Entered: true }, output);
    }

    /// <summary>What was read of the conversation may no longer be what it is: it is read again, as another one.</summary>
    internal void Reopen(AntigravityOutput output)
    {
        if (_open || _conversation is not null) Reset(_conversation, keep: false, output);
    }

    /// <summary>
    /// Whether the program tells the command of its settings that its interface shows another conversation than this
    /// one, also when none is known here yet.
    /// </summary>
    internal bool IsElsewhere(JsonElement told) => Text(told, "conversation_id") is { Length: > 0 } shown && shown != _conversation;

    /// <summary>
    /// Whether an object is the state of the program: it always says what it does, its version, and the conversation
    /// it shows, which is empty before the first prompt. One that leaves any of it out says nothing of the others.
    /// </summary>
    internal static bool IsState(JsonElement told)
        => Text(told, "agent_state") is { Length: > 0 } && Text(told, "version") is { Length: > 0 } && Text(told, "conversation_id") is { Length: <= 128 };

    /// <summary>Whether the state names no conversation though one was known in this launch: the program has none only before its first prompt.</summary>
    internal bool IsNameless(JsonElement told) => _named && Text(told, "conversation_id") is not { Length: > 0 };

    /// <summary>Whether lines are those of a transcript that holds something: a file that was emptied is not the record of a conversation that had one.</summary>
    internal static bool IsRecord(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
                if (IsStep(document.RootElement, out _)) return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    /// <summary>
    /// Whether what is known of the conversation contradicts what the program last said, or that cannot be read. It can
    /// be one that just changes, so the conversation stays; nothing is sent to it or answered in it meanwhile.
    /// </summary>
    internal void Doubted(bool doubted, AntigravityOutput output)
    {
        _doubted = doubted;
        if (doubted && _sending is { } sent && sent.Withdraw(out var pasted)) End(pasted ? "uncertain" : "refused", pasted ? "pasted_not_submitted" : "changing", output);
    }

    /// <summary>Whether the conversation was seen to hold something.</summary>
    internal bool HasRecord => _conversation is not null && _held.Contains(_conversation);

    /// <summary>Whether lines of a transcript begin before a time, in milliseconds since 1970: they are not of something that started then.</summary>
    internal static bool BeginBefore(IReadOnlyList<string> lines, long time)
    {
        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 64 });
                if (TimeOf(Text(document.RootElement, "created_at")) is { } at) return at.Time < DateTimeOffset.FromUnixTimeMilliseconds(time - (2 * TimeSlack));
            }
            catch (JsonException) { }
        }
        return false;
    }

    // A line of the transcript that is a step of a kind that is read here.
    private static bool IsStep(JsonElement line, out int index)
    {
        index = -1;
        return line.ValueKind == JsonValueKind.Object && line.TryGetProperty("step_index", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt32(out index) && index >= 0
            && (Text(line, "type") is "USER_INPUT" or "PLANNER_RESPONSE" or "ERROR_MESSAGE" or "CHECKPOINT" || (Text(line, "source") == "MODEL" && Text(line, "type") is { Length: > 0 }));
    }

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?(?:Z|[+-][0-9]{2}:[0-9]{2})\z")]
    private static partial Regex Stamp();

    // When something was written, and whether the text says the second only. Null for what is no such time.
    private static (DateTimeOffset Time, bool Whole)? TimeOf(string? text)
        => text is not null && Stamp().Match(text) is { Success: true } stamp
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? (time, !stamp.Groups[1].Success) : null;

    private static bool IsBusy(JsonElement told) => Text(told, "agent_state") is "working" or "tool_use" or "reviewing";

    private void Reset(string? conversation, bool keep, AntigravityOutput output)
    {
        if (!keep) Close(output, "changed");
        (_conversation, _trajectory, _loaded, _cut, _pending, _covered, _rewritten, _busy, _from) = (conversation, null, conversation is null, false, false, false, false, false, 0);
        _named |= conversation is not null;
        // The transcript of the same conversation stays where it is.
        if (_transcriptOf != conversation) (_transcript, _transcriptOf) = (null, conversation);
        _steps.Clear();
        _questions.Clear();
        _called.Clear();
        Open(output);
    }

    private void Open(AntigravityOutput output)
    {
        _epoch++;
        _open = true;
        Emit(output, "open", new JsonObject { ["sessionId"] = _conversation, ["sessionFile"] = null, ["leafId"] = null, ["busy"] = false, ["asking"] = false, ["limited"] = Limited });
    }

    // The conversation goes on from a summary of itself (compacted): a draft was written for the one before. What
    // is known of its steps stays, and what is being written is told anew.
    private void Rewritten(AntigravityOutput output)
    {
        _rewritten = false;
        Close(output, "rewritten");
        foreach (var step in _steps.Values.Where(static step => !step.Recorded)) (step.Started, step.Told) = (false, false);
        Open(output);
        if (_busy || Asking) State(output);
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
        var conversation = Text(told, "conversation_id") is { Length: > 0 } id ? id : null;
        // The program has no conversation only before its first prompt: once one was known, a state without one says
        // nothing, also when what was known is lost.
        if (conversation is not null || !_named) Shown(conversation, output);
        if (!_open) return;
        if (conversation is not null && conversation == _conversation && Text(told, "transcript_path") is { Length: > 0 } path && Path.IsPathFullyQualified(path) && path != _transcript)
        {
            var moved = _transcript is not null;
            _transcript = path;
            // The record is another file: what was read of the one before may not be in it.
            if (moved) Reopen(output);
        }
        var before = Now();
        _busy = IsBusy(told);
        _pending = told.TryGetProperty("tool_confirmation_pending", out var pending) && pending.ValueKind == JsonValueKind.True;
        Settle(output);
        if (before != Now()) State(output);
    }

    /// <summary>
    /// Whether the terminal shows something else than the editor of the program. Without its server, the program tells
    /// of a question about a tool only: any other one stands where the editor was.
    /// </summary>
    internal void Covered(bool covered, AntigravityOutput output)
    {
        if (!_open || covered == _covered) return;
        var before = Now();
        _covered = covered;
        Settle(output);
        if (before != Now()) State(output);
    }

    // What the state of the program says of the message on its way.
    private void Settle(AntigravityOutput output)
    {
        // The key that would send it would now answer what is asked instead.
        if (Asking && _sending is { } sent && sent.Withdraw(out var pasted)) End(pasted ? "uncertain" : "refused", pasted ? "pasted_not_submitted" : "asking", output);
    }

    // A message of the user appeared in the conversation: the one on its way, when it is after what was there and says
    // the same. That the program starts to work, or that something else was said, says nothing of it. A record that is
    // found late can hold the same words from before: its time tells, and without one only what was there before does. A
    // time that is none, or that is still to come, is not believed. The transcript has whole seconds, and the clock is the
    // one Enter was pressed by.
    private void Said(int index, string said, string? time, AntigravityOutput output)
    {
        if (_sending is not { Enter: true, Entered: true } sent || index < _from || !ClaudeConversation.IsMessage(said, sent.Text, leavesOutFirst: true)) return;
        if (time is null ? _from > 0
            : TimeOf(time) is { } at && at.Time >= DateTimeOffset.FromUnixTimeMilliseconds(at.Whole ? sent.At / 1000 * 1000 : sent.At) && at.Time < DateTimeOffset.FromUnixTimeMilliseconds(_milliseconds() + 1)) End("delivered", null, output);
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
            Loaded(output);
        }
        else if (entries.Count > 0) Emit(output, "recorded", new JsonObject { ["entries"] = entries });
        if (_rewritten && !record) Rewritten(output);
        _rewritten = false;
    }

    // One line of the transcript: a step that is done, in the short words the program writes it with.
    private void Line(JsonElement line, AntigravityOutput output, JsonArray entries)
    {
        if (!IsStep(line, out var index)) return;
        if (_steps.TryGetValue(index, out var known) && known.Recorded) return;
        var type = Text(line, "type") ?? string.Empty;
        var content = Text(line, "content") ?? string.Empty;
        var id = "s" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsonObject? entry = null;
        if (type == "USER_INPUT")
        {
            var said = Requested(content);
            Said(index, said, Text(line, "created_at"), output);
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
        else if (type == "CHECKPOINT") _rewritten = true;
        else if (Text(line, "source") == "MODEL")
        {
            var failed = Text(line, "status") != "DONE";
            entry = Entry(id, "toolResult", Clip((failed ? Text(line, "error") : null) ?? content, MaximumToolText), Text(line, "created_at"));
            entry["toolCallId"] = id;
            entry["toolName"] = _called.TryDequeue(out var name) && name.Length > 0 ? name : type.ToLowerInvariant();
            entry["isError"] = failed;
        }
        if (entry is null && type != "CHECKPOINT") return;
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
        _held.Add(_conversation!);
        if (entry is not null) entries.Add(entry.DeepClone());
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
        var before = Now();
        if (Text(update, "trajectoryId") is { } trajectory && trajectory != _trajectory)
        {
            // What was asked in the one before can be answered there no more. What this one asks comes with its steps.
            foreach (var asked in _questions) Over(asked, null, output);
            _questions.Clear();
            _trajectory = trajectory;
        }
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
            Loaded(output);
        }
        else if (entries.Count > 0) Emit(output, "recorded", new JsonObject { ["entries"] = entries });
        Settle(output);
        if (_rewritten && !first) Rewritten(output);
        else if (before != Now()) State(output);
        _rewritten = false;
    }

    // The record is there. A host that stopped waiting for it asks again.
    private void Loaded(AntigravityOutput output)
    {
        if (_reading is var (command, count, at) && _milliseconds() - at < (long)TerminalAgent.CommandPatience.TotalMilliseconds) output.Results.Add((command, Record(count)));
        else Emit(output, "lost", []);
        _reading = null;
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
        _held.Add(_conversation!);
        var type = Text(step, "type") ?? string.Empty;
        var status = Text(step, "status") ?? string.Empty;
        var ended = status is Done or "CORTEX_STEP_STATUS_ERROR" or "CORTEX_STEP_STATUS_CANCELED";
        var id = "s" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var metadata = step.TryGetProperty("metadata", out var given) ? given : default;
        var time = Text(metadata, "completedAt") ?? Text(metadata, "createdAt");
        // A question: a step that waits for the user, with what it asks.
        var asked = _questions.Find(asked => asked.Index == index);
        if (asked is not null) _questions.Remove(asked);
        if (status == Waiting && step.TryGetProperty("requestedInteraction", out var interaction) && interaction.ValueKind == JsonValueKind.Object && _questions.Count < 64)
        {
            var before = step.TryGetProperty("completedInteractions", out var answered) && answered.ValueKind == JsonValueKind.Array ? answered.GetArrayLength() : 0;
            var about = metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("toolCall", out var called) ? called : default;
            var form = new StringBuilder();
            Canonical(interaction, form);
            var request = Hash(form.ToString());
            Call(about, form);
            // An answer names the trajectory: a step of none, or of another one than its stream says, is answered in Console.
            var elsewhere = _trajectory is not { Length: > 0 } || (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("sourceTrajectoryStepInfo", out var source) && Text(source, "trajectoryId") is { } stated && stated != _trajectory);
            if (elsewhere) form.Append("|elsewhere");
            var call = Text(about, "id") ?? string.Empty;
            var key = Hash($"{_conversation}|{_trajectory}|{index}|{before}|{call}");
            var asks = Hash(form.ToString());
            // The same step told again asks the same thing, however it is written, and stays answered when it was.
            var same = asked is not null && asked.Key == key && asked.Form == asks;
            if (asked is not null && asked.Key != key) Over(asked, step, output);
            if (same) _questions.Add(asked!);
            else
            {
                var none = new Asked(index, id + "-" + (++_asked).ToString(System.Globalization.CultureInfo.InvariantCulture), key, asks, before, _trajectory ?? string.Empty, call, request, null, null, []);
                // Without the name of its call, a question that is told again cannot be told from another one.
                _questions.Add(elsewhere || call.Length is 0 or > 128 ? none : Question(none, step, interaction));
            }
            _questions.Sort(static (left, right) => left.Index.CompareTo(right.Index));
        }
        else if (asked is not null) Over(asked, step, output);
        if (known.Recorded) return;
        JsonObject? entry = null;
        if (type == "CORTEX_STEP_TYPE_USER_INPUT")
        {
            if (!step.TryGetProperty("userInput", out var input)) return;
            var said = Text(input, "userResponse") ?? Said(input);
            Said(index, said, Text(metadata, "createdAt"), output);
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
        else if (type == "CORTEX_STEP_TYPE_CHECKPOINT")
        {
            if (!ended) return;
            (known.Recorded, _rewritten) = (true, true);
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
        if (entry is not null) entries.Add(entry.DeepClone());
    }

    // A step no longer asks. It says itself which answer it took: that is what tells whose it was.
    private void Over(Asked asked, JsonElement? step, AntigravityOutput output)
    {
        if (!_answers.TryGetValue(asked.Key, out var answer) || answer.Ended) return;
        var outcome = ("uncertain", (string?)"not_confirmed");
        if (step is { } told && told.TryGetProperty("completedInteractions", out var completed) && completed.ValueKind == JsonValueKind.Array && completed.GetArrayLength() > answer.Before
            && completed[answer.Before] is { ValueKind: JsonValueKind.Object } last && last.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object && IsOf(answer, told, last, response))
        {
            // A field that is false is left out. What answers something else says nothing of this.
            bool? same = null;
            if (answer.Allows is { } allows)
            {
                if (response.TryGetProperty("permission", out var permission) && permission.ValueKind == JsonValueKind.Object) same = allows == Flag(permission, "allow");
            }
            else if (response.TryGetProperty("askQuestion", out var ask) && ask.ValueKind == JsonValueKind.Object && ask.TryGetProperty("responses", out var responses) && responses.ValueKind == JsonValueKind.Array && responses.GetArrayLength() == 1
                && Text(responses[0], "question") == answer.Question)
            {
                same = responses[0].TryGetProperty("selectedOptionIds", out var chosen) && chosen.ValueKind == JsonValueKind.Array && chosen.GetArrayLength() == 1 && chosen[0].ValueKind == JsonValueKind.String && chosen[0].GetString() == answer.Option;
            }
            if (same is { } known) outcome = known ? ("answered", null) : ("refused", "answered_in_console");
        }
        answer.Outcome = outcome;
        Conclude(answer, output);
    }

    // Whether what a step took is about the question that was answered: the same call and request, and the address of the
    // answer. A field that is 0 is left out.
    private static bool IsOf(Answering answer, JsonElement step, JsonElement taken, JsonElement response)
    {
        if (!step.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty("toolCall", out var call) || Text(call, "id") != answer.Call) return false;
        if (Text(response, "trajectoryId") != answer.Trajectory) return false;
        if (response.TryGetProperty("stepIndex", out var index) ? index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var number) || number != answer.Index : answer.Index != 0) return false;
        if (!taken.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.Object) return false;
        var form = new StringBuilder();
        Canonical(request, form);
        return Hash(form.ToString()) == answer.Request;
    }

    // Both are needed: that the server took the call of Chat, and what the step says was answered.
    private static void Conclude(Answering answer, AntigravityOutput output)
    {
        if (answer is not { Outcome: { } outcome, Taken: not null, Told: false }) return;
        answer.Tell();
        output.Results.Add((answer.Command, Outcome(outcome.Status, outcome.Reason)));
    }

    private static string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The call a step makes, in one form. What the tool is given is JSON written as a text, here and nowhere below.
    private static void Call(JsonElement call, StringBuilder text)
    {
        if (call.ValueKind != JsonValueKind.Object) return;
        foreach (var field in call.EnumerateObject().OrderBy(static field => field.Name, StringComparer.Ordinal))
        {
            text.Append('|').Append(field.Name.Length).Append(':').Append(field.Name);
            if (field.Name == "argumentsJson" && ClaudeConversation.Written(field.Value) is { } written && Parsed(written) is { } given)
            {
                using (given) Canonical(given.RootElement, text.Append('='));
            }
            else Canonical(field.Value, text);
        }
    }

    // A value in one form, whatever the order of its fields and its blanks.
    private static void Canonical(JsonElement value, StringBuilder text)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                text.Append('{');
                foreach (var field in value.EnumerateObject().OrderBy(static field => field.Name, StringComparer.Ordinal))
                {
                    text.Append(JsonValue.Create(field.Name).ToJsonString()).Append(':');
                    Canonical(field.Value, text);
                    text.Append(',');
                }
                text.Append('}');
                break;
            case JsonValueKind.Array:
                text.Append('[');
                foreach (var item in value.EnumerateArray())
                {
                    Canonical(item, text);
                    text.Append(',');
                }
                text.Append(']');
                break;
            case JsonValueKind.String:
                text.Append(ClaudeConversation.Written(value) is { } written ? JsonValue.Create(written).ToJsonString() : value.GetRawText());
                break;
            default:
                text.Append(value.GetRawText());
                break;
        }
    }

    private static JsonDocument? Parsed(string json)
    {
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException) { return null; }
    }

    // What a step asks, in words Chat can show, when one answer settles it; without them it is answered in Console.
    private static Asked Question(Asked none, JsonElement step, JsonElement interaction)
    {
        var id = none.Id;
        if (interaction.TryGetProperty("permission", out var permission) && permission.ValueKind == JsonValueKind.Object)
        {
            var resource = permission.TryGetProperty("resource", out var given) ? given : default;
            var call = step.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("toolCall", out var called) ? called : default;
            // Everything the tool is asked, or nothing to press: what is allowed is the call, not the words about it.
            string? whole = null;
            try
            {
                using var arguments = JsonDocument.Parse(Text(call, "argumentsJson") ?? string.Empty, new JsonDocumentOptions { MaxDepth = 64 });
                whole = ClaudeConversation.Whole(arguments.RootElement, "CommandLine");
            }
            catch (JsonException) { }
            var title = Text(call, "name") ?? Text(resource, "action") ?? string.Empty;
            if (whole is null || title.Length > TerminalAgent.MaximumOptionText) return none;
            if (Text(resource, "target") is { Length: > 0 } target && !whole.Contains(target, StringComparison.Ordinal))
            {
                using var named = JsonDocument.Parse(new JsonObject { ["resource"] = target }.ToJsonString());
                if (ClaudeConversation.Whole(named.RootElement, "CommandLine") is not { } resourced) return none;
                whole += "\n" + resourced;
            }
            return whole.Length > TerminalAgent.MaximumQuestionText ? none : none with { Shown = new JsonObject { ["id"] = id, ["kind"] = "permission", ["title"] = title, ["text"] = whole } };
        }
        if (interaction.TryGetProperty("askQuestion", out var ask) && ask.TryGetProperty("questions", out var questions) && questions.ValueKind == JsonValueKind.Array && questions.GetArrayLength() == 1
            && Text(questions[0], "question") is { Length: > 0 and <= TerminalAgent.MaximumQuestionText } question && questions[0].TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            var (labels, ids) = (new List<string>(), new List<string>());
            foreach (var option in options.EnumerateArray())
            {
                if (Text(option, "id") is not { Length: > 0 and <= 128 } optionId || Text(option, "text") is not { Length: > 0 and <= TerminalAgent.MaximumOptionText } label || ids.Contains(optionId)
                    // Two that read the same cannot be told apart by whoever chooses.
                    || labels.Exists(known => TerminalAgent.LooksSame(known, label))) return none;
                labels.Add(label);
                ids.Add(optionId);
            }
            if (labels.Count is > 0 and <= TerminalAgent.MaximumOptions)
                return none with { Shown = new JsonObject { ["id"] = id, ["kind"] = "choice", ["title"] = string.Empty, ["text"] = question, ["options"] = ClaudeConversation.Options(labels, [.. labels.Select(static _ => string.Empty)]) }, Question = question, Options = ids };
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
        if (_doubted && Text(command, "type") is "send" or "answer") { output.Results.Add((id, Refused("changing"))); return; }
        switch (Text(command, "type"))
        {
            case "branch":
                var count = command.TryGetProperty("count", out var asked) && asked.ValueKind == JsonValueKind.Number && asked.TryGetInt32(out var rows) ? Math.Clamp(rows, 1, MaximumSteps) : TerminalAgent.MaximumLoadedRows;
                // The record is the first update of the stream: the answer waits for it.
                if (_loaded) output.Results.Add((id, Record(count)));
                else
                {
                    if (_reading is var (waiting, _, _)) output.Results.Add((waiting, new JsonObject { ["status"] = "failed", ["reason"] = "superseded" }));
                    _reading = (id, count, _milliseconds());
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
        if (TypedMessage.Plain(Text(command, "text") ?? string.Empty) is not { } text) { output.Results.Add((id, Refused("control_characters"))); return; }
        if (text.Trim().Length == 0) { output.Results.Add((id, Refused("empty"))); return; }
        if (Asking) { output.Results.Add((id, Refused("asking"))); return; }
        if (_sending is not null) { output.Results.Add((id, Refused("busy"))); return; }
        if (!pastes) { output.Results.Add((id, Refused("not_ready"))); return; }
        var named = ClaudeConversation.CommandOf(text);
        _from = _steps.Count == 0 ? 0 : _steps.Last().Key + 1;
        // A command of the interface runs in Console: it is put there, not sent.
        output.Typed = _sending = new TypedMessage(id, text, enter: named is null || commands.Contains(named), _busy, _milliseconds);
    }

    /// <summary>Whether a message is still on its way: it is not once anything was answered for it.</summary>
    internal bool Sends(string command) => _sending?.Command == command;

    /// <summary>Enter was pressed after the message on its way.</summary>
    internal void Entered()
    {
        _sending?.ClaimPaste();
        _sending?.ClaimEnter();
    }

    /// <summary>
    /// The interface shows the message among those it keeps for after the answer it works on. It shows no step until
    /// then: its own list is what says that it has the message. It has none while it does not work.
    /// </summary>
    internal void Queued(AntigravityOutput output)
    {
        if (_busy && _sending is { Enter: true, Entered: true }) End("queued", null, output);
    }

    /// <summary>What came of the message on its way.</summary>
    internal void End(string status, string? reason, AntigravityOutput output)
    {
        if (_sending is not { } sent) return;
        _sending = null;
        sent.Finish();
        output.Results.Add((sent.Command, Outcome(status, reason)));
    }

    /// <summary>Lets go of what waited too long.</summary>
    internal void Tick(AntigravityOutput output)
    {
        if (_sending?.IsLate(_milliseconds()) == true) End("uncertain", "not_confirmed", output);
        // The server took the answer, and the step still asks: nobody knows what became of it.
        foreach (var answer in _answers.Values)
        {
            if (answer is { Told: false, Taken: { } taken } && _milliseconds() - taken > TypedMessage.Patience) Unknown(answer, "not_confirmed", output);
        }
    }

    // Nothing more is told of this answer. It stays known, so that the question is not answered again.
    private static void Unknown(Answering answer, string reason, AntigravityOutput output)
    {
        answer.Tell();
        output.Results.Add((answer.Command, Outcome("uncertain", reason)));
    }

    /// <summary>Whether a command still answers the question that is asked, as the user read it: it does not once anything else is.</summary>
    internal bool Answers(string command) => _open && !_doubted && _questions.Count > 0 && _answers.TryGetValue(_questions[0].Key, out var answer) && answer.Command == command && answer.Id == _questions[0].Id;

    /// <summary>What came of the call that answers a question. One the server turned down can be answered again; any other cannot.</summary>
    /// <param name="command">The command that answered it.</param>
    /// <param name="status"><c>taken</c> (its step then says what became of it), <c>refused</c> or <c>uncertain</c>.</param>
    /// <param name="output">What the link then does.</param>
    internal void Answered(string command, string status, AntigravityOutput output)
    {
        if (_answers.FirstOrDefault(known => known.Value.Command == command) is not { Key: { } key, Value: { Told: false } answer }) return;
        if (status == "taken")
        {
            answer.Taken = _milliseconds();
            Conclude(answer, output);
        }
        else if (status == "refused")
        {
            _answers.Remove(key);
            output.Results.Add((command, Outcome("refused", "not_answered")));
            if (_open) State(output);
        }
        else Unknown(answer, "no_answer", output);
    }

    // The body of the call that answers a question. One that is not exactly what the agent expects is read as a
    // refusal, so it is built from what the step said and nothing else.
    private void Answer(string command, string question, string answer, AntigravityOutput output)
    {
        if (_questions.Count == 0 || _questions[0].Id != question || _questions[0] is not { Shown: not null } asked || _answers.Count >= MaximumAnswers || _answers.ContainsKey(asked.Key) || _conversation is null) { output.Results.Add((command, Refused("not_asked"))); return; }
        var interaction = new JsonObject { ["trajectoryId"] = asked.Trajectory, ["stepIndex"] = asked.Index };
        if (asked.Question is not null)
        {
            if (OptionOf(answer, asked) is var chosen && chosen < 0) { output.Results.Add((command, Refused("invalid"))); return; }
            interaction["askQuestion"] = new JsonObject { ["responses"] = new JsonArray(new JsonObject { ["question"] = asked.Question, ["selectedOptionIds"] = new JsonArray(asked.Options[chosen]) }) };
        }
        else if (answer == "allow") interaction["permission"] = new JsonObject { ["allow"] = true };
        else if (answer == "deny") interaction["permission"] = new JsonObject { ["allow"] = false, ["userDenyInstruction"] = "The user denied this in CodeAlta." };
        else { output.Results.Add((command, Refused("invalid"))); return; }
        // One answer: from here on Chat has nothing to press for it.
        _answers[asked.Key] = new Answering(command, asked.Question is null ? answer == "allow" : null, asked.Question is null ? null : asked.Options[OptionOf(answer, asked)], asked);
        output.Interactions.Add((command, new JsonObject { ["cascadeId"] = _conversation, ["interaction"] = interaction }));
        State(output);
    }

    private static int OptionOf(string answer, Asked asked) => ClaudeConversation.OptionAt(answer, asked.Options.Count);

    private JsonObject Record(int count)
    {
        var entries = new JsonArray();
        var recorded = _steps.Values.Where(static step => step.Recorded && step.Entry is not null).Select(static step => step.Entry!).ToArray();
        foreach (var entry in recorded.Skip(Math.Max(0, recorded.Length - count))) entries.Add(entry.DeepClone());
        return new JsonObject { ["status"] = "ok", ["entries"] = entries, ["more"] = _cut || recorded.Length > count };
    }

    private void Close(AntigravityOutput output, string reason)
    {
        if (_sending is { } sent)
        {
            var pasted = sent.Finish();
            End(pasted ? "uncertain" : "refused", pasted ? "changed" : "stale", output);
        }
        if (_reading is var (reading, _, _))
        {
            output.Results.Add((reading, new JsonObject { ["status"] = "failed", ["reason"] = "changed" }));
            _reading = null;
        }
        foreach (var answer in _answers.Values.Where(static answer => answer is { Told: false, Taken: not null })) Unknown(answer, "changed", output);
        if (_open) Emit(output, "closing", new JsonObject { ["reason"] = reason });
        _open = false;
    }

    private void State(AntigravityOutput output)
    {
        var state = new JsonObject { ["busy"] = _busy, ["asking"] = Asking };
        if (_questions.Count > 0 && _questions[0] is { Shown: { } shown } asked && _answers.Count < MaximumAnswers && !_answers.ContainsKey(asked.Key)) state["question"] = shown.DeepClone();
        Emit(output, "state", state);
    }

    private static bool Flag(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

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

    private static JsonObject Outcome(string status, string? reason)
    {
        var result = new JsonObject { ["status"] = status };
        if (reason is not null) result["reason"] = reason;
        return result;
    }

    private static JsonObject Refused(string reason) => new() { ["status"] = "refused", ["reason"] = reason };

    private static string Clip(string text, int maximum) => text.Length <= maximum ? text : text[..maximum];

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? ClaudeConversation.Written(value) : null;
}
