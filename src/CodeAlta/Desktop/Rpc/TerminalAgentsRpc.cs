using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Terminals;
using CodeAlta.Desktop.Terminals.Agents;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The page's side of the agents that run in terminals: which can be started, starting one, and the Chat view of
/// one: its conversation as the agent reports it, sending it a message, the commands it lists. Nothing here
/// touches the process of an agent: the terminal owns it, and a view of the page is only a view.
/// </summary>
[NeoRpcService("terminalAgents", Version = 1)]
internal sealed class TerminalAgentsService
{
    /// <summary>The longest message one call sends, in UTF-16 units.</summary>
    internal const int MaximumMessageUnits = 256 * 1024;
    /// <summary>The longest text typed after a slash that is looked up.</summary>
    internal const int MaximumQueryUnits = 200;

    private readonly DesktopTerminalAgents? _agents;
    private readonly ProjectCatalog? _projects;
    private readonly string? _epoch;

    /// <summary>Creates an unavailable service for launches without an owned host.</summary>
    internal TerminalAgentsService()
    {
    }

    /// <summary>Creates the service for an owned host.</summary>
    /// <param name="agents">The agents of the terminals of the application.</param>
    /// <param name="projects">The host's project catalog, used to resolve a project id to its folder.</param>
    /// <param name="epoch">The host epoch that requests must name.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="epoch"/> is blank.</exception>
    internal TerminalAgentsService(DesktopTerminalAgents agents, ProjectCatalog projects, string epoch)
    {
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        (_agents, _projects, _epoch) = (agents, projects, epoch);
    }

    /// <summary>The agents that can be started in a terminal on this machine.</summary>
    [NeoRpcMethod("available")]
    public Task<TerminalAgentsAvailableResponse> AvailableAsync(TerminalAgentsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return Task.FromResult(new TerminalAgentsAvailableResponse(refused, []));
        // Looking for the programs reads the folders of the path.
        return Task.Run(() => new TerminalAgentsAvailableResponse("ok", [.. _agents!.Available().Select(static agent => new TerminalAgentOption(agent.Id, agent.Name, agent.Links))]), cancellationToken);
    }

    /// <summary>Starts an agent as the program of a new terminal, in the folder of a project or of the user.</summary>
    [NeoRpcMethod("start")]
    public async Task<TerminalAgentStartResponse> StartAsync(TerminalAgentStartRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!Identifier(request.Agent) || request.ProjectId is not null && !Identifier(request.ProjectId)) return new("invalid", null);
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (request.ProjectId is not null)
        {
            var project = await SettingsProjectScope.ResolveAsync(_projects!, request.ProjectId, allowArchived: false, cancellationToken).ConfigureAwait(false);
            if (project.Status != "ok") return new(project.Status, null);
            folder = project.Root ?? folder;
        }
        // Starting a program is not for the thread of the window.
        var (status, terminal) = await Task.Run(() => _agents!.Start(request.Agent!, new TerminalRequest(request.ProjectId, null, folder, null, null, Agent: false,
            request.Columns ?? 0, request.Rows ?? 0, Integration: false)), cancellationToken).ConfigureAwait(false);
        return new(status, terminal?.Id);
    }

    /// <summary>Which terminals run an agent, by the identifier of the terminal.</summary>
    [NeoRpcMethod("kinds")]
    public TerminalAgentKindsResponse Kinds(TerminalAgentKindsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, []);
        var kinds = new List<TerminalAgentKind>();
        foreach (var id in (request.Terminals ?? []).Take(DesktopTerminals.MaximumTerminals))
        {
            if (Identifier(id) && _agents!.Find(id) is { } agent) kinds.Add(new TerminalAgentKind(id, agent.Adapter.Id, agent.Adapter.Name));
        }
        return new("ok", [.. kinds]);
    }

    /// <summary>
    /// The conversation of the agent of a terminal, as it changes: first what it is, then the rows that changed and
    /// the state. Only the terminal the page asks for is told, to the page that asks.
    /// </summary>
    [NeoRpcMethod("watch")]
    public NeoRpcChannel<TerminalAgentEvent> Watch(TerminalAgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(WatchAsync(request, cancellationToken), DesktopJsonContext.Default.TerminalAgentEvent);
    }

    internal async IAsyncEnumerable<TerminalAgentEvent> WatchAsync(TerminalAgentRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Refuse(request.ExpectedEpoch) is not null || !Identifier(request.Terminal) || _agents!.Find(request.Terminal) is not { } agent) yield break;
        var wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
        using var subscription = agent.Subscribe(() => wake.Writer.TryWrite(true));
        long seen = 0;
        string? told = null;
        // What the page has of each row: the text that follows is sent alone when the page has the text before it.
        var sent = new Dictionary<string, long>(StringComparer.Ordinal);
        while (!cancellationToken.IsCancellationRequested)
        {
            var (state, rows) = agent.Read(seen);
            var reset = seen < state.Reset;
            if (reset) sent.Clear();
            // The state also changes with the clock alone: an agent that stopped reporting says nothing.
            if (state.Revision != seen || state.State != told)
            {
                told = state.State;
                var items = new TerminalAgentRow[rows.Length];
                for (var index = 0; index < rows.Length; index++)
                {
                    var row = rows[index];
                    var from = sent.TryGetValue(row.Key, out var had) && had == row.PreviousRevision ? row.SameUntil : 0;
                    sent[row.Key] = row.Revision;
                    items[index] = new TerminalAgentRow(row.Key, row.Role, row.EntryId, from, row.Text[from..], row.Provisional,
                        [.. row.Tools.Select(static tool => new TerminalAgentTool(tool.Id, tool.Name, tool.Arguments))], row.ToolName, row.Running, row.IsError, row.Truncated, row.Timestamp);
                }
                seen = state.Revision;
                yield return new TerminalAgentEvent(reset, Describe(agent, state), items);
            }
            // A change every 50 ms at most: a message being written is drawn at the pace it can be read.
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            if (agent.State().Revision == seen)
            {
                var closed = false;
                using var look = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                look.CancelAfter(TimeSpan.FromSeconds(5));
                try { closed = !await wake.Reader.WaitToReadAsync(look.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { /* time to look at the state again */ }
                if (closed) yield break;
            }
            while (wake.Reader.TryRead(out _)) { }
        }
    }

    /// <summary>Sends what the user wrote to the agent, for the conversation it was written for. Nothing is sent twice.</summary>
    [NeoRpcMethod("send")]
    public async Task<TerminalAgentSendResponse> SendAsync(TerminalAgentSendRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!Identifier(request.Terminal) || request.Text is not { Length: > 0 and <= MaximumMessageUnits } text || string.IsNullOrWhiteSpace(text)) return new("invalid", null);
        if (_agents!.Find(request.Terminal) is not { } agent) return new("not_found", null);
        // The message is for one start of the program: another one in the same terminal is another agent.
        if (!string.Equals(request.Launch, agent.Launch, StringComparison.Ordinal)) return new("refused", "stale");
        var result = await agent.SendAsync(request.Generation, text).ConfigureAwait(false);
        return new(result.Status, result.Reason);
    }

    /// <summary>The commands the running agent lists for what follows a slash, as the agent gives them.</summary>
    [NeoRpcMethod("commands")]
    public async Task<TerminalAgentCommandsResponse> CommandsAsync(TerminalAgentCommandsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, []);
        if (!Identifier(request.Terminal) || request.Query is not { Length: <= MaximumQueryUnits } query) return new("invalid", []);
        if (_agents!.Find(request.Terminal) is not { } agent) return new("not_found", []);
        if (!string.Equals(request.Launch, agent.Launch, StringComparison.Ordinal)) return new("stale", []);
        var commands = await agent.CommandsAsync(request.Generation, query).ConfigureAwait(false);
        return commands is null ? new("unavailable", []) : new("ok", [.. commands.Select(static command => new TerminalAgentCommandItem(command.Insert, command.Label, command.Description))]);
    }

    /// <summary>Answers what the agent asks in its Console, with the answer the user chose in Chat.</summary>
    [NeoRpcMethod("answer")]
    public async Task<TerminalAgentSendResponse> AnswerAsync(TerminalAgentAnswerRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Refuse(request.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!Identifier(request.Terminal) || !Identifier(request.Question) || request.Answer is not { Length: > 0 and <= MaximumQueryUnits } answer) return new("invalid", null);
        if (_agents!.Find(request.Terminal) is not { } agent) return new("not_found", null);
        if (!string.Equals(request.Launch, agent.Launch, StringComparison.Ordinal)) return new("refused", "stale");
        var result = await agent.AnswerAsync(request.Generation, request.Question!, answer).ConfigureAwait(false);
        return new(result.Status, result.Reason);
    }

    private static TerminalAgentStateItem Describe(TerminalAgent agent, AgentState state)
        => new(agent.Adapter.Id, agent.Adapter.Name, state.Launch, checked((int)state.Generation), state.State, state.Linked, state.Consistent, state.SessionId, state.Model,
            state.ProcessId, state.ProcessStarted.ToString(System.Globalization.CultureInfo.InvariantCulture), state.More, checked((int)state.CommandsRevision),
            [.. agent.Adapter.Capabilities(state).Select(static capability => new TerminalAgentCapability(capability.Id, capability.State, capability.Reason))],
            state.Question is { } question ? new TerminalAgentQuestion(question.Id, question.Kind, question.Title, question.Text, [.. question.Options.Select(static option => new TerminalAgentAnswerOption(option.Id, option.Label, option.Description))]) : null);

    private string? Refuse(string? expectedEpoch)
        => _agents is null ? "unavailable" : string.Equals(expectedEpoch, _epoch, StringComparison.Ordinal) ? null : "stale_epoch";

    private static bool Identifier(string? value)
        => value is { Length: > 0 and <= TerminalsService.MaximumIdUnits } && !value.Any(char.IsControl);
}

/// <summary>A request about the agents as a whole.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
internal sealed record TerminalAgentsRequest(string? ExpectedEpoch);

/// <summary>An agent that can be started.</summary>
/// <param name="Id">Its identifier.</param>
/// <param name="Name">Its name.</param>
/// <param name="Chat">Whether it is started with what gives it a Chat view.</param>
internal sealed record TerminalAgentOption(string Id, string Name, bool Chat);

/// <summary>The agents that can be started.</summary>
/// <param name="Status"><c>ok</c>, <c>unavailable</c> or <c>stale_epoch</c>.</param>
/// <param name="Agents">The agents found on this machine.</param>
internal sealed record TerminalAgentsAvailableResponse(string Status, TerminalAgentOption[] Agents);

/// <summary>An agent to start in a new terminal.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
/// <param name="Agent">The identifier of the agent.</param>
/// <param name="ProjectId">The project the terminal is listed under and whose folder it starts in, or null for the folder of the user.</param>
/// <param name="Columns">The width of the screen, when the page knows it.</param>
/// <param name="Rows">The height of the screen, when the page knows it.</param>
internal sealed record TerminalAgentStartRequest(string? ExpectedEpoch, string? Agent, string? ProjectId, int? Columns, int? Rows);

/// <summary>The terminal an agent was started in.</summary>
/// <param name="Status"><c>ok</c>; <c>unknown_agent</c>, <c>not_installed</c>; or a status of the creation of a terminal.</param>
/// <param name="Terminal">The identifier of the terminal, with <c>ok</c>.</param>
internal sealed record TerminalAgentStartResponse(string Status, string? Terminal);

/// <summary>Terminals of which the page asks whether they run an agent.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
/// <param name="Terminals">Their identifiers.</param>
internal sealed record TerminalAgentKindsRequest(string? ExpectedEpoch, string[]? Terminals);

/// <summary>The agent a terminal runs.</summary>
/// <param name="Terminal">The terminal.</param>
/// <param name="Agent">The identifier of the agent.</param>
/// <param name="Name">The name of the agent.</param>
internal sealed record TerminalAgentKind(string Terminal, string Agent, string Name);

/// <summary>The terminals that run an agent, among those asked.</summary>
/// <param name="Status"><c>ok</c>, <c>unavailable</c> or <c>stale_epoch</c>.</param>
/// <param name="Agents">One entry per terminal that runs an agent.</param>
internal sealed record TerminalAgentKindsResponse(string Status, TerminalAgentKind[] Agents);

/// <summary>A request about the agent of one terminal.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
/// <param name="Terminal">The terminal.</param>
internal sealed record TerminalAgentRequest(string? ExpectedEpoch, string? Terminal);

/// <summary>One thing the agent gives or not.</summary>
/// <param name="Id">The capability.</param>
/// <param name="State"><c>supported</c>, <c>unavailable</c>, <c>temporarily_unavailable</c>, <c>denied</c> or <c>unknown</c>.</param>
/// <param name="Reason">Why, as a short code, when it is not supported.</param>
internal sealed record TerminalAgentCapability(string Id, string State, string? Reason);

/// <summary>What the conversation of an agent is now.</summary>
/// <param name="Agent">The identifier of the agent.</param>
/// <param name="Name">Its name.</param>
/// <param name="Launch">The start of the program: what is sent names it.</param>
/// <param name="Generation">The conversation the process is in: what is sent names it, and it never changes with the view.</param>
/// <param name="State"><c>starting</c>, <c>idle</c>, <c>working</c>, <c>asking</c>, <c>changing</c>, <c>ended</c> or <c>unknown</c>.</param>
/// <param name="Linked">Whether the agent reports now.</param>
/// <param name="Consistent">Whether the rows are those of <paramref name="Generation"/>.</param>
/// <param name="SessionId">The identifier the agent gives its conversation.</param>
/// <param name="Model">The model the agent says it uses.</param>
/// <param name="ProcessId">The process of the agent, which the terminal started.</param>
/// <param name="ProcessStarted">When that process started, in ticks of UTC as decimal text; <c>0</c> when unknown.</param>
/// <param name="More">Whether the record has rows before the oldest one given.</param>
/// <param name="CommandsRevision">Changes when the agent says its commands changed.</param>
/// <param name="Capabilities">What the agent gives, each on its own.</param>
/// <param name="Question">What the agent asks now, when Chat can answer it; null otherwise.</param>
internal sealed record TerminalAgentStateItem(string Agent, string Name, string Launch, int Generation, string State, bool Linked, bool Consistent, string? SessionId, string? Model,
    int ProcessId, string ProcessStarted, bool More, int CommandsRevision, TerminalAgentCapability[] Capabilities, TerminalAgentQuestion? Question);

/// <summary>Something the agent asks, which Chat can answer.</summary>
/// <param name="Id">What names the question for its answer.</param>
/// <param name="Kind"><c>permission</c>: answered <c>allow</c> or <c>deny</c>. <c>choice</c>: answered with the identifier of one of <paramref name="Options"/>.</param>
/// <param name="Title">What it is about.</param>
/// <param name="Text">What is asked.</param>
/// <param name="Options">The answers of a choice.</param>
internal sealed record TerminalAgentQuestion(string Id, string Kind, string Title, string Text, TerminalAgentAnswerOption[] Options);

/// <summary>An answer of a choice.</summary>
/// <param name="Id">What names it when it is chosen.</param>
/// <param name="Label">What it says, as the agent words it.</param>
/// <param name="Description">What the agent says it means, or nothing.</param>
internal sealed record TerminalAgentAnswerOption(string Id, string Label, string Description);

/// <summary>An answer to what an agent asks.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
/// <param name="Terminal">The terminal.</param>
/// <param name="Launch">The start of the program the question was shown for.</param>
/// <param name="Generation">The conversation the question was shown in.</param>
/// <param name="Question">The question.</param>
/// <param name="Answer"><c>allow</c> or <c>deny</c>, or the identifier of the option of a choice.</param>
internal sealed record TerminalAgentAnswerRequest(string? ExpectedEpoch, string? Terminal, string? Launch, int Generation, string? Question, string? Answer);

/// <summary>A tool call of a message.</summary>
/// <param name="Id">The identifier of the call.</param>
/// <param name="Name">The tool.</param>
/// <param name="Arguments">Its arguments, as JSON text.</param>
internal sealed record TerminalAgentTool(string Id, string Name, string Arguments);

/// <summary>A row of the conversation that changed.</summary>
/// <param name="Key">What names the row, from when it is first shown.</param>
/// <param name="Role"><c>user</c>, <c>assistant</c> or <c>tool</c>.</param>
/// <param name="EntryId">The identifier of its record, once the agent recorded it.</param>
/// <param name="TextFrom">How many characters of the text the page has stay: <paramref name="Text"/> follows them.</param>
/// <param name="Text">The text from <paramref name="TextFrom"/> on.</param>
/// <param name="Provisional">Whether the agent has not recorded the row yet.</param>
/// <param name="Tools">The tool calls of an assistant message.</param>
/// <param name="ToolName">The tool of a tool row.</param>
/// <param name="Running">Whether the tool of a tool row runs.</param>
/// <param name="IsError">Whether the call of a tool row failed.</param>
/// <param name="Truncated">Whether the agent cut the text.</param>
/// <param name="Timestamp">When the agent recorded it.</param>
internal sealed record TerminalAgentRow(string Key, string Role, string? EntryId, int TextFrom, string Text, bool Provisional, TerminalAgentTool[] Tools,
    string? ToolName, bool Running, bool IsError, bool Truncated, string? Timestamp);

/// <summary>What changed in the conversation of an agent.</summary>
/// <param name="Reset">Whether the rows the page has are replaced by those given here.</param>
/// <param name="State">What the conversation is now.</param>
/// <param name="Rows">The rows that changed, the oldest first.</param>
internal sealed record TerminalAgentEvent(bool Reset, TerminalAgentStateItem State, TerminalAgentRow[] Rows);

/// <summary>A message for an agent.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
/// <param name="Terminal">The terminal.</param>
/// <param name="Launch">The start of the program the draft was written for.</param>
/// <param name="Generation">The conversation the draft was written for.</param>
/// <param name="Text">The message.</param>
internal sealed record TerminalAgentSendRequest(string? ExpectedEpoch, string? Terminal, string? Launch, int Generation, string? Text);

/// <summary>What came of a message.</summary>
/// <param name="Status">
/// <c>answered</c> (a question was answered), <c>delivered</c> (the agent started on it), <c>queued</c> (the agent keeps it for after what it does now), <c>refused</c>
/// (nothing was sent), <c>console</c> (it is in the editor of the agent, where the user sends it), <c>uncertain</c> (nobody knows: it is not sent again), <c>failed</c>; or <c>unavailable</c>,
/// <c>stale_epoch</c>, <c>invalid</c>, <c>not_found</c>.
/// </param>
/// <param name="Reason">Why, as a short code.</param>
internal sealed record TerminalAgentSendResponse(string Status, string? Reason);

/// <summary>What follows a slash in a draft.</summary>
/// <param name="ExpectedEpoch">The host epoch the page read.</param>
/// <param name="Terminal">The terminal.</param>
/// <param name="Launch">The start of the program.</param>
/// <param name="Generation">The conversation.</param>
/// <param name="Query">What was typed after the slash.</param>
internal sealed record TerminalAgentCommandsRequest(string? ExpectedEpoch, string? Terminal, string? Launch, int Generation, string? Query);

/// <summary>A command the agent lists.</summary>
/// <param name="Insert">What is written in the draft.</param>
/// <param name="Label">Its name.</param>
/// <param name="Description">What the agent says of it.</param>
internal sealed record TerminalAgentCommandItem(string Insert, string Label, string Description);

/// <summary>The commands the agent lists.</summary>
/// <param name="Status"><c>ok</c>; <c>unavailable</c> when the agent gives no list now; <c>stale</c>, <c>stale_epoch</c>, <c>invalid</c>, <c>not_found</c>.</param>
/// <param name="Commands">The commands, in the order of the agent.</param>
internal sealed record TerminalAgentCommandsResponse(string Status, TerminalAgentCommandItem[] Commands);
