using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeAlta.Core.Terminals;
using CodeAlta.Desktop.Terminals;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The link of an Antigravity CLI over its real files and a server of the loopback played by the test: which way it
/// reads the program, what makes it leave the server, and what it types.
/// </summary>
[TestClass]
public sealed class AntigravityLinkTests
{
    private const string First = "11111111-1111-1111-1111-111111111111";
    private const string Rule = "────────────────────────────────────────";

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("codealta-agy-");
        private readonly DesktopTerminals _terminals;
        private readonly HttpListener _server = new();
        private readonly int _port;
        private int _streams;

        public Fixture()
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                _port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            _server.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _server.Start();
            _ = Task.Run(ServeAsync);
            var profiles = new TerminalProfiles(static name => name == "SHELL" ? "/shell/sh" : null, static path => path == "/shell/sh", static () => [], static _ => [], windows: false, mac: false);
            _terminals = new DesktopTerminals("1.2.3", profiles, _ => Program, TimeProvider.System);
            var adapter = new AntigravityTerminalAgentAdapter();
            var launch = new AgentLaunch("agy", _folder.FullName, "0123456789abcdef", null, "secret", Path.Combine(_folder.FullName, "state"));
            Private = Directory.CreateDirectory(Path.Combine(_folder.FullName, "launch")).FullName;
            Link = AntigravityLink.Start(_folder.FullName, "secret", Private, TestTime.Milliseconds(300));
            var (_, terminal) = _terminals.Create(new TerminalRequest("project", null, _folder.FullName, null, null, false));
            Agent = new TerminalAgent(terminal!, adapter, launch.Launch, "secret", Program.ProcessId, TimeProvider.System, static _ => 1000);
            Link.Bind(Agent);
        }

        public FakeTerminalProgram Program { get; } = new();
        public string Private { get; }
        public AntigravityLink Link { get; }
        public TerminalAgent Agent { get; }
        public string Transcript => Path.Combine(_folder.FullName, "transcript.jsonl");
        /// <summary>The frames the stream is given.</summary>
        public BlockingCollection<byte[]> Frames { get; } = new();
        /// <summary>How many streams were asked for: only the last one is given frames.</summary>
        public int Streams => Volatile.Read(ref _streams);
        /// <summary>Whether the server answers anything but its open stream.</summary>
        public volatile bool Silent;
        /// <summary>The status answers to questions get.</summary>
        public volatile int AnswerStatus = 200;
        public ConcurrentQueue<string> Answers { get; } = new();

        private async Task ServeAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await _server.GetContextAsync(); }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var path = context.Request.Url!.AbsolutePath;
                        if (context.Request.Headers["x-codeium-csrf-token"] != "secret") { context.Response.StatusCode = 403; context.Response.Close(); return; }
                        if (path.EndsWith("/StreamAgentStateUpdates", StringComparison.Ordinal))
                        {
                            context.Response.SendChunked = true;
                            var mine = Interlocked.Increment(ref _streams);
                            while (mine == Streams && !Frames.IsCompleted)
                            {
                                if (!Frames.TryTake(out var frame, 20)) continue;
                                // A frame that waits for the next stream is not for one that ended.
                                if (mine != Streams) { Frames.Add(frame); return; }
                                await context.Response.OutputStream.WriteAsync(frame);
                                await context.Response.OutputStream.FlushAsync();
                            }
                            return;
                        }
                        while (Silent) await Task.Delay(20);
                        if (path.EndsWith("/HandleCascadeUserInteraction", StringComparison.Ordinal))
                        {
                            using var reader = new StreamReader(context.Request.InputStream);
                            Answers.Enqueue(await reader.ReadToEndAsync());
                            context.Response.StatusCode = AnswerStatus;
                        }
                        await context.Response.OutputStream.WriteAsync("{}"u8.ToArray());
                        context.Response.Close();
                    }
                    catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or IOException or InvalidOperationException) { }
                });
            }
        }

        public void Tell(string state, string? conversation = null, string version = "1.6.4")
            => File.WriteAllText(Path.Combine(Private, AntigravityLink.StateName), JsonSerializer.Serialize(new Dictionary<string, string> { ["version"] = version, ["agent_state"] = state, ["conversation_id"] = conversation ?? "", ["transcript_path"] = conversation is null ? "" : Transcript }));

        public void Log(string line) => File.AppendAllText(Path.Combine(Private, AntigravityLink.LogName), line + "\n");

        /// <summary>The program starts with its server, and shows a conversation.</summary>
        public async Task Serve(string steps = "")
        {
            Editor();
            Log($"I server.go:1863] Language server listening on random port at {_port} for HTTP");
            Tell("idle");
            Log($"I conversation_manager.go:2297] Streaming conversation {First}");
            Frames.Add(Update(steps));
            await WaitFor(() => Agent.State() is { Consistent: true, SessionId: First });
        }

        public static byte[] Update(string steps = "", bool running = false)
        {
            var count = steps.Length == 0 ? 0 : steps.Split("\"status\"").Length - 1;
            return Frame("{\"update\":{\"trajectoryId\":\"t1\",\"status\":\"CASCADE_RUN_STATUS_" + (running ? "RUNNING" : "IDLE") + "\",\"mainTrajectoryUpdate\":{\"stepsUpdate\":{\"indices\":[" + string.Join(',', Enumerable.Range(0, count)) + "],\"steps\":[" + steps + "]}}}}");
        }

        public static byte[] Frame(string json, uint? length = null)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var frame = new byte[5 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), length ?? (uint)body.Length);
            body.CopyTo(frame, 5);
            return frame;
        }

        /// <summary>Draws the editor of the program with a text, the cursor after it.</summary>
        public void Editor(string text = "", char mark = '>') => Program.Show("\u001b[?2004h\u001b[H\u001b[2J" + Rule + "\r\n" + mark + " " + text + "\r\n" + Rule + "\u001b[2;" + (3 + text.Length) + "H");

        /// <summary>Draws a screen without an editor.</summary>
        public void Question() => Program.Show("\u001b[H\u001b[2J" + Rule + "\r\nQuestion 1/1: Pick one?\r\n> 1. red\r\n  2. blue\u001b[3;1H");

        public async ValueTask DisposeAsync()
        {
            Silent = false;
            Frames.CompleteAdding();
            await Link.DisposeAsync();
            _server.Close();
            await _terminals.CloseAsync();
            _folder.Delete(recursive: true);
        }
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

    private static string State(TerminalAgent agent, string capability) => agent.Capabilities().Single(item => item.Id == capability).State;

    [TestMethod]
    [DataRow(true, DisplayName = "An update that is too large to read")]
    [DataRow(false, DisplayName = "A server that no longer answers")]
    public async Task AServerThatTellsNoMoreIsLeftForWhatTheProgramDocuments(bool oversized)
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        var generation = fixture.Agent.State().Generation;
        Assert.AreEqual(AgentCapabilities.Supported, State(fixture.Agent, AgentCapabilities.LiveText));
        File.WriteAllText(fixture.Transcript, "{\"step_index\":0,\"source\":\"USER_EXPLICIT\",\"type\":\"USER_INPUT\",\"status\":\"DONE\",\"content\":\"<USER_REQUEST>\\nSaid meanwhile\\n</USER_REQUEST>\"}\n");
        fixture.Tell("idle", First);

        if (oversized) fixture.Frames.Add(Fixture.Frame(string.Empty, AntigravityLink.MaximumUpdateBytes + 1));
        else fixture.Silent = true;

        await WaitFor(() => fixture.Agent.State() is { Limited: true, Consistent: true });
        Assert.AreNotEqual(generation, fixture.Agent.State().Generation, "a draft was written for what was shown before");
        Assert.AreEqual("Said meanwhile", fixture.Agent.Read(0).Rows.Single().Text);
        Assert.AreEqual(AgentCapabilities.Unavailable, State(fixture.Agent, AgentCapabilities.LiveText));
        // What the stream that was left still says is told to nobody.
        fixture.Silent = false;
        fixture.Frames.Add(Fixture.Update("{\"type\":\"CORTEX_STEP_TYPE_USER_INPUT\",\"status\":\"CORTEX_STEP_STATUS_DONE\",\"userInput\":{\"userResponse\":\"old stream\"}}"));
        await Task.Delay(TestTime.Milliseconds(600));
        Assert.IsFalse(fixture.Agent.Read(0).Rows.Any(static row => row.Text == "old stream"));
    }

    [TestMethod]
    public async Task AStreamThatStartsAgainIsReadAsAnotherConversationWithNothingOfTheOneBefore()
    {
        await using var fixture = new Fixture();
        const string said = "{\"type\":\"CORTEX_STEP_TYPE_USER_INPUT\",\"status\":\"CORTEX_STEP_STATUS_DONE\",\"userInput\":{\"userResponse\":\"";
        await fixture.Serve(said + "one\"}}," + said + "two\"}}");
        await WaitFor(() => fixture.Agent.Read(0).Rows.Length == 2);
        var generation = fixture.Agent.State().Generation;
        // The stream breaks in the middle of an update, and the next one starts with what is left of the conversation.
        fixture.Frames.Add(Fixture.Frame("not json"));
        await WaitFor(() => fixture.Streams == 2);
        fixture.Frames.Add(Fixture.Update(said + "one\"}}"));
        await WaitFor(() => fixture.Agent.State() is { Consistent: true } state && state.Generation != generation && fixture.Agent.Read(0).Rows.Length == 1);
        Assert.IsFalse(fixture.Agent.State().Limited);
    }

    [TestMethod]
    public async Task AnAnswerIsGivenOnceAndIsUncertainWhenTheServerDoesNotSayWhatItDid()
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        fixture.Frames.Add(Fixture.Update("{\"type\":\"CORTEX_STEP_TYPE_GENERIC\",\"status\":\"CORTEX_STEP_STATUS_WAITING\",\"metadata\":{\"toolCall\":{\"id\":\"c\",\"name\":\"run_command\",\"argumentsJson\":\"{\\\"CommandLine\\\":\\\"ls\\\"}\"}},\"requestedInteraction\":{\"permission\":{\"resource\":{\"action\":\"command\",\"target\":\"ls\"}}}}", running: true));
        await WaitFor(() => fixture.Agent.State().Question is { Kind: "permission", Text: "ls" });
        var (generation, question) = (fixture.Agent.State().Generation, fixture.Agent.State().Question!.Id);

        fixture.AnswerStatus = 400;
        Assert.AreEqual(new AgentSendResult("refused", "not_answered"), await fixture.Agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30)));
        await WaitFor(() => fixture.Agent.State().Question is not null);
        fixture.AnswerStatus = 500;
        Assert.AreEqual(new AgentSendResult("uncertain", "no_answer"), await fixture.Agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30)));
        Assert.AreEqual("refused", (await fixture.Agent.AnswerAsync(generation, question, "deny").WithinAsync(TestTime.Seconds(30))).Status);
        Assert.AreEqual(2, fixture.Answers.Count, "it is not answered a second time");
        Assert.IsTrue(fixture.Agent.State() is { State: "asking", Question: null }, "Console still asks");
    }

    [TestMethod]
    public async Task WithoutItsServerAScreenWithoutAnEditorIsAQuestionAndALostStateEndsTheConversation()
    {
        await using var fixture = new Fixture();
        fixture.Editor();
        fixture.Tell("idle", version: "9.9.9");
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, Limited: true, State: "idle" });
        var generation = fixture.Agent.State().Generation;

        // The shell mode of the program has another mark: a message would run as a command.
        fixture.Editor("ls", '!');
        var refused = await fixture.Agent.SendAsync(generation, "rm -r .").WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual("refused", refused.Status);
        Assert.AreEqual(string.Empty, fixture.Program.Typed);
        fixture.Editor();
        await WaitFor(() => fixture.Agent.State().State == "idle");

        fixture.Tell("tool_use");
        fixture.Question();
        await WaitFor(() => fixture.Agent.State() is { State: "asking", Question: null });
        Assert.AreEqual(new AgentSendResult("refused", "asking"), await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30)));
        fixture.Editor();
        await WaitFor(() => fixture.Agent.State().State == "working");

        // While it works, a message is queued once the editor let go of it, and not before.
        var sending = fixture.Agent.SendAsync(generation, "later");
        await WaitFor(() => fixture.Program.Typed == "\u001b[200~later\u001b[201~");
        fixture.Editor("later");
        await WaitFor(() => fixture.Program.Typed.EndsWith('\r'));
        await Task.Delay(TestTime.Milliseconds(300));
        Assert.IsFalse(sending.IsCompleted);
        fixture.Editor();
        Assert.AreEqual("queued", (await sending.WithinAsync(TestTime.Seconds(30))).Status);

        File.Delete(Path.Combine(fixture.Private, AntigravityLink.StateName));
        await WaitFor(() => fixture.Agent.State().State == "changing");
        Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);

        await fixture.Link.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(30));
        Assert.IsFalse(Directory.Exists(fixture.Private), "the log holds what the user said");
    }

    [TestMethod]
    public async Task TheFilesOfALaunchAreInAFolderOnlyItsUserEnters()
    {
        var folder = Directory.CreateTempSubdirectory("codealta-agy-launch-");
        try
        {
            var adapter = new AntigravityTerminalAgentAdapter();
            var launch = new AgentLaunch("agy", folder.FullName, "0123456789abcdef", null, "secret", Path.Combine(folder.FullName, "state"));
            await using var relay = adapter.Relay(launch);
            var program = adapter.Launch(launch with { LinkUrl = relay!.Url });
            var log = program.Arguments[program.Arguments.ToList().IndexOf("--log-file") + 1];
            if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(log)!));
            StringAssert.Contains(program.Arguments[^1], AntigravityLink.StateName);
        }
        finally { folder.Delete(recursive: true); }
    }
}
