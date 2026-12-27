namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What an adapter is given to start its agent once.</summary>
/// <param name="Executable">The program of the agent, as it was found.</param>
/// <param name="Folder">The folder the agent starts in.</param>
/// <param name="Launch">The identifier of this start.</param>
/// <param name="LinkUrl">Where the agent reports to the host, or null when the host listens to no agent.</param>
/// <param name="Token">The credential of the first request of the agent, or null.</param>
/// <param name="Resources">The folder the files the agent is started with are written in, or null when they cannot be written.</param>
internal sealed record AgentLaunch(string Executable, string Folder, string Launch, string? LinkUrl, string? Token, string? Resources);

/// <summary>
/// What CodeAlta knows of one terminal coding agent: how it is found, how it is started so that it reports to the
/// host, and what it can give the Chat view. Everything that differs from one agent to another is here; the
/// page and the rest of the host name no agent.
/// </summary>
internal abstract class TerminalAgentAdapter
{
    /// <summary>The variables an agent started with a link finds the host with. The program removes them from its environment as it starts.</summary>
    internal const string LinkVariable = "CODEALTA_AGENT_LINK", LaunchVariable = "CODEALTA_AGENT_LAUNCH", TokenFileVariable = "CODEALTA_AGENT_TOKEN_FILE",
        KindVariable = "CODEALTA_AGENT_KIND";

    /// <summary>The identifier of the agent.</summary>
    public abstract string Id { get; }

    /// <summary>The name of the agent, as its maker writes it.</summary>
    public abstract string Name { get; }

    /// <summary>The names its program can have on the path, the preferred one first.</summary>
    public abstract IReadOnlyList<string> Executables { get; }

    /// <summary>Whether the agent is started with something that reports to the host.</summary>
    public abstract bool Links { get; }

    /// <summary>
    /// Starts what carries the link of one start for the host, for an agent that reports through nothing of its own.
    /// The token of the launch is what its program names itself with.
    /// </summary>
    /// <returns>The relay, whose address the program is then started with; null for an agent that needs none, or when it could not be started.</returns>
    public virtual ITerminalAgentRelay? Relay(AgentLaunch launch) => null;

    /// <summary>The program of one start of the agent, with what it is given for this start only: nothing is installed or written in the configuration of the user.</summary>
    public abstract TerminalProgram Launch(AgentLaunch launch);

    /// <summary>What the agent gives the Chat view in a state of its conversation.</summary>
    public abstract IReadOnlyList<AgentCapability> Capabilities(AgentState state);

    /// <summary>The capabilities of an agent that only has its Console.</summary>
    protected static IReadOnlyList<AgentCapability> ConsoleOnly(string reason)
        => [.. AgentCapabilities.All.Select(id => new AgentCapability(id, AgentCapabilities.Unavailable, reason))];

    /// <summary>Writes a file an agent is started with, when it is not there with the same content.</summary>
    /// <returns>The path of the file, or null when it could not be written.</returns>
    protected static string? Resource(string? folder, string name, string content)
    {
        if (folder is null) return null;
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal)) CodeAlta.Core.IO.SafeFile.WriteAllText(path, content);
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the credential of the first request of a launch in a file only this user reads. The program reads it
    /// once and deletes it: the environment of a process can be read for as long as it lives, a deleted file cannot.
    /// </summary>
    /// <returns>The path of the file, or null when it could not be written.</returns>
    protected static string? Credential(string? folder, string launch, string token) => Private(folder, "link-" + launch + ".token", token);

    /// <summary>Writes a new file only this user reads, for what one launch alone may know.</summary>
    /// <returns>The path of the file, or null when it could not be written.</returns>
    protected static string? Private(string? folder, string name, string content)
    {
        if (folder is null) return null;
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(path, options);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Makes a folder only this user can enter, for the files of one launch.</summary>
    /// <returns>The path of the folder, or null when it could not be made.</returns>
    protected static string? PrivateFolder(string? folder, string name)
    {
        if (folder is null) return null;
        try
        {
            var path = Path.Combine(folder, name);
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else
            {
                Directory.CreateDirectory(folder);
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            return path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes the folder of a launch. A process that still ends can hold a file of it open for a moment, or write one
    /// more: it is tried again for a while.
    /// </summary>
    internal static async Task DiscardAsync(string? folder)
    {
        if (folder is null) return;
        for (var attempt = 0; attempt < 20 && Directory.Exists(folder); attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Reads a file packaged with the application for an adapter.</summary>
    protected static string Embedded(string name)
    {
        using var stream = typeof(TerminalAgentAdapter).Assembly.GetManifestResourceStream("CodeAlta.Desktop.Terminals.Agents." + name)
            ?? throw new InvalidOperationException($"The resource '{name}' is not packaged.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// An agent that takes Pi's extensions: Pi itself and Oh My Pi. It is started with one extension loaded for this
/// launch (<c>-e</c>), which reports the session through the extension interface of the agent and delivers messages
/// with its <c>sendUserMessage</c>. The extensions, skills and settings of the user load as they always do.
/// </summary>
internal abstract class PiFamilyTerminalAgentAdapter : TerminalAgentAdapter
{
    /// <inheritdoc />
    public override bool Links => true;

    /// <inheritdoc />
    public override TerminalProgram Launch(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        var arguments = new List<string>();
        // Without the extension or without the link, the agent starts as it would in any terminal: Console only.
        if (launch.LinkUrl is not null && launch.Token is not null && Resource(launch.Resources, "pi-link.ts", Embedded("pi-link.ts")) is { } extension
            && Credential(launch.Resources, launch.Launch, launch.Token) is { } credential)
        {
            arguments.AddRange(["-e", extension]);
            environment[LinkVariable] = launch.LinkUrl;
            environment[LaunchVariable] = launch.Launch;
            environment[TokenFileVariable] = credential;
            environment[KindVariable] = Id;
        }
        return new TerminalProgram(launch.Executable, arguments, environment);
    }

    /// <inheritdoc />
    public override IReadOnlyList<AgentCapability> Capabilities(AgentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.State == "ended") return ConsoleOnly("ended");
        if (!state.Linked)
        {
            // The agent may ask something before it starts any extension (whether the folder is trusted, its first setup): until then it waits in its Console.
            var why = state.State == "starting" ? "starting" : "not_linked";
            return [.. AgentCapabilities.All.Select(id => new AgentCapability(id, AgentCapabilities.TemporarilyUnavailable, why))];
        }
        var changing = state.State == "changing";
        var asking = state.State == "asking";
        AgentCapability Now(string id, string? blocked = null)
            => changing ? new(id, AgentCapabilities.TemporarilyUnavailable, "changing") : blocked is not null ? new(id, AgentCapabilities.TemporarilyUnavailable, blocked) : new(id, AgentCapabilities.Supported);
        return
        [
            Now(AgentCapabilities.History, state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.LiveText),
            Now(AgentCapabilities.ToolEvents),
            new(AgentCapabilities.Lifecycle, AgentCapabilities.Supported),
            new(AgentCapabilities.Identity, AgentCapabilities.Supported),
            // A screen of the agent that waits for the user takes the keyboard: nothing is sent behind it.
            Now(AgentCapabilities.Submit, asking ? "asking" : state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.BusyInput, asking ? "asking" : null),
            Now(AgentCapabilities.Commands),
            Now(AgentCapabilities.Skills),
            new(AgentCapabilities.Approvals, AgentCapabilities.Supported),
            new(AgentCapabilities.Model, state.Model is null ? AgentCapabilities.Unknown : AgentCapabilities.Supported),
        ];
    }
}

/// <summary>What carries the link of one start of an agent for the host, from the start of its program to its end.</summary>
internal interface ITerminalAgentRelay : IAsyncDisposable
{
    /// <summary>The address the program of the agent is started with.</summary>
    string Url { get; }

    /// <summary>
    /// The folder of the files made for this launch, or null. The program can hold them open for as long as it runs:
    /// whoever ends the relay deletes the folder, once the program has ended too.
    /// </summary>
    string? Folder { get; }

    /// <summary>Gives the relay the agent it reports for, before the program starts.</summary>
    void Bind(TerminalAgent agent);
}

/// <summary>Pi (<c>pi</c>, <c>@earendil-works/pi-coding-agent</c>).</summary>
internal sealed class PiTerminalAgentAdapter : PiFamilyTerminalAgentAdapter
{
    /// <inheritdoc />
    public override string Id => "pi";

    /// <inheritdoc />
    public override string Name => "Pi";

    /// <inheritdoc />
    public override IReadOnlyList<string> Executables => ["pi"];
}

/// <summary>
/// Oh My Pi (<c>omp</c>, <c>@oh-my-pi/pi-coding-agent</c>). Its session runs no command a message names: a command
/// chosen in Chat is put in its Console, which the extension decides, so the capabilities are those of Pi.
/// </summary>
internal sealed class OmpTerminalAgentAdapter : PiFamilyTerminalAgentAdapter
{
    /// <inheritdoc />
    public override string Id => "omp";

    /// <inheritdoc />
    public override string Name => "Oh My Pi";

    /// <inheritdoc />
    public override IReadOnlyList<string> Executables => ["omp"];
}

/// <summary>
/// Codex CLI (<c>codex</c>, <c>@openai/codex</c>). Its interface is a client of an app-server: it is started on one
/// the host runs for this launch (<c>--remote</c>), through a relay of the host that reads what the two say. The
/// app-server lists no command of the interface, so Chat offers no list and sends none.
/// </summary>
internal sealed class CodexTerminalAgentAdapter : TerminalAgentAdapter
{
    /// <summary>The variable the interface reads the credential of its connection from. It is spent by the first connection.</summary>
    internal const string TokenVariable = "CODEALTA_AGENT_TOKEN";

    /// <inheritdoc />
    public override string Id => "codex";

    /// <inheritdoc />
    public override string Name => "Codex";

    /// <inheritdoc />
    public override IReadOnlyList<string> Executables => ["codex"];

    /// <inheritdoc />
    public override bool Links => true;

    /// <inheritdoc />
    public override ITerminalAgentRelay? Relay(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        return launch.Token is null ? null : CodexRelay.Start(launch.Executable, launch.Folder, launch.Launch, launch.Token);
    }

    /// <inheritdoc />
    public override TerminalProgram Launch(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        var arguments = new List<string>();
        // Without a relay, Codex starts as it would in any terminal, on an app-server of its own: Console only.
        if (launch.Token is not null && launch.LinkUrl is { } url && url.StartsWith("ws://127.0.0.1:", StringComparison.Ordinal))
        {
            arguments.AddRange(["--remote", url, "--remote-auth-token-env", TokenVariable]);
            environment[TokenVariable] = launch.Token;
        }
        return new TerminalProgram(launch.Executable, arguments, environment);
    }

    /// <inheritdoc />
    public override IReadOnlyList<AgentCapability> Capabilities(AgentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.State == "ended") return ConsoleOnly("ended");
        if (!state.Linked)
        {
            var why = state.State == "starting" ? "starting" : "not_linked";
            return [.. AgentCapabilities.All.Select(id => new AgentCapability(id, AgentCapabilities.TemporarilyUnavailable, why))];
        }
        var changing = state.State == "changing";
        var asking = state.State == "asking";
        AgentCapability Now(string id, string? blocked = null)
            => changing ? new(id, AgentCapabilities.TemporarilyUnavailable, "changing") : blocked is not null ? new(id, AgentCapabilities.TemporarilyUnavailable, blocked) : new(id, AgentCapabilities.Supported);
        return
        [
            Now(AgentCapabilities.History, state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.LiveText),
            Now(AgentCapabilities.ToolEvents),
            new(AgentCapabilities.Lifecycle, AgentCapabilities.Supported),
            new(AgentCapabilities.Identity, AgentCapabilities.Supported),
            Now(AgentCapabilities.Submit, asking ? "asking" : state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.BusyInput, asking ? "asking" : null),
            // The commands of the interface and the skills are listed by the interface only.
            new(AgentCapabilities.Commands, AgentCapabilities.Unavailable, "not_listed"),
            new(AgentCapabilities.Skills, AgentCapabilities.Unavailable, "not_listed"),
            new(AgentCapabilities.Approvals, AgentCapabilities.Supported),
            new(AgentCapabilities.Model, state.Model is null ? AgentCapabilities.Unknown : AgentCapabilities.Supported),
        ];
    }
}

/// <summary>
/// Claude Code (<c>claude</c>, <c>@anthropic-ai/claude-code</c>). Nothing reports from inside its interface: it is
/// started with hooks for this launch (<c>--settings</c>) that post to a link of the host, which also reads its
/// transcript. A message of Chat is pasted in its terminal, and counts as delivered when Claude Code says it took it.
/// </summary>
internal sealed class ClaudeTerminalAgentAdapter : TerminalAgentAdapter
{
    /// <summary>The hooks Claude Code posts by itself. The start and the end of a session are only given to commands.</summary>
    internal static readonly IReadOnlyList<string> PostedHooks =
        ["UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest", "PermissionDenied", "Stop", "StopFailure", "MessageDisplay", "Notification", "Interrupt"];

    /// <inheritdoc />
    public override string Id => "claude";

    /// <inheritdoc />
    public override string Name => "Claude Code";

    /// <inheritdoc />
    public override IReadOnlyList<string> Executables => ["claude"];

    /// <inheritdoc />
    public override bool Links => true;

    private static string FolderName(AgentLaunch launch) => "claude-" + launch.Launch;

    /// <inheritdoc />
    public override ITerminalAgentRelay? Relay(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (launch.Token is null || PrivateFolder(launch.Resources, FolderName(launch)) is not { } folder) return null;
        if (ClaudeLink.Start(launch.Folder, launch.Token, folder) is { } link) return link;
        // Nothing was written in it yet.
        _ = DiscardAsync(folder);
        return null;
    }

    /// <inheritdoc />
    public override TerminalProgram Launch(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var arguments = new List<string>();
        // Without the link or its files, Claude Code starts as it would in any terminal: Console only.
        if (launch.Token is not null && launch.LinkUrl is { } url && url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && url.EndsWith(ClaudeLink.HookPath, StringComparison.Ordinal)
            && launch.Resources is not null && Path.Combine(launch.Resources, FolderName(launch)) is var folder
            && Private(folder, "curl.conf", Request(url, launch.Token)) is { } request && Private(folder, "settings.json", Settings(url, launch.Token, request)) is { } settings)
        {
            arguments.AddRange(["--settings", settings]);
        }
        return new TerminalProgram(launch.Executable, arguments, new Dictionary<string, string?>(StringComparer.Ordinal));
    }

    /// <summary>
    /// The request of a hook that is a command, as curl reads it from a file: the arguments of a process can be read
    /// by others for as long as it runs. It is made to the loopback itself, whatever proxy is configured.
    /// </summary>
    internal static string Request(string url, string token)
        => $"url = \"{url}\"\nnoproxy = \"*\"\nheader = \"Authorization: Bearer {token}\"\nheader = \"Content-Type: application/json\"\ndata-binary = \"@-\"\nmax-time = 5\nsilent\n";

    /// <summary>
    /// The settings of one launch: hooks only, added to those of the user. The credential is in files which only the
    /// user reads and which are deleted with the launch, and not in the environment, which every tool Claude Code
    /// runs is given, nor in the arguments of a command.
    /// </summary>
    internal static string Settings(string url, string token, string request)
    {
        var hooks = new System.Text.Json.Nodes.JsonObject();
        foreach (var name in PostedHooks)
        {
            var hook = new System.Text.Json.Nodes.JsonObject { ["type"] = "http", ["url"] = url, ["headers"] = new System.Text.Json.Nodes.JsonObject { ["Authorization"] = "Bearer " + token } };
            if (name == "PermissionRequest") hook["timeout"] = ClaudeLink.QuestionPatience + 60;
            hooks[name] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["hooks"] = new System.Text.Json.Nodes.JsonArray(hook) });
        }
        // The configuration of curl of the user is not read (-q, which has to come first): it could name a proxy or a log.
        var path = OperatingSystem.IsWindows() ? "\"" + request.Replace('\\', '/') + "\"" : "'" + request.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        foreach (var name in (ReadOnlySpan<string>)["SessionStart", "SessionEnd"])
        {
            hooks[name] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                { ["hooks"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["type"] = "command", ["command"] = "curl -q -K " + path, ["timeout"] = 10 }) });
        }
        return new System.Text.Json.Nodes.JsonObject { ["hooks"] = hooks }.ToJsonString();
    }

    /// <inheritdoc />
    public override IReadOnlyList<AgentCapability> Capabilities(AgentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.State == "ended") return ConsoleOnly("ended");
        if (!state.Linked)
        {
            var why = state.State == "starting" ? "starting" : "not_linked";
            return [.. AgentCapabilities.All.Select(id => new AgentCapability(id, AgentCapabilities.TemporarilyUnavailable, why))];
        }
        var changing = state.State == "changing";
        var asking = state.State == "asking";
        AgentCapability Now(string id, string? blocked = null)
            => changing ? new(id, AgentCapabilities.TemporarilyUnavailable, "changing") : blocked is not null ? new(id, AgentCapabilities.TemporarilyUnavailable, blocked) : new(id, AgentCapabilities.Supported);
        return
        [
            Now(AgentCapabilities.History, state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.LiveText),
            Now(AgentCapabilities.ToolEvents),
            new(AgentCapabilities.Lifecycle, AgentCapabilities.Supported),
            new(AgentCapabilities.Identity, AgentCapabilities.Supported),
            Now(AgentCapabilities.Submit, asking ? "asking" : state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.BusyInput, asking ? "asking" : null),
            // The commands and skills of the files of the folder and of the user: a part of what Claude Code offers.
            Now(AgentCapabilities.Commands),
            Now(AgentCapabilities.Skills),
            new(AgentCapabilities.Approvals, AgentCapabilities.Supported),
            new(AgentCapabilities.Model, state.Model is null ? AgentCapabilities.Unknown : AgentCapabilities.Supported),
        ];
    }
}

/// <summary>
/// Antigravity CLI (<c>agy</c>). Its interface runs a server in its own process for the clients of its
/// conversations: started with a credential of the host and a log of its own, it tells the host what its
/// conversation is, which the link reads (<see cref="AntigravityLink"/>). That server is not documented, so nothing
/// depends on it but Chat. A message of Chat is pasted in its terminal.
/// </summary>
internal sealed class AntigravityTerminalAgentAdapter : TerminalAgentAdapter
{
    /// <summary>The variable the program reads the credential of its server from.</summary>
    internal const string TokenVariable = "ANTIGRAVITY_SERVER_CSRF_TOKEN";

    /// <inheritdoc />
    public override string Id => "antigravity";

    /// <inheritdoc />
    public override string Name => "Antigravity";

    /// <inheritdoc />
    public override IReadOnlyList<string> Executables => ["agy"];

    /// <inheritdoc />
    public override bool Links => true;

    private static string FolderName(AgentLaunch launch) => "agy-" + launch.Launch;

    /// <inheritdoc />
    public override ITerminalAgentRelay? Relay(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        // The program writes its log, which has the messages of the user in it, for everyone to read: only this user enters its folder.
        return launch.Token is null || PrivateFolder(launch.Resources, FolderName(launch)) is not { } folder ? null : AntigravityLink.Start(launch.Folder, launch.Token, folder);
    }

    /// <inheritdoc />
    public override TerminalProgram Launch(AgentLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        var arguments = new List<string>();
        // Without the link, the program starts as it would in any terminal: Console only.
        if (launch.Token is not null && launch.LinkUrl is { } url && url.StartsWith(AntigravityLink.Scheme, StringComparison.Ordinal) && launch.Resources is not null)
        {
            // Both are what the program documents: a log of its own, and settings for this launch that are not saved.
            var folder = Path.Combine(launch.Resources, FolderName(launch));
            arguments.AddRange(["--log-file", Path.Combine(folder, AntigravityLink.LogName), "--settings", AntigravityLink.Settings(Path.Combine(folder, AntigravityLink.StateName))]);
            environment[TokenVariable] = launch.Token;
        }
        return new TerminalProgram(launch.Executable, arguments, environment);
    }

    /// <inheritdoc />
    public override IReadOnlyList<AgentCapability> Capabilities(AgentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.State == "ended") return ConsoleOnly("ended");
        if (!state.Linked)
        {
            var why = state.State == "starting" ? "starting" : "not_linked";
            return [.. AgentCapabilities.All.Select(id => new AgentCapability(id, AgentCapabilities.TemporarilyUnavailable, why))];
        }
        var changing = state.State == "changing";
        var asking = state.State == "asking";
        // A version whose server was not run is read from what it documents, which tells less.
        var documented = state.Limited;
        AgentCapability Now(string id, string? blocked = null)
            => changing ? new(id, AgentCapabilities.TemporarilyUnavailable, "changing") : blocked is not null ? new(id, AgentCapabilities.TemporarilyUnavailable, blocked) : new(id, AgentCapabilities.Supported);
        AgentCapability Served(string id) => documented ? new(id, AgentCapabilities.Unavailable, "version") : Now(id);
        return
        [
            Now(AgentCapabilities.History, state.Consistent || changing ? null : "loading"),
            Served(AgentCapabilities.LiveText),
            Now(AgentCapabilities.ToolEvents),
            new(AgentCapabilities.Lifecycle, AgentCapabilities.Supported),
            new(AgentCapabilities.Identity, AgentCapabilities.Supported),
            Now(AgentCapabilities.Submit, asking ? "asking" : state.Consistent || changing ? null : "loading"),
            Now(AgentCapabilities.BusyInput, asking ? "asking" : null),
            // What the server lists for the conversation and the skills of the folder: the commands of the interface itself are listed nowhere.
            Served(AgentCapabilities.Commands),
            Served(AgentCapabilities.Skills),
            documented ? new(AgentCapabilities.Approvals, AgentCapabilities.Unavailable, "version") : new(AgentCapabilities.Approvals, AgentCapabilities.Supported),
            new(AgentCapabilities.Model, AgentCapabilities.Unknown),
        ];
    }
}
