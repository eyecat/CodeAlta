using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>One thing an agent in a terminal can give the Chat view, and whether it does now.</summary>
/// <param name="Id">The capability: one of <see cref="AgentCapabilities"/>.</param>
/// <param name="State"><c>supported</c>, <c>unavailable</c>, <c>temporarily_unavailable</c>, <c>denied</c> or <c>unknown</c>.</param>
/// <param name="Reason">Why it is not supported, as a short code; null when it is.</param>
internal sealed record AgentCapability(string Id, string State, string? Reason = null);

/// <summary>The names of what an agent can give, each on its own.</summary>
internal static class AgentCapabilities
{
    internal const string History = "history", LiveText = "liveText", ToolEvents = "toolEvents", Lifecycle = "lifecycle", Identity = "identity",
        Submit = "submit", BusyInput = "busyInput", Commands = "commands", Skills = "skills", Approvals = "approvals", Model = "model";
    internal const string Supported = "supported", Unavailable = "unavailable", TemporarilyUnavailable = "temporarily_unavailable", Denied = "denied", Unknown = "unknown";

    /// <summary>Every capability, in the order the page lists them.</summary>
    internal static readonly IReadOnlyList<string> All = [History, LiveText, ToolEvents, Lifecycle, Identity, Submit, BusyInput, Commands, Skills, Approvals, Model];
}

/// <summary>A tool call of an assistant message.</summary>
/// <param name="Id">The identifier the agent gave the call.</param>
/// <param name="Name">The tool.</param>
/// <param name="Arguments">Its arguments as JSON text, as far as they were kept.</param>
internal sealed record AgentToolCall(string Id, string Name, string Arguments);

/// <summary>A row of the conversation of an agent: a message, or the activity of a tool.</summary>
internal sealed class AgentRow
{
    /// <summary>What names the row for the page, from when it is first shown: it does not change when the row is recorded.</summary>
    public required string Key { get; init; }
    /// <summary><c>user</c>, <c>assistant</c> or <c>tool</c>.</summary>
    public required string Role { get; init; }
    /// <summary>The identifier of the entry the agent recorded for it; null while it is only shown.</summary>
    public string? EntryId { get; set; }
    /// <summary>The number the agent gave the message while it was written; 0 for a row read from the record.</summary>
    public long Live { get; init; }
    /// <summary>The text: Markdown source of a message, or the output of a tool.</summary>
    public string Text { get; set; } = string.Empty;
    /// <summary>Whether the agent has not recorded the row yet.</summary>
    public bool Provisional { get; set; }
    /// <summary>The tool calls of an assistant message.</summary>
    public IReadOnlyList<AgentToolCall> Tools { get; set; } = [];
    /// <summary>The call a tool row is about, and its tool.</summary>
    public string? ToolCallId { get; set; }
    /// <summary>The tool of a tool row.</summary>
    public string? ToolName { get; set; }
    /// <summary>Whether a tool row runs, or its call failed.</summary>
    public bool Running { get; set; }
    /// <summary>Whether the call of a tool row failed.</summary>
    public bool IsError { get; set; }
    /// <summary>Whether the start of the text was cut by the agent.</summary>
    public bool Truncated { get; set; }
    /// <summary>When the agent recorded it, as it says; null while it is not.</summary>
    public string? Timestamp { get; set; }
    /// <summary>The revision of the conversation at which the row last changed.</summary>
    public long Revision { get; set; }
    /// <summary>How many characters of the text were the same before that change: what follows is what changed.</summary>
    public int SameUntil { get; set; }
    /// <summary>The revision of the change before the last one.</summary>
    public long PreviousRevision { get; set; }
    /// <summary>Whether the row was recorded while the record was being read again: that reading may not hold it.</summary>
    internal bool SinceLoad { get; set; }
}

/// <summary>What the conversation of an agent is at one moment, without its rows.</summary>
/// <param name="Launch">The launch of the program.</param>
/// <param name="Generation">The conversation the process is in: it changes when the conversation does, never with the view.</param>
/// <param name="State"><c>starting</c>, <c>idle</c>, <c>working</c>, <c>asking</c>, <c>changing</c>, <c>ended</c> or <c>unknown</c>.</param>
/// <param name="Linked">Whether the agent reports to the host now.</param>
/// <param name="Consistent">Whether the rows are those of the conversation of <paramref name="Generation"/>: the composer sends only then.</param>
/// <param name="SessionId">The identifier the agent gives its conversation, or null.</param>
/// <param name="Model">The model the agent says it uses, or null.</param>
/// <param name="ProcessId">The process of the agent.</param>
/// <param name="ProcessStarted">When that process started, in ticks of UTC; 0 when it could not be read.</param>
/// <param name="More">Whether the record has rows before the oldest one held.</param>
/// <param name="Revision">The revision of the conversation.</param>
/// <param name="Reset">The revision at which the rows were last replaced as a whole.</param>
/// <param name="CommandsRevision">Changes when the agent says its commands changed.</param>
/// <param name="Question">What the agent asks now, when it says what and can be answered from the host; null otherwise.</param>
/// <param name="Limited">Whether this version of the agent is read from less than its adapter can use.</param>
internal sealed record AgentState(string Launch, long Generation, string State, bool Linked, bool Consistent, string? SessionId, string? Model,
    int ProcessId, long ProcessStarted, bool More, long Revision, long Reset, long CommandsRevision, AgentQuestion? Question = null, bool Limited = false);

/// <summary>Something the agent asks the user, which the host can answer for the user.</summary>
/// <param name="Id">What names the question for its answer.</param>
/// <param name="Kind"><c>permission</c> (allowed or denied) or <c>choice</c> (one of <paramref name="Options"/>).</param>
/// <param name="Title">What it is about: the tool that asks to run, the heading of a choice.</param>
/// <param name="Text">What is asked: what the tool would do, the question.</param>
/// <param name="Options">The answers of a choice.</param>
internal sealed record AgentQuestion(string Id, string Kind, string Title, string Text, IReadOnlyList<AgentOption> Options);

/// <summary>An answer of a choice.</summary>
/// <param name="Id">What names it when it is chosen.</param>
/// <param name="Label">What it says, as the agent words it.</param>
/// <param name="Description">What the agent says it means, or nothing.</param>
internal sealed record AgentOption(string Id, string Label, string Description);

/// <summary>What came of sending a message to an agent.</summary>
/// <param name="Status"><c>delivered</c>, <c>queued</c>, <c>refused</c>, <c>uncertain</c> or <c>failed</c>.</param>
/// <param name="Reason">Why, for what is not delivered or queued.</param>
internal sealed record AgentSendResult(string Status, string? Reason = null);

/// <summary>A command the agent can be given by name, as the agent lists it.</summary>
/// <param name="Insert">What is written in the draft, with its slash.</param>
/// <param name="Label">Its name as the agent shows it.</param>
/// <param name="Description">What the agent says of it.</param>
internal sealed record AgentCommand(string Insert, string Label, string Description);

/// <summary>
/// An agent that runs as the program of a terminal, and what the host knows of its conversation: the rows, the
/// message being written, whether it works or waits. The terminal owns the process; this class only listens to
/// the agent and passes it what the user wrote. It holds the conversation of one generation at a time.
/// </summary>
internal sealed class TerminalAgent
{
    /// <summary>The most rows held; older ones are read again from the agent.</summary>
    internal const int MaximumRows = 400;
    /// <summary>The rows asked of the agent when the record is read.</summary>
    internal const int MaximumLoadedRows = 60;
    /// <summary>The most characters kept of one row, whatever the agent sends.</summary>
    internal const int MaximumRowText = 256 * 1024;
    /// <summary>How long a command waits for the agent to answer.</summary>
    internal static readonly TimeSpan CommandPatience = TimeSpan.FromSeconds(20);
    /// <summary>How long the request of an agent that waits for commands is held.</summary>
    internal static readonly TimeSpan PollHold = TimeSpan.FromSeconds(25);
    /// <summary>
    /// The most answers of a choice, and the most characters of one, of a heading and of what is asked. A question
    /// that is longer is never cut: Chat does not offer to answer what it cannot show whole.
    /// </summary>
    internal const int MaximumOptions = 8, MaximumOptionText = 400, MaximumQuestionText = 16 * 1024;
    /// <summary>The most commands that wait for an agent.</summary>
    internal const int MaximumPendingCommands = 64;

    private sealed class Pending(JsonObject command)
    {
        public readonly JsonObject Command = command;
        public readonly TaskCompletionSource<JsonElement> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long At;
        public bool Sent;
    }

    private readonly Lock _gate = new();
    private readonly DesktopTerminal _terminal;
    private readonly TimeProvider _time;
    private readonly Func<int, long> _startTime;
    private readonly List<AgentRow> _rows = [];
    private readonly Dictionary<string, Pending> _commands = new(StringComparer.Ordinal);
    private readonly List<Pending> _queue = [];
    private readonly List<Action> _listeners = [];
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _secret;
    private long _sequence, _generation = 1, _revision = 1, _reset = 1, _commandsRevision = 1, _epoch = -1;
    private bool _open, _consistent, _busy, _asking, _more, _ended, _limited;
    private AgentQuestion? _question;
    private long _loadingGeneration;
    // Something was lost while the record was being read: what is read then may be from before it.
    private bool _loadAgain;
    private int _loadFailures;
    private string? _sessionId, _sessionFile, _leafId, _model;
    private long _linkSeen;
    private int _commandNumber;

    /// <summary>Creates the agent of a terminal whose program was just started.</summary>
    /// <param name="terminal">The terminal.</param>
    /// <param name="adapter">What knows the agent.</param>
    /// <param name="launch">The identifier of this start of the program.</param>
    /// <param name="token">The credential the program was given for its first request, or null for an agent that reports nothing.</param>
    /// <param name="processId">The process of the program.</param>
    /// <param name="time">The clock.</param>
    internal TerminalAgent(DesktopTerminal terminal, TerminalAgentAdapter adapter, string launch, string? token, int processId, TimeProvider time)
        : this(terminal, adapter, launch, token, processId, time, StartTime)
    {
    }

    /// <summary>Creates the agent of a terminal, with what reads when a process started.</summary>
    /// <param name="terminal">The terminal.</param>
    /// <param name="adapter">What knows the agent.</param>
    /// <param name="launch">The identifier of this start of the program.</param>
    /// <param name="token">The credential of the first request of the program, or null.</param>
    /// <param name="processId">The process of the program.</param>
    /// <param name="time">The clock.</param>
    /// <param name="startTime">Gives when a process started, in ticks of UTC, or 0.</param>
    internal TerminalAgent(DesktopTerminal terminal, TerminalAgentAdapter adapter, string launch, string? token, int processId, TimeProvider time, Func<int, long> startTime)
    {
        ArgumentNullException.ThrowIfNull(startTime);
        _startTime = startTime;
        ArgumentNullException.ThrowIfNull(terminal);
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentException.ThrowIfNullOrEmpty(launch);
        ArgumentNullException.ThrowIfNull(time);
        (_terminal, Adapter, Launch, Token, ProcessId, _time) = (terminal, adapter, launch, token, processId, time);
        ProcessStarted = startTime(processId);
    }

    /// <summary>The terminal the agent runs in.</summary>
    public string TerminalId => _terminal.Id;
    /// <summary>What knows the agent.</summary>
    public TerminalAgentAdapter Adapter { get; }
    /// <summary>The identifier of this start of the program.</summary>
    public string Launch { get; }
    /// <summary>The credential of the first request of the program.</summary>
    internal string? Token { get; }
    /// <summary>The process the host started.</summary>
    public int ProcessId { get; }
    /// <summary>When that process started, in ticks of UTC, as the system says; 0 when it could not be read.</summary>
    public long ProcessStarted { get; }

    /// <summary>When a process started, in ticks of UTC, or 0 when the system does not say.</summary>
    internal static long StartTime(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>Pastes a message in the empty editor of the agent, for an agent that takes what the user says nowhere else.</summary>
    /// <param name="message">The message.</param>
    /// <param name="prompt">How the prompt of the agent looks.</param>
    /// <param name="typed">Counts what was typed in the terminal, the paste included.</param>
    /// <returns>Null when it was written; why it was not otherwise.</returns>
    internal string? Paste(TypedMessage message, AgentPrompt prompt, out long typed)
    {
        ArgumentNullException.ThrowIfNull(message);
        typed = 0;
        if (!ProcessIsTheSame()) return "terminal";
        AgentEditor? editor = null;
        if (_terminal.WriteWhen(message.Paste, null, screen => (editor = AgentEditor.Read(screen, prompt.Mark))?.IsEmpty(prompt) == true, out typed, message.ClaimPaste)) return null;
        return editor is not null && !editor.IsEmpty(prompt) ? "editor_in_use" : "not_at_prompt";
    }

    /// <summary>Presses a key, if the screen is the one it is for and nobody typed anything since a paste.</summary>
    /// <param name="key">The key; empty to only look.</param>
    /// <param name="ready">Whether the screen is the one the key is for.</param>
    /// <param name="typed">What <see cref="Paste"/> counted.</param>
    /// <param name="claim">Whether the key is still wanted, asked right before it is written; null when nothing calls it back.</param>
    internal AgentTyping Press(string key, Func<TerminalScreenText, bool> ready, long typed, Func<bool>? claim = null)
    {
        if (!ProcessIsTheSame()) return AgentTyping.Interfered;
        if (_terminal.WriteWhen(key, typed, ready, out var now, claim)) return AgentTyping.Written;
        return now == typed ? AgentTyping.NotWritten : AgentTyping.Interfered;
    }

    /// <summary>What the terminal shows now.</summary>
    internal TerminalScreenText Screen() => _terminal.ReadScreen();

    /// <summary>The editor the agent shows now, or null when it shows something else.</summary>
    internal AgentEditor? Editor(char mark) => AgentEditor.Read(_terminal.ReadScreen(), mark);

    /// <summary>Whether the program asked to be told a paste from typing, as one that takes input does.</summary>
    internal bool TellsPastes() => _terminal.TellsPastes();

    /// <summary>Whether the process the host started is the one that runs now: same identifier, same start.</summary>
    internal bool ProcessIsTheSame()
    {
        if (_terminal.Ended.IsCompleted) return false;
        var started = _startTime(ProcessId);
        return started != 0 && started == ProcessStarted;
    }

    /// <summary>Calls <paramref name="listener"/> each time the conversation changes, until the result is disposed of.</summary>
    public IDisposable Subscribe(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate) _listeners.Add(listener);
        return new Subscription(this, listener);
    }

    private sealed class Subscription(TerminalAgent owner, Action listener) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) owner._listeners.Remove(listener);
        }
    }

    /// <summary>What the conversation is now.</summary>
    public AgentState State()
    {
        lock (_gate) return StateLocked();
    }

    private AgentState StateLocked()
    {
        var linked = _secret is not null && !_ended && _time.GetElapsedTime(_linkSeen) < PollHold + TimeSpan.FromSeconds(15);
        var state = _ended ? "ended" : _secret is null ? "starting" : !linked ? "unknown" : !_open ? "changing" : _asking ? "asking" : _busy ? "working" : "idle";
        return new AgentState(Launch, _generation, state, linked, _consistent && _open, _sessionId, _model, ProcessId, ProcessStarted, _more, _revision, _reset, _commandsRevision,
            state == "asking" ? _question : null, _limited);
    }

    /// <summary>What the agent gives now, each capability on its own.</summary>
    public IReadOnlyList<AgentCapability> Capabilities()
    {
        var state = State();
        return Adapter.Capabilities(state);
    }

    /// <summary>The rows that changed after a revision, the oldest first, with the state they belong to.</summary>
    /// <param name="after">The revision the caller has; 0 for every row.</param>
    public (AgentState State, AgentRow[] Rows) Read(long after)
    {
        lock (_gate)
        {
            var state = StateLocked();
            var from = after < _reset ? 0 : after;
            return (state, [.. _rows.Where(row => row.Revision > from).Select(Copy)]);
        }
    }

    private static AgentRow Copy(AgentRow row) => new()
    {
        Key = row.Key, Role = row.Role, EntryId = row.EntryId, Live = row.Live, Text = row.Text, Provisional = row.Provisional, Tools = row.Tools,
        ToolCallId = row.ToolCallId, ToolName = row.ToolName, Running = row.Running, IsError = row.IsError, Truncated = row.Truncated, Timestamp = row.Timestamp,
        Revision = row.Revision, SameUntil = row.SameUntil, PreviousRevision = row.PreviousRevision,
    };

    /// <summary>The program of the terminal has ended: the agent is gone, and what it showed stays to be read.</summary>
    internal void Ended()
    {
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
            _open = false;
            _generation++;
            _revision++;
            FailCommandsLocked("ended");
        }
        Changed();
    }

    // ---- The side of the agent: the link calls these with what the program sent. ----

    /// <summary>The first request of the program: its token is exchanged for a secret, once.</summary>
    /// <returns>The secret, or null when the request is not the first one of the process the host started.</returns>
    internal string? Hello(string token, int processId)
    {
        lock (_gate)
        {
            if (_ended || Token is null || _secret is not null || !FixedEquals(token, Token)) return null;
            // The token is in a file the program reads once and deletes. The process the request names is what the
            // program says of itself: it stops a request that is not the program by mistake, not one that lies. What
            // keeps the secret to the program is that only it could read the token.
            if (processId != ProcessId || !ProcessIsTheSame()) return null;
            _secret = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            _linkSeen = _time.GetTimestamp();
            _revision++;
        }
        Changed();
        lock (_gate) return _secret;
    }

    /// <summary>
    /// The agent is linked by the host itself, which carries its connection: there is no program to tell apart from
    /// another, and no secret to give.
    /// </summary>
    /// <returns>False when the agent has ended or is linked already.</returns>
    internal bool Linked()
    {
        lock (_gate)
        {
            if (_ended || Token is null || _secret is not null) return false;
            _secret = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            _linkSeen = _time.GetTimestamp();
            _revision++;
        }
        Changed();
        return true;
    }

    /// <summary>The link of the agent is alive: what carries it for the host says so while it listens.</summary>
    internal void Seen()
    {
        lock (_gate) _linkSeen = _time.GetTimestamp();
    }

    /// <summary>Whether a request carries the secret of this launch.</summary>
    internal bool Authorized(string? secret)
    {
        lock (_gate)
        {
            if (_secret is null || secret is null || !FixedEquals(secret, _secret)) return false;
            _linkSeen = _time.GetTimestamp();
            return true;
        }
    }

    private static bool FixedEquals(string left, string right)
        => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(left), System.Text.Encoding.UTF8.GetBytes(right));

    /// <summary>Takes the events of one request of the agent, in order.</summary>
    /// <returns>The sequence number of the last event the host has.</returns>
    internal long Accept(JsonElement events)
    {
        var changed = false;
        long sequence;
        lock (_gate)
        {
            if (events.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in events.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("seq", out var number) || !(number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var seq))) continue;
                    // A request sent twice, or late: what the host already has is not applied again.
                    if (seq <= _sequence) continue;
                    var gap = seq != _sequence + 1 && _sequence != 0;
                    _sequence = seq;
                    if (_ended) continue;
                    ApplyLocked(item, gap);
                    changed = true;
                }
            }
            sequence = _sequence;
            if (changed) _revision++;
        }
        if (changed) Changed();
        return sequence;
    }

    private void ApplyLocked(JsonElement item, bool gap)
    {
        var type = Text(item, "type");
        var epoch = item.TryGetProperty("epoch", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : -1;
        var next = _revision + 1;
        if (type == "open")
        {
            // Another conversation, or the same one after a change: what was shown belongs to the one before.
            _epoch = epoch;
            _generation++;
            _open = true;
            _consistent = false;
            (_sessionId, _sessionFile, _leafId) = (Text(item, "sessionId"), Text(item, "sessionFile"), Text(item, "leafId"));
            _busy = Flag(item, "busy");
            _asking = Flag(item, "asking");
            _question = _asking ? QuestionOf(item) : null;
            _limited = Flag(item, "limited");
            _model = ModelOf(item);
            _loadFailures = 0;
            _rows.Clear();
            _more = false;
            _reset = next;
            LoadLocked();
            return;
        }
        if (epoch != _epoch)
        {
            // What is said of a conversation the host no longer holds changes nothing. What is said of one the host
            // was never told of means its opening was lost: the one held is retired, and nothing is sent until the
            // agent opens a conversation again.
            if (epoch > _epoch && _open)
            {
                _open = false;
                _consistent = false;
                _generation++;
                FailCommandsLocked("stale");
            }
            return;
        }
        if (type == "closing")
        {
            // The agent waits for the answer to this request before it changes conversation: from here on the
            // generation that was current is refused everywhere.
            _open = false;
            _consistent = false;
            _generation++;
            foreach (var row in _rows.Where(static row => row.Provisional)) { row.Provisional = false; row.Running = false; Touch(row, next, row.Text.Length); }
            FailCommandsLocked("stale");
            return;
        }
        if (type == "exit") { _open = false; _generation++; return; }
        if (!_open) return;
        if (gap || type == "lost")
        {
            // Events are missing: the rows are read again from the agent instead of being guessed.
            _consistent = false;
            LoadLocked();
            if (type == "lost") return;
        }
        switch (type)
        {
            case "state":
                _busy = Flag(item, "busy");
                _asking = Flag(item, "asking");
                _question = _asking ? QuestionOf(item) : null;
                break;
            case "model":
                _model = ModelOf(item);
                break;
            case "commands_changed":
                _commandsRevision++;
                break;
            case "message_discard":
                // A message the agent gave up before it recorded it (an answer cut short by another message) was never
                // part of the conversation: its row goes, and the page is told the rows as a whole.
                if (item.TryGetProperty("live", out var gone) && gone.ValueKind == JsonValueKind.Number && gone.TryGetInt64(out var discarded)
                    && _rows.RemoveAll(row => row.Live == discarded && row.EntryId is null) > 0)
                {
                    _reset = next;
                    foreach (var row in _rows) row.Revision = next;
                }
                break;
            case "message_start" or "message_update" or "message_end":
                if (!item.TryGetProperty("live", out var liveValue) || !(liveValue.ValueKind == JsonValueKind.Number && liveValue.TryGetInt64(out var live))) break;
                var role = Text(item, "role") == "user" ? "user" : "assistant";
                var shown = _rows.FirstOrDefault(row => row.Live == live);
                if (shown is null)
                {
                    shown = new AgentRow { Key = "l:" + live.ToString(System.Globalization.CultureInfo.InvariantCulture), Role = role, Live = live, Provisional = true };
                    _rows.Add(shown);
                }
                if (!shown.Provisional) break; // already recorded: a late state of its writing changes nothing
                SetText(shown, Text(item, "text") ?? string.Empty, next);
                shown.Tools = ToolsOf(item);
                shown.Truncated = Flag(item, "truncated") || shown.Text.Length >= MaximumRowText;
                break;
            case "tool_start" or "tool_end":
                var call = Text(item, "toolCallId");
                if (string.IsNullOrEmpty(call)) break;
                var tool = _rows.FirstOrDefault(row => row.ToolCallId == call);
                if (tool is null)
                {
                    tool = new AgentRow { Key = "t:" + call, Role = "tool", ToolCallId = call, ToolName = Text(item, "name"), Provisional = true };
                    _rows.Add(tool);
                }
                if (!tool.Provisional) break;
                tool.Running = type == "tool_start";
                tool.IsError = Flag(item, "isError");
                SetText(tool, type == "tool_start" ? Text(item, "args") ?? string.Empty : Text(item, "text") ?? string.Empty, next);
                break;
            case "recorded":
                _leafId = Text(item, "leafId") ?? _leafId;
                if (item.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    // The entries come in the order of the conversation. One that was not shown while it was written (a
                    // turn started in Console that the agent records as its own kind of entry) goes before the row of
                    // the entry that follows it, not after the rows that are already there.
                    var fresh = new List<AgentRow>();
                    var moved = false;
                    foreach (var entry in entries.EnumerateArray())
                    {
                        var row = RecordLocked(entry, next, append: true, out var added);
                        if (row is null) continue;
                        row.SinceLoad = _loadingGeneration == _generation;
                        if (added) { fresh.Add(row); continue; }
                        if (fresh.Count == 0) continue;
                        _rows.RemoveAll(fresh.Contains);
                        _rows.InsertRange(_rows.IndexOf(row), fresh);
                        fresh.Clear();
                        moved = true;
                    }
                    if (moved || _inserted)
                    {
                        _inserted = false;
                        // The page adds rows at the end: an order that changed is told as a whole.
                        _reset = next;
                        foreach (var row in _rows) row.Revision = next;
                    }
                }
                break;
        }
        TrimLocked(next);
    }

    // A recorded entry takes the place of the row that showed it while it was written. The two are paired by what
    // the agent says they are (the number of the message, the identifier of the tool call), never by their text.
    private AgentRow? RecordLocked(JsonElement entry, long revision, bool append, out bool added)
    {
        added = false;
        var id = Text(entry, "id");
        if (string.IsNullOrEmpty(id)) return null;
        var role = Text(entry, "role");
        var row = _rows.FirstOrDefault(known => known.EntryId == id);
        // Told again while the record is read again: what was held of it is from before, and this is not.
        if (row is not null && append && (row.SinceLoad || _loadingGeneration != _generation)) return null;
        var call = role == "toolResult" ? Text(entry, "toolCallId") : null;
        // The row that showed it while it was written, when it is not the recorded one.
        AgentRow? shown = null;
        if (entry.TryGetProperty("live", out var liveValue) && liveValue.ValueKind == JsonValueKind.Number && liveValue.TryGetInt64(out var live)) shown = _rows.FirstOrDefault(candidate => candidate != row && candidate.Live == live);
        if (call is not null) shown ??= _rows.FirstOrDefault(candidate => candidate != row && candidate.ToolCallId == call && candidate.EntryId is null);
        if (row is not null && !append)
        {
            // Recorded since this reading began: it is newer than what was read, which only says where it goes.
            if (shown is not null) _rows.Remove(shown);
            Place(row);
            return row;
        }
        if (row is not null && shown is not null)
        {
            // One entry has one row: the one the user sees being written, where the entry was recorded.
            _rows.Remove(shown);
            _rows[_rows.IndexOf(row)] = shown;
            _inserted = true;
        }
        row = shown ?? row;
        if (row is not null && !append) Place(row);
        if (role == "toolResult")
        {
            added = row is null;
            row ??= Insert(new AgentRow { Key = "e:" + id, Role = "tool" }, append);
            row.ToolCallId = call;
            if (Text(entry, "toolName") is { Length: > 0 } tool) row.ToolName = tool;
            row.IsError = Flag(entry, "isError");
            row.Running = false;
        }
        else
        {
            added = row is null;
            row ??= Insert(new AgentRow { Key = "e:" + id, Role = role == "user" ? "user" : "assistant" }, append);
            row.Tools = ToolsOf(entry);
        }
        row.EntryId = id;
        row.Provisional = false;
        row.Timestamp = TimeOf(entry);
        SetText(row, Text(entry, "text") ?? string.Empty, revision);
        row.Truncated = Flag(entry, "truncated") || row.Text.Length >= MaximumRowText;
        Touch(row, revision, row.SameUntil);
        return row;
    }

    // Puts a row that is held where the record that is read has it.
    private void Place(AgentRow row)
    {
        // An entry the record holds twice stays where it was first.
        if (_rows.IndexOf(row) < _olderAt) return;
        _rows.Remove(row);
        _rows.Insert(_olderAt++, row);
    }

    private AgentRow Insert(AgentRow row, bool append)
    {
        if (!append) { _rows.Insert(_olderAt++, row); return row; }
        // The record is in the order of the conversation. What is still being written or still runs at the end is
        // recorded after this row, so this row goes before it: an agent may record a message later than it shows
        // what the message led to.
        var at = _rows.Count;
        while (at > 0 && _rows[at - 1] is { Provisional: true, EntryId: null } last && (last.Role != "tool" || last.Running)) at--;
        if (at == _rows.Count) _rows.Add(row);
        else
        {
            _rows.Insert(at, row);
            _inserted = true;
        }
        return row;
    }

    // Whether a row was recorded before rows that were already there: the page then needs the rows as a whole.
    private bool _inserted;

    private int _olderAt;

    // The oldest rows go, wherever the new ones were put: the page asks for them again from the agent. It is done once
    // everything that was told together is in its place.
    private void TrimLocked(long revision)
    {
        if (_rows.Count <= MaximumRows) return;
        _rows.RemoveRange(0, _rows.Count - MaximumRows);
        _more = true;
        _reset = revision;
        foreach (var kept in _rows) kept.Revision = revision;
    }

    private static void SetText(AgentRow row, string text, long revision)
    {
        // The agent bounds what it sends; the host does not rely on it.
        if (text.Length > MaximumRowText) text = text[..MaximumRowText];
        var same = 0;
        var limit = Math.Min(row.Text.Length, text.Length);
        // A message being written grows at its end: the page is sent what follows the part that did not change.
        if (text.AsSpan(0, limit).SequenceEqual(row.Text.AsSpan(0, limit))) same = limit;
        else while (same < limit && row.Text[same] == text[same]) same++;
        row.Text = text;
        Touch(row, revision, same);
    }

    private static void Touch(AgentRow row, long revision, int sameUntil)
    {
        if (row.Revision != revision) row.PreviousRevision = row.Revision;
        else sameUntil = Math.Min(sameUntil, row.SameUntil);
        row.Revision = revision;
        row.SameUntil = sameUntil;
    }

    // Asks the agent for the last rows of the branch it is on. The rows are consistent with the generation once they arrive.
    private void LoadLocked()
    {
        if (_loadingGeneration == _generation)
        {
            _loadAgain = true;
            return;
        }
        _loadAgain = false;
        // Only what is recorded from here on can be missing in the answer.
        foreach (var row in _rows) row.SinceLoad = false;
        var generation = _loadingGeneration = _generation;
        var epoch = _epoch;
        var task = EnqueueLocked(new JsonObject { ["type"] = "branch", ["epoch"] = epoch, ["count"] = MaximumLoadedRows });
        _ = task.ContinueWith(done =>
        {
            var changed = false;
            _ = done.Exception; // a load that failed is handled below, not left unobserved
            lock (_gate)
            {
                if (_loadingGeneration == generation) _loadingGeneration = 0;
                // Another conversation was opened meanwhile: it asked for its own rows.
                if (generation != _generation) return;
                if (_loadAgain && _open && !_ended)
                {
                    LoadLocked();
                    return;
                }
                if (!(done.IsCompletedSuccessfully && Text(done.Result, "status") == "ok" && done.Result.TryGetProperty("entries", out var loaded) && loaded.ValueKind == JsonValueKind.Array))
                {
                    // The agent did not give the rows. It is asked again a few times, then at the next thing it says is missing.
                    if (_open && !_ended && ++_loadFailures <= 3) LoadLocked();
                    return;
                }
                _loadFailures = 0;
                var next = ++_revision;
                // What the agent recorded replaces what was held, but for what is still being written.
                // A row recorded since the record was asked for stays too: the answer may have been made before it.
                _rows.RemoveAll(static row => !row.Provisional && !row.SinceLoad);
                _olderAt = 0;
                // No more than was asked for, whatever the answer holds.
                foreach (var entry in loaded.EnumerateArray().Take(MaximumLoadedRows)) RecordLocked(entry, next, append: false, out _);
                _more = Flag(done.Result, "more");
                _reset = next;
                foreach (var row in _rows) (row.Revision, row.SinceLoad) = (next, false);
                TrimLocked(next);
                _consistent = true;
                changed = true;
            }
            if (changed) Changed();
        }, TaskScheduler.Default);
    }

    /// <summary>The commands that wait for the agent, held until there is one or the time runs out.</summary>
    internal async Task<JsonArray> PollAsync(CancellationToken cancellationToken)
    {
        Task wake;
        lock (_gate)
        {
            if (TakeLocked() is { Count: > 0 } ready) return ready;
            wake = _wake.Task;
        }
        try { await wake.WaitAsync(PollHold, _time, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { }
        lock (_gate) return TakeLocked();
    }

    private JsonArray TakeLocked()
    {
        var commands = new JsonArray();
        foreach (var pending in _queue)
        {
            pending.Sent = true;
            // What answers it in this process knows from this how long it is still waited for, however late it reads it.
            pending.Command["given"] = (long)_time.GetElapsedTime(0, pending.At).TotalMilliseconds;
            commands.Add(pending.Command.DeepClone());
        }
        _queue.Clear();
        if (_wake.Task.IsCompleted) _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return commands;
    }

    /// <summary>The answer of the agent to a command.</summary>
    internal void Result(string id, JsonElement result)
    {
        Pending? pending;
        lock (_gate)
        {
            if (!_commands.Remove(id, out pending)) return;
        }
        pending.Result.TrySetResult(result.Clone());
    }

    private Task<JsonElement> EnqueueLocked(JsonObject command)
    {
        if (_commands.Count >= MaximumPendingCommands) return Task.FromException<JsonElement>(new InvalidOperationException("Too many commands wait for the agent."));
        var id = Launch[..8] + "-" + (++_commandNumber).ToString(System.Globalization.CultureInfo.InvariantCulture);
        command["id"] = id;
        var pending = new Pending(command) { At = _time.GetTimestamp() };
        _commands[id] = pending;
        _queue.Add(pending);
        _wake.TrySetResult();
        // An agent that does not answer leaves the command without a result: for a message, that is an uncertain delivery.
        _ = Task.Delay(CommandPatience, _time).ContinueWith(_ =>
        {
            // Under the lock that gives commands to the agent: a command that was not taken by now is never taken,
            // so "not sent" is true of it.
            lock (_gate)
            {
                _commands.Remove(id);
                _queue.Remove(pending);
                pending.Result.TrySetException(new TimeoutException(pending.Sent ? "sent" : "not_sent"));
            }
        }, TaskScheduler.Default);
        return pending.Result.Task;
    }

    private void FailCommandsLocked(string reason)
    {
        // A command the agent already took may have been carried out: nobody knows, and it is said so.
        foreach (var pending in _commands.Values) pending.Result.TrySetException(pending.Sent ? new TimeoutException("sent") : new InvalidOperationException(reason));
        _commands.Clear();
        _queue.Clear();
    }

    // ---- The side of the page. ----

    /// <summary>Sends what the user wrote to the conversation it was written for.</summary>
    /// <param name="generation">The conversation the draft was written for.</param>
    /// <param name="text">The message.</param>
    /// <returns>What came of it. Nothing is sent again by the host, whatever the result.</returns>
    public async Task<AgentSendResult> SendAsync(long generation, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Task<JsonElement> task;
        lock (_gate)
        {
            // Checked here, where the command is given to the agent, and again by the agent where it delivers it.
            if (_ended) return new("refused", "ended");
            if (_secret is null) return new("refused", "not_linked");
            if (generation != _generation || !_open) return new("refused", "stale");
            if (!_consistent) return new("refused", "loading");
            if (_asking) return new("refused", "asking");
            if (!ProcessIsTheSame()) return new("refused", "process_changed");
            if (Adapter.Capabilities(StateLocked()).FirstOrDefault(static capability => capability.Id == AgentCapabilities.Submit)?.State != AgentCapabilities.Supported)
                return new("refused", "unsupported");
            task = EnqueueLocked(new JsonObject { ["type"] = "send", ["epoch"] = _epoch, ["text"] = text });
        }
        try
        {
            var result = await task.ConfigureAwait(false);
            return new(Text(result, "status") is "delivered" or "queued" or "console" or "refused" or "failed" ? Text(result, "status")! : "uncertain", Text(result, "reason"));
        }
        catch (TimeoutException exception)
        {
            // The agent never took the command: nothing was delivered. It took it and did not answer: nobody knows.
            return exception.Message == "not_sent" ? new("refused", "not_linked") : new("uncertain", "no_answer");
        }
        catch (InvalidOperationException exception) { return new("refused", exception.Message); }
    }

    /// <summary>Answers what the agent asks, for the user who chose the answer in Chat.</summary>
    /// <param name="generation">The conversation the question was shown in.</param>
    /// <param name="question">The question, as the state named it.</param>
    /// <param name="answer"><c>allow</c> or <c>deny</c> for a permission; the identifier of the option for a choice.</param>
    /// <returns><c>answered</c>, or <c>refused</c> with why: nothing is answered twice, and nothing the agent no longer asks; <c>uncertain</c> when nobody knows whether the agent took the answer.</returns>
    public async Task<AgentSendResult> AnswerAsync(long generation, string question, string answer)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(answer);
        Task<JsonElement> task;
        lock (_gate)
        {
            if (_ended) return new("refused", "ended");
            if (_secret is null) return new("refused", "not_linked");
            if (generation != _generation || !_open) return new("refused", "stale");
            // Only what is asked now, and only with an answer it offers.
            if (!_asking || _question is not { } asked || asked.Id != question) return new("refused", "not_asked");
            if (asked.Kind == "choice" ? !asked.Options.Any(option => option.Id == answer) : answer is not ("allow" or "deny")) return new("refused", "invalid");
            if (!ProcessIsTheSame()) return new("refused", "process_changed");
            task = EnqueueLocked(new JsonObject { ["type"] = "answer", ["epoch"] = _epoch, ["question"] = question, ["answer"] = answer });
        }
        try
        {
            var result = await task.ConfigureAwait(false);
            return new(Text(result, "status") is "answered" or "refused" ? Text(result, "status")! : "uncertain", Text(result, "reason"));
        }
        catch (TimeoutException exception)
        {
            // As for a message: an answer the agent never took was not given, one it took may have been.
            return exception.Message == "not_sent" ? new("refused", "not_linked") : new("uncertain", "no_answer");
        }
        catch (InvalidOperationException exception) { return new("refused", exception.Message); }
    }

    /// <summary>The commands the running agent lists for what follows a slash.</summary>
    /// <param name="generation">The conversation the list is for.</param>
    /// <param name="query">What was typed after the slash.</param>
    /// <returns>The commands, or null when the agent gives no list now.</returns>
    public async Task<IReadOnlyList<AgentCommand>?> CommandsAsync(long generation, string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        Task<JsonElement> task;
        lock (_gate)
        {
            if (_ended || _secret is null || generation != _generation || !_open) return null;
            task = EnqueueLocked(new JsonObject { ["type"] = "commands", ["epoch"] = _epoch, ["query"] = query });
        }
        try
        {
            var result = await task.ConfigureAwait(false);
            if (Text(result, "status") != "ok" || !result.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
            var commands = new List<AgentCommand>();
            foreach (var item in items.EnumerateArray())
            {
                if (Text(item, "value") is not { Length: > 0 } name || name.Any(char.IsControl) || name.Any(char.IsWhiteSpace)) continue;
                commands.Add(new AgentCommand("/" + name, Text(item, "label") ?? name, Text(item, "description") ?? string.Empty));
            }
            return commands;
        }
        catch (Exception exception) when (exception is TimeoutException or InvalidOperationException) { return null; }
    }

    private void Changed()
    {
        Action[] listeners;
        lock (_gate) listeners = [.. _listeners];
        foreach (var listener in listeners) listener();
    }

    private static string? Text(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null
            : null;

    // An agent gives the time of a message as text or as milliseconds since 1970; the page reads one form.
    private static string? TimeOf(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("timestamp", out var value))
        {
            return null;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            return DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var milliseconds) && milliseconds is > 0 and < 253402300800000
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).ToString("O", System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static bool Flag(JsonElement item, string name)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // What the agent asks, when it says so in words the page can show: bounded, whatever the agent sends.
    private static AgentQuestion? QuestionOf(JsonElement item)
    {
        if (!item.TryGetProperty("question", out var question) || question.ValueKind != JsonValueKind.Object || Text(question, "id") is not { Length: > 0 and <= 128 } id) return null;
        var options = new List<AgentOption>();
        var whole = true;
        if (question.TryGetProperty("options", out var given) && given.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in given.EnumerateArray())
            {
                if (Text(option, "id") is { Length: > 0 and <= 128 } named && Text(option, "label") is { Length: > 0 and <= MaximumOptionText } label && (Text(option, "description") ?? string.Empty) is { Length: <= MaximumOptionText } description && options.Count < MaximumOptions && !options.Exists(known => known.Id == named))
                    options.Add(new AgentOption(named, label, description));
                else whole = false;
            }
        }
        var (title, text) = (Text(question, "title") ?? string.Empty, Text(question, "text") ?? string.Empty);
        var kind = Text(question, "kind") == "choice" ? "choice" : "permission";
        // What cannot be seen would make two things look alike.
        whole &= !HasHidden(title) && !HasHidden(text) && !options.Exists(option => HasHidden(option.Label) || HasHidden(option.Description) || options.Exists(other => other != option && LooksSame(other.Label, option.Label)));
        return !whole || title.Length > MaximumOptionText || text.Length == 0 || text.Length > MaximumQuestionText || (kind == "choice" && options.Count == 0) ? null
            : new AgentQuestion(id, kind, title, text, options);
    }

    /// <summary>Whether a letter draws nothing, or changes the order in which the rest is read.</summary>
    internal static bool Hidden(char letter)
        => (char.IsControl(letter) && letter is not ('\n' or '\t')) || (char.IsWhiteSpace(letter) && letter is not (' ' or '\n' or '\t')) || char.GetUnicodeCategory(letter) == System.Globalization.UnicodeCategory.Format
            // Letters that are blank, and the first half of the tags no font draws.
            || letter is '\u034F' or '\u115F' or '\u1160' or '\u3164' or '\uFFA0' or '\uDB40';

    /// <summary>Whether a text holds something that draws nothing. What only gives a symbol its colors is drawn with it.</summary>
    internal static bool HasHidden(string text)
    {
        var runes = text.EnumerateRunes().ToArray();
        for (var index = 0; index < runes.Length; index++)
        {
            var rune = runes[index];
            if (rune.Value is 0xFE0E or 0xFE0F ? index == 0 || !IsColored(runes[index - 1], index + 1 < runes.Length ? runes[index + 1].Value : 0) : IsIgnored(rune) || (rune.IsBmp && Hidden((char)rune.Value))) return true;
        }
        return false;
    }

    // Whether a letter is one Unicode gives a colored form: a symbol, some signs, and a digit inside a key.
    private static bool IsColored(Rune rune, int next)
        => Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.OtherSymbol
            || (Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.MathSymbol && rune.Value is >= 0x2190 and <= 0x2BFF)
            || rune.Value is 0x203C or 0x2049 or 0x2139 or 0x3030
            || (next == 0x20E3 && rune.Value is '#' or '*' or (>= '0' and <= '9'));

    /// <summary>Whether two texts cannot be told apart by who reads them: the same letters, but for their blanks and what draws nothing.</summary>
    internal static bool LooksSame(string left, string right) => Drawn(left) == Drawn(right);

    private static string Drawn(string text)
        => string.Concat(text.EnumerateRunes().Where(static rune => !Rune.IsWhiteSpace(rune) && !IsIgnored(rune) && !(rune.IsBmp && Hidden((char)rune.Value)))).Normalize();

    // What Unicode says to draw nothing for, beside what Hidden names, and what it says is no letter: a text with one
    // of those cannot be brought to one form.
    private static bool IsIgnored(Rune rune)
        => Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.Format
            || rune.Value is (>= 0xFE00 and <= 0xFE0F) or (>= 0x180B and <= 0x180F) or 0x17B4 or 0x17B5 or 0x2065 or (>= 0xFFF0 and <= 0xFFF8) or (>= 0xE0000 and <= 0xE0FFF)
            || (rune.Value & 0xFFFE) == 0xFFFE || rune.Value is >= 0xFDD0 and <= 0xFDEF;

    private static string? ModelOf(JsonElement item)
        => item.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.Object ? Text(model, "id") : null;

    private static IReadOnlyList<AgentToolCall> ToolsOf(JsonElement item)
    {
        if (!item.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array) return [];
        var calls = new List<AgentToolCall>();
        foreach (var tool in tools.EnumerateArray().Take(64))
        {
            if (Text(tool, "id") is not { Length: > 0 } id) continue;
            var arguments = Text(tool, "args") ?? string.Empty;
            calls.Add(new AgentToolCall(id, Text(tool, "name") ?? string.Empty, arguments.Length > 16 * 1024 ? arguments[..(16 * 1024)] : arguments));
        }
        return calls;
    }
}
