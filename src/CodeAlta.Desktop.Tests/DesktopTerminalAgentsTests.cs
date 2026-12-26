using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.Terminals;
using CodeAlta.Desktop.Terminals;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The agents an application starts in terminals and the endpoint they report to, asked over HTTP as the program
/// of an agent asks it.
/// </summary>
[TestClass]
public sealed class DesktopTerminalAgentsTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("codealta-terminal-agents-");
        private readonly HttpClient _http = new();

        public Fixture(bool installed = true)
        {
            var profiles = new TerminalProfiles(static name => name == "SHELL" ? "/shell/sh" : null, static path => path == "/shell/sh", static () => [], static _ => [], windows: false, mac: false);
            Terminals = new DesktopTerminals("1.2.3", profiles, start =>
            {
                Starts.Add(start);
                // The program is this process: one that exists, whose start time the host can read.
                var program = new FakeTerminalProgram { Process = Environment.ProcessId };
                Programs.Add(program);
                return program;
            }, TimeProvider.System);
            Agents = new DesktopTerminalAgents(Terminals, Path.Combine(_folder.FullName, "state"), [new PiTerminalAgentAdapter(), new OmpTerminalAgentAdapter(), new CodexTerminalAgentAdapter(), new ClaudeTerminalAgentAdapter()], TimeProvider.System,
                name => !installed || name == Missing ? null : name == "codex" ? Codex : "/programs/" + name);
        }

        /// <summary>The program found for Codex; none unless a test gives one.</summary>
        public string? Codex { get; set; }
        /// <summary>The folder of the test.</summary>
        public string Folder => _folder.FullName;
        /// <summary>A program that is not on this machine.</summary>
        public string? Missing { get; set; }
        public DesktopTerminals Terminals { get; }
        public DesktopTerminalAgents Agents { get; }
        public List<PseudoTerminalStart> Starts { get; } = [];
        public List<FakeTerminalProgram> Programs { get; } = [];

        public (DesktopTerminal Terminal, TerminalAgent Agent, PseudoTerminalStart Start) StartPi(string agent = "pi")
        {
            var (status, terminal) = Agents.Start(agent, new TerminalRequest("project", null, _folder.FullName, null, null, false));
            Assert.AreEqual("ok", status);
            return (terminal!, Agents.Find(terminal!.Id)!, Starts[^1]);
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, string launch, string? credential, string body, string? url = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, (url ?? Agents.LinkUrl) + path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("x-codealta-launch", launch);
            if (credential is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await _http.SendAsync(request).WithinAsync(TestTime.Seconds(30));
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (response.StatusCode, document.RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            await Agents.DisposeAsync();
            await Terminals.CloseAsync();
            _http.Dispose();
            _folder.Delete(recursive: true);
        }
    }

    // The token of a launch, read as its program reads it.
    private static string Token(PseudoTerminalStart start) => File.ReadAllText(start.Environment[TerminalAgentAdapter.TokenFileVariable]);

    private static string Hello(string launch) => "{\"launch\":\"" + launch + "\",\"pid\":" + Environment.ProcessId + "}";

    [TestMethod]
    public async Task PiIsStartedAsTheProgramOfTheTerminalWithItsLink()
    {
        await using var fixture = new Fixture();
        Assert.IsNull(fixture.Agents.LinkUrl, "An application that started no agent listens to nothing.");
        CollectionAssert.AreEqual(new[] { "pi", "omp", "claude" }, fixture.Agents.Available().Select(static agent => agent.Id).ToArray());

        var (terminal, agent, start) = fixture.StartPi();

        Assert.AreEqual("/programs/pi", start.FileName, "The agent is the program of the terminal, not a command typed in a shell.");
        Assert.AreEqual("-e", start.Arguments[0]);
        StringAssert.Contains(await File.ReadAllTextAsync(start.Arguments[1]), "CODEALTA_AGENT_TOKEN_FILE");
        Assert.IsFalse(start.Environment.Values.Contains(Token(start)), "The token is not in the environment, where it could be read for as long as the program lives.");
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(start.Environment[TerminalAgentAdapter.TokenFileVariable]));
        Assert.AreEqual(fixture.Agents.LinkUrl, start.Environment[TerminalAgentAdapter.LinkVariable]);
        StringAssert.StartsWith(fixture.Agents.LinkUrl, "http://127.0.0.1:", "Only this machine reaches the endpoint.");
        Assert.AreEqual(agent.Launch, start.Environment[TerminalAgentAdapter.LaunchVariable]);
        Assert.AreEqual("Pi", terminal.Describe().Title);
        Assert.AreEqual("pi", fixture.Agents.KindOf(terminal.Id));
        Assert.AreEqual("starting", agent.State().State);
        Assert.AreEqual(Environment.ProcessId, agent.State().ProcessId);
        Assert.AreNotEqual(0L, agent.State().ProcessStarted);

        // A second agent is another launch with another token on the same endpoint.
        var (_, other, otherStart) = fixture.StartPi();
        Assert.AreNotEqual(agent.Launch, other.Launch);
        Assert.AreNotEqual(Token(start), Token(otherStart));
    }

    [TestMethod]
    public async Task OhMyPiIsStartedWithTheSameLinkAndSaysWhichAgentItIs()
    {
        await using var fixture = new Fixture { Missing = "pi" };
        CollectionAssert.AreEqual(new[] { "omp", "claude" }, fixture.Agents.Available().Select(static agent => agent.Id).ToArray(), "Only what is on this machine is offered.");

        var (terminal, agent, start) = fixture.StartPi("omp");

        Assert.AreEqual("/programs/omp", start.FileName);
        Assert.AreEqual("-e", start.Arguments[0]);
        Assert.AreEqual("omp", start.Environment[TerminalAgentAdapter.KindVariable], "The extension is told whose events to listen to.");
        Assert.AreEqual("Oh My Pi", terminal.Describe().Title);
        Assert.AreEqual("omp", fixture.Agents.KindOf(terminal.Id));
        Assert.AreEqual(HttpStatusCode.OK, (await fixture.Post("/agent/hello", agent.Launch, Token(start), Hello(agent.Launch))).Status);
    }

    [TestMethod]
    public async Task CodexIsStartedOnAnAppServerOfTheHostThroughARelayItsInterfaceConnectsToOnce()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The app-server of the test is a shell script.");
            return;
        }
        await using var fixture = new Fixture();
        // An app-server that answers what the test needs: a thread to the interface, a turn to the host.
        var script = Path.Combine(fixture.Folder, "codex");
        File.WriteAllText(script, """
            #!/bin/sh
            [ "$1" = app-server ] || exit 3
            echo $$ > "$0.pid"
            while IFS= read -r line; do
              id=$(printf '%s' "$line" | sed -E 's/.*"id":("[^"]*"|[0-9]+).*/\1/')
              case "$line" in
                *'"method":"thread/start"'*) printf '%s\n' "{\"id\":$id,\"result\":{\"thread\":{\"id\":\"t1\",\"ephemeral\":false,\"status\":{\"type\":\"idle\"},\"path\":null},\"model\":\"m1\"}}";;
                *'"method":"turn/start"'*) printf '%s\n' "{\"id\":$id,\"result\":{\"turn\":{\"id\":\"u1\"}}}" '{"method":"turn/started","params":{"threadId":"t1","turn":{"id":"u1"}}}';;
              esac
            done
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        fixture.Codex = script;

        var (terminal, agent, start) = fixture.StartPi("codex");
        Assert.AreEqual("Codex", terminal.Describe().Title);
        Assert.AreEqual("--remote", start.Arguments[0]);
        var url = start.Arguments[1];
        StringAssert.StartsWith(url, "ws://127.0.0.1:");
        CollectionAssert.AreEqual(new[] { "--remote-auth-token-env", CodexTerminalAgentAdapter.TokenVariable }, start.Arguments.Skip(2).ToArray());
        Assert.IsNull(fixture.Agents.LinkUrl, "The endpoint of the other agents is not opened for Codex.");
        Assert.AreEqual("starting", agent.State().State);

        using (var stranger = new System.Net.WebSockets.ClientWebSocket())
        {
            stranger.Options.SetRequestHeader("Authorization", "Bearer nothing");
            await Assert.ThrowsExactlyAsync<System.Net.WebSockets.WebSocketException>(() => stranger.ConnectAsync(new Uri(url), CancellationToken.None).WithinAsync(TestTime.Seconds(30)));
        }
        using var codex = new System.Net.WebSockets.ClientWebSocket();
        codex.Options.SetRequestHeader("Authorization", "Bearer " + start.Environment[CodexTerminalAgentAdapter.TokenVariable]);
        await codex.ConnectAsync(new Uri(url), CancellationToken.None).WithinAsync(TestTime.Seconds(30));
        using (var second = new System.Net.WebSockets.ClientWebSocket())
        {
            second.Options.SetRequestHeader("Authorization", "Bearer " + start.Environment[CodexTerminalAgentAdapter.TokenVariable]);
            await Assert.ThrowsExactlyAsync<System.Net.WebSockets.WebSocketException>(() => second.ConnectAsync(new Uri(url), CancellationToken.None).WithinAsync(TestTime.Seconds(30)), "The credential is spent by the interface.");
        }

        async Task<string> Next()
        {
            var buffer = new byte[4096];
            using var message = new MemoryStream();
            System.Net.WebSockets.WebSocketReceiveResult read;
            do
            {
                read = await codex.ReceiveAsync(buffer, CancellationToken.None).WithinAsync(TestTime.Seconds(30));
                message.Write(buffer, 0, read.Count);
            }
            while (!read.EndOfMessage);
            return Encoding.UTF8.GetString(message.ToArray());
        }
        await codex.SendAsync(Encoding.UTF8.GetBytes("{\"id\":7,\"method\":\"thread/start\",\"params\":{}}"), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        StringAssert.Contains(await Next(), "\"id\":7", "The interface is answered by its app-server.");
        await WaitFor(() => agent.State() is { State: "idle", Consistent: true, Model: "m1" });

        var sent = await agent.SendAsync(agent.State().Generation, "hello").WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual("delivered", sent.Status);
        StringAssert.Contains(await Next(), "turn/started", "The interface is told of the turn, not of the answer to the request of the host.");
        await WaitFor(() => agent.State().State == "working");
        Assert.AreEqual("refused", (await agent.SendAsync(agent.State().Generation, "/model").WithinAsync(TestTime.Seconds(30))).Status, "A command of the interface is not a message.");

        // Two messages in one: the app-server reads both, the host cannot follow them. Console goes on, Chat stops.
        var held = agent.State().Generation;
        await codex.SendAsync(Encoding.UTF8.GetBytes("{\"method\":\"initialized\"}\n{\"id\":8,\"method\":\"thread/start\",\"params\":{}}"), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        StringAssert.Contains(await Next(), "\"id\":8", "The messages are still passed on.");
        await WaitFor(() => agent.State().Generation != held);
        Assert.AreEqual("refused", (await agent.SendAsync(agent.State().Generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);

        // The interface goes: the app-server the host started for it is ended, and the address is closed.
        var server = int.Parse(File.ReadAllText(script + ".pid").Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.IsTrue(Running(server));
        codex.Abort();
        await WaitFor(() => !Running(server));
        using var late = new System.Net.WebSockets.ClientWebSocket();
        await Assert.ThrowsExactlyAsync<System.Net.WebSockets.WebSocketException>(() => late.ConnectAsync(new Uri(url), CancellationToken.None).WithinAsync(TestTime.Seconds(30)));
    }

    [TestMethod]
    [DataRow("exec sleep 600", 64, DisplayName = "An app-server that reads nothing")]
    // As much as is read, without an end, and one more byte once it was sent something.
    [DataRow("head -c 65536 /dev/zero | tr '\\0' a; IFS= read -r line; printf a; exec sleep 600", 1, DisplayName = "An app-server that writes a message without an end")]
    public async Task AnAppServerThatSendsOrLeavesMoreThanIsReadEndsTheRelay(string behavior, int frames)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("The app-server of the test is a shell script.");
            return;
        }
        var folder = Directory.CreateTempSubdirectory("codealta-codex-relay-");
        try
        {
            var script = Path.Combine(folder.FullName, "codex");
            File.WriteAllText(script, "#!/bin/sh\necho $$ > \"$0.pid\"\n" + behavior + "\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await using var relay = CodexRelay.Start(script, folder.FullName, "0123456789abcdef", "token", maximumMessageBytes: 64 * 1024);
            Assert.IsNotNull(relay);
            await WaitFor(() => File.Exists(script + ".pid") && File.ReadAllText(script + ".pid").Trim().Length > 0);
            var server = int.Parse(File.ReadAllText(script + ".pid").Trim(), System.Globalization.CultureInfo.InvariantCulture);
            using var codex = new System.Net.WebSockets.ClientWebSocket();
            codex.Options.SetRequestHeader("Authorization", "Bearer token");
            // The relay never waits for an app-server that takes nothing: what waits for it is bounded.
            var frame = Encoding.UTF8.GetBytes("{\"method\":\"note\",\"params\":\"" + new string('x', 8 * 1024) + "\"}");
            try
            {
                await codex.ConnectAsync(new Uri(relay.Url), CancellationToken.None).WithinAsync(TestTime.Seconds(30));
                await Task.Delay(TestTime.Milliseconds(500));
                Assert.IsTrue(Running(server), "nothing is too much yet");
                for (var sent = 0; sent < frames && codex.State == System.Net.WebSockets.WebSocketState.Open; sent++)
                    await codex.SendAsync(frame, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).WithinAsync(TestTime.Seconds(30));
            }
            catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or IOException or InvalidOperationException) { }
            await WaitFor(() => !Running(server));
            // Ending it again waits for the same end.
            await relay.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(30));
        }
        finally { folder.Delete(recursive: true); }
    }

    // Whether a process runs: one that ended and was not waited for yet does not.
    private static bool Running(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited && (!OperatingSystem.IsLinux() || !File.ReadAllText($"/proc/{processId}/stat").Contains(") Z ", StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException) { return false; }
    }

    private static async Task WaitFor(Func<bool> reached)
    {
        var limit = DateTime.UtcNow + TestTime.Seconds(30);
        while (!reached())
        {
            Assert.IsTrue(DateTime.UtcNow < limit, "The state was not reached in time.");
            await Task.Delay(20);
        }
    }

    [TestMethod]
    public async Task ClaudeCodeIsStartedWithHooksOfThisLaunchAndIsFollowedByThemAndByItsTranscript()
    {
        await using var fixture = new Fixture();
        var (terminal, agent, start) = fixture.StartPi("claude");
        Assert.AreEqual("Claude Code", terminal.Describe().Title);
        Assert.AreEqual("--settings", start.Arguments[0]);
        var settings = start.Arguments[1];
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settings), "the file holds the credential of the launch");
        Assert.IsFalse(start.Environment.Keys.Any(static name => name.StartsWith("CODEALTA_AGENT", StringComparison.Ordinal)), "nothing of the link is in the environment, which the tools of Claude Code are given");
        using var written = JsonDocument.Parse(File.ReadAllText(settings));
        var hooks = written.RootElement.GetProperty("hooks");
        var posted = hooks.GetProperty("UserPromptSubmit")[0].GetProperty("hooks")[0];
        Assert.AreEqual("http", posted.GetProperty("type").GetString());
        var url = posted.GetProperty("url").GetString()!;
        StringAssert.StartsWith(url, "http://127.0.0.1:");
        var credential = posted.GetProperty("headers").GetProperty("Authorization").GetString()!["Bearer ".Length..];
        // Claude Code gives the start of a session to commands only.
        Assert.AreEqual("command", hooks.GetProperty("SessionStart")[0].GetProperty("hooks")[0].GetProperty("type").GetString());
        // The arguments of a command can be read by others: the credential is in a file, as the proxy it does not use.
        var command = hooks.GetProperty("SessionStart")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
        StringAssert.StartsWith(command, "curl -q -K ");
        Assert.IsFalse(command.Contains(credential, StringComparison.Ordinal));
        var request = Path.Combine(Path.GetDirectoryName(settings)!, "curl.conf");
        StringAssert.Contains(command, Path.GetFileName(request));
        StringAssert.Contains(File.ReadAllText(request), credential);
        StringAssert.Contains(File.ReadAllText(request), "noproxy = \"*\"");
        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(request));
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(settings)!));
        }

        using var http = new HttpClient();
        async Task<HttpStatusCode> Hook(string name, string fields = "", string? token = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("{\"hook_event_name\":\"" + name + "\",\"session_id\":\"s1\",\"transcript_path\":" + JsonSerializer.Serialize(Path.Combine(fixture.Folder, "s1.jsonl")) + (fields.Length > 0 ? "," + fields : "") + "}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? credential);
            using var response = await http.SendAsync(request).WithinAsync(TestTime.Seconds(30));
            return response.StatusCode;
        }

        Assert.AreEqual(HttpStatusCode.Forbidden, await Hook("SessionStart", token: new string('0', 64)), "another program of this machine opens nothing");
        Assert.IsNull(agent.State().SessionId);
        Assert.AreEqual(HttpStatusCode.OK, await Hook("SessionStart", "\"source\":\"startup\""));
        await WaitFor(() => agent.State() is { SessionId: "s1", Consistent: true });
        var generation = agent.State().Generation;

        // The record is what Claude Code appends to its transcript.
        File.AppendAllText(Path.Combine(fixture.Folder, "s1.jsonl"), "{\"type\":\"user\",\"uuid\":\"u-1\",\"message\":{\"role\":\"user\",\"content\":\"Typed in Console\"}}\n");
        await WaitFor(() => agent.Read(0).Rows.Any(static row => row is { Role: "user", Text: "Typed in Console", EntryId: "u-1" }));

        // A message of Chat is typed in the terminal as a paste, then Enter; Claude Code then says it took it.
        Assert.AreEqual("refused", (await agent.SendAsync(generation, "Hello").WithinAsync(TestTime.Seconds(30))).Status, "the program has not asked for pastes yet: it takes no input");
        var program = fixture.Programs[^1];
        const string rule = "────────────────────────────────────────", pasted = "\u001b[200~Hello\u001b[201~";
        void Editor(string text = "", char mark = '❯', int? column = null) => program.Show("\u001b[?2004h\u001b[H\u001b[2J" + rule + "\r\n" + mark + "\u00a0" + text + "\r\n" + rule + "\u001b[2;" + (column ?? 3 + text.Length) + "H");
        async Task<AgentSendResult> Send(string text = "Hello") => await agent.SendAsync(agent.State().Generation, text).WithinAsync(TestTime.Seconds(30));
        async Task Shown(char mark, string text) => await WaitFor(() => terminal.ReadScreen() is var screen && screen.Rows[1].TrimEnd('\u00a0', ' ') == (mark + "\u00a0" + text).TrimEnd('\u00a0', ' ') && screen.CursorColumn == 2 + text.Length && screen.Rows[2].StartsWith(rule, StringComparison.Ordinal));
        async Task Asks()
        {
            program.Show("\u001b[H\u001b[2J" + rule + "\r\n Bash command\r\n ❯ 1. Yes\u001b[3;2H");
            await WaitFor(() => terminal.ReadScreen().Rows[1].StartsWith(" Bash command", StringComparison.Ordinal));
        }

        // The shell mode of Claude Code runs what is typed. A line that was started there is not ours to send.
        Editor(mark: '!');
        await Shown('!', "");
        Assert.AreEqual(new AgentSendResult("refused", "not_at_prompt"), await Send());
        Editor("unfinished");
        await Shown('❯', "unfinished");
        Assert.AreEqual(new AgentSendResult("refused", "editor_in_use"), await Send());
        Assert.AreEqual(string.Empty, program.Typed, "nothing was written in either");

        // With the cursor before it, such a line is no hint of Claude Code either.
        Editor("unfinished", column: 3);
        await WaitFor(() => terminal.ReadScreen().CursorColumn == 2);
        Assert.AreEqual(new AgentSendResult("refused", "editor_in_use"), await Send());
        Assert.AreEqual(string.Empty, program.Typed);
        // Somebody types between the paste and Enter.
        Editor();
        await Shown('❯', "");
        var interrupted = Send();
        await WaitFor(() => program.Typed == pasted);
        terminal.Write("x");
        Editor("Hello");
        Assert.AreEqual(new AgentSendResult("uncertain", "pasted_not_submitted"), await interrupted);
        // A command of the interface is only put in the editor, and is there once Console shows it.
        Editor();
        await Shown('❯', "");
        var menu = Send("/model");
        await WaitFor(() => program.Typed.EndsWith("\u001b[200~/model\u001b[201~", StringComparison.Ordinal));
        await Task.Delay(TestTime.Milliseconds(300));
        Assert.IsFalse(menu.IsCompleted);
        Editor("/model");
        Assert.AreEqual(new AgentSendResult("console"), await menu);
        Assert.IsFalse(program.Typed.Contains('\r', StringComparison.Ordinal), "Enter was never pressed");

        var before = program.Typed.Length;
        Editor();
        await Shown('❯', "");
        var sending = Send();
        await WaitFor(() => program.Typed[before..] == pasted);
        // The focus and the mouse of the window are told on the same way, and are no keys of the user.
        terminal.Write("\u001b[I");
        Editor("Hello");
        await WaitFor(() => program.Typed.EndsWith('\r'));
        Assert.IsFalse(sending.IsCompleted);
        Assert.AreEqual(HttpStatusCode.OK, await Hook("UserPromptSubmit", "\"prompt\":\"Hello\""));
        Assert.AreEqual("delivered", (await sending.WithinAsync(TestTime.Seconds(30))).Status);
        Assert.AreEqual("working", agent.State().State);

        // A question is held while Console shows it; what the tool then did says it was answered.
        await Asks();
        Assert.AreEqual(HttpStatusCode.OK, await Hook("PreToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\""));
        var asked = Hook("PermissionRequest", "\"tool_name\":\"Bash\"");
        await WaitFor(() => agent.State().State == "asking");
        Assert.AreEqual(HttpStatusCode.OK, await Hook("PostToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"t7\",\"agent_id\":\"a1\""));
        await Task.Delay(TestTime.Milliseconds(200));
        Assert.IsFalse(asked.IsCompleted, "what a sub-agent does answers nothing");
        Assert.AreEqual(HttpStatusCode.OK, await Hook("PostToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\""));
        Assert.AreEqual(HttpStatusCode.OK, await asked.WithinAsync(TestTime.Seconds(30)));
        await WaitFor(() => agent.State().State == "working");

        // A question Chat answers: the hook that was held is given the decision, and Claude Code closes the question in Console.
        async Task<string> Asked(string call)
        {
            Assert.AreEqual(HttpStatusCode.OK, await Hook("PreToolUse", "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"},\"tool_use_id\":\"" + call + "\""));
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent("{\"hook_event_name\":\"PermissionRequest\",\"session_id\":\"s1\",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"}}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await http.SendAsync(request).WithinAsync(TestTime.Seconds(30));
            return await response.Content.ReadAsStringAsync();
        }
        var held = Asked("t2");
        await WaitFor(() => agent.State().Question is { Kind: "permission", Title: "Bash", Text: "$ ls" });
        var question = agent.State().Question!.Id;
        Assert.AreEqual("invalid", (await agent.AnswerAsync(generation, question, "perhaps").WithinAsync(TestTime.Seconds(30))).Reason);
        Assert.AreEqual("stale", (await agent.AnswerAsync(generation + 1, question, "allow").WithinAsync(TestTime.Seconds(30))).Reason);
        var allowing = agent.AnswerAsync(generation, question, "allow");
        using (var decided = JsonDocument.Parse(await held.WithinAsync(TestTime.Seconds(30))))
        {
            var output = decided.RootElement.GetProperty("hookSpecificOutput");
            Assert.AreEqual("PermissionRequest", output.GetProperty("hookEventName").GetString());
            Assert.AreEqual("allow", output.GetProperty("decision").GetProperty("behavior").GetString());
        }
        // That the hook was answered is not that the answer counted: the tool that ran says so.
        await Task.Delay(TestTime.Milliseconds(300));
        Assert.IsFalse(allowing.IsCompleted);
        Assert.IsTrue(agent.State() is { State: "asking", Question: null });
        Assert.AreEqual(HttpStatusCode.OK, await Hook("PostToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"t2\""));
        Assert.AreEqual("answered", (await allowing.WithinAsync(TestTime.Seconds(30))).Status);
        await WaitFor(() => agent.State() is { State: "working", Question: null });
        Assert.AreEqual("not_asked", (await agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30))).Reason);

        // A question that was turned down in Console without a word is over once Console shows its editor again.
        var turned = Asked("t3");
        await WaitFor(() => agent.State().State == "asking");
        await Task.Delay(ClaudeLink.ReadPace * (ClaudeConversation.LooksWithoutQuestion + 2));
        Assert.IsFalse(turned.IsCompleted, "Console still shows it");
        Editor();
        Assert.AreEqual("{}", await turned.WithinAsync(TestTime.Seconds(30)));
        await WaitFor(() => agent.State().State == "working");

        // The transcript is replaced: what was shown of it is not what the conversation is any more.
        await File.WriteAllTextAsync(Path.Combine(fixture.Folder, "s1.jsonl"), "{\"type\":\"user\",\"uuid\":\"u-2\",\"message\":{\"role\":\"user\",\"content\":\"Something else, and longer than it was\"}}\n");
        await WaitFor(() => agent.State() is { Consistent: true } state && state.Generation != generation && agent.Read(0).Rows.Single().EntryId == "u-2");

        // The files of the hooks go with the launch.
        fixture.Programs[^1].End(0);
        await WaitFor(() => !Directory.Exists(Path.GetDirectoryName(settings)));
    }

    [TestMethod]
    public async Task ATranscriptThatDoesNotAnswerHoldsUpNoQuestionAndNoEnd()
    {
        await using var fixture = new Fixture();
        var (terminal, _, _) = fixture.StartPi();
        using var going = new ManualResetEventSlim();
        var link = ClaudeLink.Start(fixture.Folder, "secret", null)!;
        try
        {
            // The first hook is what starts the first reading, and nothing is read until the test says so.
            using var entered = new ManualResetEventSlim();
            link.Reading = () => { entered.Set(); going.Wait(); };
            var agent = new TerminalAgent(terminal, new ClaudeTerminalAgentAdapter(), "0123456789abcdef", "secret", Environment.ProcessId, TimeProvider.System, static _ => 1000);
            link.Bind(agent);
            using var http = new HttpClient();
            async Task<HttpStatusCode> Hook(string name, string fields)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, link.Url) { Content = new StringContent("{\"hook_event_name\":\"" + name + "\",\"session_id\":\"s1\",\"transcript_path\":" + JsonSerializer.Serialize(Path.Combine(fixture.Folder, "s1.jsonl")) + "," + fields + "}", Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret");
                using var response = await http.SendAsync(request).WithinAsync(TestTime.Seconds(30));
                return response.StatusCode;
            }
            Assert.AreEqual(HttpStatusCode.OK, await Hook("SessionStart", "\"source\":\"startup\""));
            Assert.AreEqual(HttpStatusCode.OK, await Hook("PreToolUse", "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"},\"tool_use_id\":\"t1\""));
            // From here on a file is being read, and every hook waits for it as long as one does.
            Assert.IsTrue(entered.Wait(TestTime.Seconds(30)));
            var asked = Hook("PermissionRequest", "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"}");
            await WaitFor(() => agent.State() is { State: "asking", Question.Text: "$ ls" });
            Assert.IsFalse(asked.IsCompleted);
            await link.DisposeAsync().AsTask().WithinAsync(ClaudeLink.EndPatience * 2 + TestTime.Seconds(5));
            try { await asked; }
            catch (HttpRequestException) { /* The address is closed: Claude Code goes on without the hook. */ }
            Assert.IsFalse(going.IsSet);
        }
        finally
        {
            going.Set();
            await link.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task AQuestionEndsTheMessageOnItsWayBeforeTheTranscriptIsRead()
    {
        await using var fixture = new Fixture();
        var (terminal, _, _) = fixture.StartPi();
        using var going = new ManualResetEventSlim(true);
        using var entered = new ManualResetEventSlim();
        var link = ClaudeLink.Start(fixture.Folder, "secret", null)!;
        try
        {
            link.Reading = () => { if (!going.IsSet) entered.Set(); going.Wait(); };
            var agent = new TerminalAgent(terminal, new ClaudeTerminalAgentAdapter(), "0123456789abcdef", "secret", Environment.ProcessId, TimeProvider.System, static _ => 1000);
            link.Bind(agent);
            using var http = new HttpClient();
            async Task Hook(string name, string fields)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, link.Url) { Content = new StringContent("{\"hook_event_name\":\"" + name + "\",\"session_id\":\"s1\",\"transcript_path\":" + JsonSerializer.Serialize(Path.Combine(fixture.Folder, "s1.jsonl")) + "," + fields + "}", Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret");
                try { (await http.SendAsync(request)).Dispose(); }
                catch (HttpRequestException) { /* The link ended with the test. */ }
            }
            await Hook("SessionStart", "\"source\":\"startup\"");
            await WaitFor(() => agent.State().Consistent);
            var program = fixture.Programs[^1];
            const string rule = "────────────────────────────────────────";
            void Editor(string text) => program.Show("\u001b[?2004h\u001b[H\u001b[2J" + rule + "\r\n❯\u00a0" + text + "\r\n" + rule + "\u001b[2;" + (3 + text.Length) + "H");
            Editor("");
            await WaitFor(() => terminal.ReadScreen() is { CursorRow: 1, CursorColumn: 2 } screen && screen.Rows[2].StartsWith(rule, StringComparison.Ordinal));
            var sending = agent.SendAsync(agent.State().Generation, "Hello");
            await WaitFor(() => program.Typed == "\u001b[200~Hello\u001b[201~");
            // The transcript no longer answers: the hook that asks waits for it, and what it asks is not known yet.
            going.Reset();
            Assert.IsTrue(entered.Wait(TestTime.Seconds(30)));
            var asked = Hook("PermissionRequest", "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"}");
            var before = await sending.ContinueWith(_ => agent.State().State, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).WithinAsync(TestTime.Seconds(30));
            Assert.AreEqual(new AgentSendResult("uncertain", "pasted_not_submitted"), await sending);
            Assert.AreNotEqual("asking", before);
            Editor("Hello");
            await WaitFor(() => agent.State().State == "asking");
            Assert.IsFalse(program.Typed.Contains('\r', StringComparison.Ordinal));
            going.Set();
            await link.DisposeAsync();
            await asked.WithinAsync(TestTime.Seconds(30));
        }
        finally
        {
            going.Set();
            await link.DisposeAsync();
        }
    }

    // An agent whose relay takes as long to start as the test says, and whose folder can be kept from being deleted.
    private sealed class SlowAdapter(string folder) : TerminalAgentAdapter, ITerminalAgentRelay
    {
        public readonly ManualResetEventSlim Going = new();
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Ended;
        public override string Id => "slow";
        public override string Name => "Slow";
        public override IReadOnlyList<string> Executables => ["slow"];
        public override bool Links => true;
        public string Url => "slow:";
        public string? Folder => folder;
        public override ITerminalAgentRelay? Relay(AgentLaunch launch)
        {
            Directory.CreateDirectory(folder);
            Reached.TrySetResult();
            Going.Wait();
            return this;
        }
        public void Bind(TerminalAgent agent) { }
        public override TerminalProgram Launch(AgentLaunch launch) => new(launch.Executable, [], new Dictionary<string, string?>());
        public override IReadOnlyList<AgentCapability> Capabilities(AgentState state) => [];
        public ValueTask DisposeAsync() { Ended = true; return ValueTask.CompletedTask; }
    }

    [TestMethod]
    public async Task TheEndOfTheApplicationWaitsForAStartThatGoesOnAndForItsFiles()
    {
        await using var fixture = new Fixture();
        var files = Path.Combine(fixture.Folder, "launch");
        var adapter = new SlowAdapter(files);
        var agents = new DesktopTerminalAgents(fixture.Terminals, fixture.Folder, [adapter], TimeProvider.System, static name => "/programs/" + name);
        var request = new TerminalRequest("project", null, fixture.Folder, null, null, false);
        var starting = Task.Run(() => agents.Start("slow", request));
        await adapter.Reached.Task.WithinAsync(TestTime.Seconds(30));
        // The terminals end first, as they do when the application exits: the program is then not started.
        await fixture.Terminals.CloseAsync();
        var ending = agents.DisposeAsync().AsTask();
        await Task.Delay(TestTime.Milliseconds(300));
        Assert.IsFalse(ending.IsCompleted, "what the start made is not known yet");
        Assert.AreEqual(("exiting", null), agents.Start("slow", request));
        // Something still holds a file of the launch when it is deleted.
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.Combine(files, "held"));
            File.WriteAllText(Path.Combine(files, "held", "agy.log"), "said");
            File.SetUnixFileMode(Path.Combine(files, "held"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        adapter.Going.Set();
        Assert.IsNull((await starting.WithinAsync(TestTime.Seconds(30))).Terminal);
        await WaitFor(() => adapter.Ended);
        if (!OperatingSystem.IsWindows())
        {
            await Task.Delay(300);
            Assert.IsFalse(ending.IsCompleted);
            File.SetUnixFileMode(Path.Combine(files, "held"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        await ending.WithinAsync(TestTime.Seconds(30));
        Assert.IsFalse(Directory.Exists(files), "the files of a launch can hold what the user said");
    }

    [TestMethod]
    public async Task AnAgentThatIsNotInstalledOrNotKnownStartsNoTerminal()
    {
        await using var fixture = new Fixture(installed: false);
        Assert.AreEqual(0, fixture.Agents.Available().Count);
        Assert.AreEqual(("not_installed", null), fixture.Agents.Start("pi", new TerminalRequest("project", null, Path.GetTempPath(), null, null, false)));
        Assert.AreEqual(("unknown_agent", null), fixture.Agents.Start("nothing", new TerminalRequest("project", null, Path.GetTempPath(), null, null, false)));
        Assert.AreEqual(0, fixture.Starts.Count);
        Assert.IsNull(fixture.Agents.LinkUrl);
    }

    [TestMethod]
    public async Task TheEndpointAnswersOnlyTheLaunchThatHoldsItsSecret()
    {
        await using var fixture = new Fixture();
        var (_, agent, start) = fixture.StartPi();
        var (_, other, otherStart) = fixture.StartPi();
        var launch = agent.Launch;
        var token = Token(start);

        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/hello", "0000", token, Hello("0000"))).Status, "A launch nobody started.");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/hello", launch, "forged", Hello(launch))).Status, "A forged token.");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/hello", launch, Token(otherStart), Hello(launch))).Status, "The token of another launch.");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/hello", launch, token, Hello(other.Launch))).Status, "A body that names another launch.");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/hello", launch, token, "{\"launch\":\"" + launch + "\",\"pid\":1}")).Status, "Another process.");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await fixture.Post("/agent/events", launch, token, "{\"launch\":\"" + launch + "\",\"events\":[{\"seq\":1,\"type\":\"open\",\"epoch\":1}]}")).Status, "The token opens nothing but the first request.");
        Assert.AreEqual("starting", agent.State().State);

        var hello = await fixture.Post("/agent/hello", launch, token, Hello(launch));
        Assert.AreEqual(HttpStatusCode.OK, hello.Status);
        var secret = hello.Body.GetProperty("secret").GetString()!;
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/hello", launch, token, Hello(launch))).Status, "The first request replayed.");

        var events = "{\"launch\":\"" + launch + "\",\"events\":[{\"seq\":1,\"type\":\"open\",\"epoch\":1,\"sessionId\":\"s\"}]}";
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await fixture.Post("/agent/events", launch, null, events)).Status);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await fixture.Post("/agent/events", other.Launch, secret, events.Replace(launch, other.Launch, StringComparison.Ordinal))).Status, "The secret of one launch opens no other.");
        Assert.IsNull(agent.State().SessionId);

        var accepted = await fixture.Post("/agent/events", launch, secret, events);
        Assert.AreEqual(HttpStatusCode.OK, accepted.Status);
        Assert.AreEqual(1, accepted.Body.GetProperty("ack").GetInt64());
        Assert.AreEqual("s", agent.State().SessionId);
        // The same request again, as after a lost answer: acknowledged, applied once.
        var generation = agent.State().Generation;
        Assert.AreEqual(1, (await fixture.Post("/agent/events", launch, secret, events)).Body.GetProperty("ack").GetInt64());
        Assert.AreEqual(generation, agent.State().Generation);

        // The host asks for the record as soon as a conversation opens: the agent finds the command waiting.
        var poll = await fixture.Post("/agent/poll", launch, secret, "{\"launch\":\"" + launch + "\"}");
        Assert.AreEqual("branch", poll.Body.GetProperty("commands")[0].GetProperty("type").GetString());
        Assert.AreEqual(HttpStatusCode.NotFound, (await fixture.Post("/agent/other", launch, secret, "{\"launch\":\"" + launch + "\"}")).Status);
    }

    [TestMethod]
    public async Task WhatAProgramSendsCannotBreakTheEndpointOrItsOwnLink()
    {
        await using var fixture = new Fixture();
        var (_, agent, start) = fixture.StartPi();
        var launch = agent.Launch;
        var named = "{\"launch\":\"" + launch + "\"";

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, (await fixture.Post("/agent/hello", launch, Token(start), named + ",\"pad\":\"" + new string('x', DesktopTerminalAgents.MaximumHelloBytes) + "\"}")).Status);
        var secret = (await fixture.Post("/agent/hello", launch, Token(start), Hello(launch))).Body.GetProperty("secret").GetString();

        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/events", launch, secret, "{\"launch\":1}")).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/events", launch, secret, "[]")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await fixture.Post("/agent/result", launch, secret, named + ",\"id\":1,\"result\":{}}")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await fixture.Post("/agent/events", launch, secret, named + ",\"events\":{\"seq\":\"x\"}}")).Status);
        Assert.AreEqual(HttpStatusCode.OK, (await fixture.Post("/agent/events", launch, secret, named + ",\"events\":[1,null,{\"seq\":\"x\"},{\"seq\":1,\"type\":7,\"epoch\":\"e\"},{\"seq\":2,\"type\":\"message_update\",\"epoch\":-1,\"live\":{},\"text\":5}]}")).Status);
        Assert.AreEqual(0, agent.Read(0).Rows.Length);
        var accepted = await fixture.Post("/agent/events", launch, secret, named + ",\"events\":[{\"seq\":3,\"type\":\"open\",\"epoch\":1,\"sessionId\":\"s\"}]}");
        Assert.AreEqual(HttpStatusCode.OK, accepted.Status, "The link still works.");
        Assert.AreEqual("s", agent.State().SessionId);
    }

    [TestMethod]
    public async Task AnAgentWhoseTerminalWasClosedIsToldToStop()
    {
        await using var fixture = new Fixture();
        var (terminal, agent, start) = fixture.StartPi();
        var secret = (await fixture.Post("/agent/hello", agent.Launch, Token(start), Hello(agent.Launch))).Body.GetProperty("secret").GetString();

        terminal.Close();
        var limit = DateTime.UtcNow + TestTime.Seconds(30);
        while (fixture.Terminals.Find(terminal.Id) is not null)
        {
            Assert.IsTrue(DateTime.UtcNow < limit, "The terminal was not closed.");
            await Task.Delay(10);
        }

        Assert.AreEqual(HttpStatusCode.Gone, (await fixture.Post("/agent/poll", agent.Launch, secret, "{\"launch\":\"" + agent.Launch + "\"}")).Status);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await fixture.Post("/agent/poll", agent.Launch, secret, "{\"launch\":\"" + agent.Launch + "\"}")).Status, "The launch is forgotten.");
        Assert.IsNull(fixture.Agents.Find(terminal.Id));
    }
}
