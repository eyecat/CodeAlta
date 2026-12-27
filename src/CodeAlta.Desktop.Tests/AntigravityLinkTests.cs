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
            Adapter = new AntigravityTerminalAgentAdapter();
            var launch = new AgentLaunch("agy", _folder.FullName, "0123456789abcdef", null, "secret", Path.Combine(_folder.FullName, "state"));
            Private = Directory.CreateDirectory(Path.Combine(_folder.FullName, "launch")).FullName;
            Link = AntigravityLink.Start(_folder.FullName, "secret", Private, TestTime.Milliseconds(300));
            var (_, terminal) = _terminals.Create(new TerminalRequest("project", null, _folder.FullName, null, null, false));
            Agent = new TerminalAgent(terminal!, Adapter, launch.Launch, "secret", Program.ProcessId, TimeProvider.System, static _ => 1000);
            Link.Bind(Agent);
        }

        public FakeTerminalProgram Program { get; } = new();
        public TerminalAgentAdapter Adapter { get; }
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
        /// <summary>Whether a stream that is asked for is given no answer at all.</summary>
        public volatile bool Unanswered;
        /// <summary>The status the server gives when it is asked whether it answers, and what it says to an answer.</summary>
        public volatile int PulseStatus = 200;
        public volatile string Reply = "{}";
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
                            while (Unanswered) await Task.Delay(20);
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
                            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Reply));
                            context.Response.Close();
                            return;
                        }
                        if (path.EndsWith("/Heartbeat", StringComparison.Ordinal)) context.Response.StatusCode = PulseStatus;
                        await context.Response.OutputStream.WriteAsync("{}"u8.ToArray());
                        context.Response.Close();
                    }
                    catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or IOException or InvalidOperationException) { }
                });
            }
        }

        public void Tell(string state, string? conversation = null, string version = "1.6.4")
            => File.WriteAllText(Path.Combine(Private, AntigravityLink.StateName), JsonSerializer.Serialize(new Dictionary<string, string> { ["version"] = version, ["agent_state"] = state, ["conversation_id"] = conversation ?? "", ["transcript_path"] = conversation is null ? "" : Transcript }));

        /// <summary>Writes something else in the place of the state.</summary>
        public void Garble(string content) => File.WriteAllText(Path.Combine(Private, AntigravityLink.StateName), content);

        public void Forget(string name) => File.Delete(Path.Combine(Private, name));

        public void Log(string line) => File.AppendAllText(Path.Combine(Private, AntigravityLink.LogName), line + "\n");

        /// <summary>The program says where its server listens.</summary>
        public void Listen() => Log($"I server.go:1863] Language server listening on random port at {_port} for HTTP");

        /// <summary>The program starts with its server, and shows a conversation.</summary>
        public async Task Serve(string steps = "")
        {
            Editor();
            Listen();
            Tell("idle", First);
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
        public void Editor(string text = "", char mark = '>', string kept = " Agent") => Program.Show("\u001b[?2004h\u001b[H\u001b[2J" + kept + "\r\n" + Rule + "\r\n" + mark + " " + text + "\r\n" + Rule + "\u001b[3;" + (3 + text.Length) + "H");

        /// <summary>Draws the empty editor while the program keeps a message for later, and says so.</summary>
        public void Keeping(string text) => Program.Show("\u001b[H\u001b[2J▸ " + text + " (alt+m to send immediately)\r\n" + Rule + "\r\n>\r\n" + Rule + "\r\n  Press up to edit queued messages\u001b[3;3H");

        /// <summary>Draws a screen without an editor.</summary>
        public void Question() => Program.Show("\u001b[H\u001b[2J" + Rule + "\r\nQuestion 1/1: Pick one?\r\n> 1. red\r\n  2. blue\u001b[3;1H");

        public async ValueTask DisposeAsync()
        {
            (Silent, Unanswered) = (false, false);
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
    }

    private const string Asking = "{\"type\":\"CORTEX_STEP_TYPE_GENERIC\",\"status\":\"CORTEX_STEP_STATUS_WAITING\",\"metadata\":{\"toolCall\":{\"id\":\"c\",\"name\":\"run_command\",\"argumentsJson\":\"{\\\"CommandLine\\\":\\\"ls\\\"}\"}},\"requestedInteraction\":{\"permission\":{\"resource\":{\"action\":\"command\",\"target\":\"ls\"}}}}";

    [TestMethod]
    [DataRow(true, DisplayName = "The next stream is not answered")]
    [DataRow(false, DisplayName = "An update stops in the middle of its header")]
    public async Task WhatAStreamToldIsUsedForNothingOnceItEnds(bool unanswered)
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        fixture.Frames.Add(Fixture.Update(Asking, running: true));
        await WaitFor(() => fixture.Agent.State().Question is not null);
        var (generation, question) = (fixture.Agent.State().Generation, fixture.Agent.State().Question!.Id);
        // The server goes on answering beside its stream.
        fixture.Unanswered = unanswered;
        fixture.Frames.Add(unanswered ? Fixture.Frame("not json") : Fixture.Frame(string.Empty)[..3]);
        await WaitFor(() => fixture.Agent.State() is { State: "changing" });
        Assert.AreEqual("refused", (await fixture.Agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30))).Status);
        Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
        Assert.AreEqual((0, string.Empty), (fixture.Answers.Count, fixture.Program.Typed));
        if (!unanswered) return;
        // No stream is waited for without an end.
        await WaitFor(() => fixture.Agent.State() is { Limited: true });
    }

    [TestMethod]
    public async Task AServerThatOnlyAnswersWithErrorsIsLeft()
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        fixture.Tell("idle", First);
        File.WriteAllText(fixture.Transcript, string.Empty);
        await Task.Delay(TestTime.Milliseconds(900));
        Assert.IsFalse(fixture.Agent.State().Limited, "a stream that says nothing while nothing happens is no failure");
        fixture.PulseStatus = 500;
        await WaitFor(() => fixture.Agent.State() is { Limited: true, Consistent: true });
    }

    [TestMethod]
    public async Task AConversationConsoleNoLongerShowsIsLeftWhenOnlyTheStateSaysSo()
    {
        const string second = "22222222-2222-2222-2222-222222222222";
        await using var fixture = new Fixture();
        await fixture.Serve();
        var generation = fixture.Agent.State().Generation;
        File.WriteAllText(fixture.Transcript, string.Empty);
        fixture.Forget(AntigravityLink.LogName);
        fixture.Tell("idle", second);
        await WaitFor(() => fixture.Agent.State() is { SessionId: second, Consistent: true, Limited: true });
        Assert.AreEqual("stale", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Reason);
        // The stream that was left is still open at the server: what it says of its conversation is told to nobody, also when it is shown again.
        fixture.Tell("idle", First);
        await WaitFor(() => fixture.Agent.State() is { SessionId: First, Consistent: true });
        fixture.Frames.Add(Fixture.Update("{\"type\":\"CORTEX_STEP_TYPE_USER_INPUT\",\"status\":\"CORTEX_STEP_STATUS_DONE\",\"userInput\":{\"userResponse\":\"old stream\"}}"));
        await Task.Delay(TestTime.Milliseconds(600));
        Assert.AreEqual(0, fixture.Agent.Read(0).Rows.Length);
    }

    [TestMethod]
    public async Task AProgramThatSaysNothingInItsLogOrItsStateIsNotKnownToShowAnything()
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        fixture.Forget(AntigravityLink.LogName);
        fixture.Forget(AntigravityLink.StateName);
        await WaitFor(() => fixture.Agent.State() is { State: "changing" });
    }

    [TestMethod]
    public async Task AnUpdateThatWasReadBeforeItsStreamWasLeftIsToldToNobody()
    {
        const string second = "22222222-2222-2222-2222-222222222222";
        await using var fixture = new Fixture();
        using var going = new ManualResetEventSlim();
        var (held, told) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        fixture.Link.Updating = update =>
        {
            if (!update.GetRawText().Contains("too late", StringComparison.Ordinal)) return;
            held.TrySetResult();
            going.Wait(TestTime.Seconds(30));
            told.TrySetResult();
        };
        static string Said(string text) => "{\"type\":\"CORTEX_STEP_TYPE_USER_INPUT\",\"status\":\"CORTEX_STEP_STATUS_DONE\",\"userInput\":{\"userResponse\":\"" + text + "\"}}";
        await fixture.Serve(Said("in time"));
        // It has a step that is nowhere else: told to the conversation, it would be a row.
        fixture.Frames.Add(Fixture.Update(Said("in time") + "," + Said("too late")));
        await held.Task.WithinAsync(TestTime.Seconds(30));
        // Console shows another conversation, then this one again: the update that waits names the one that is shown.
        foreach (var (shown, streams) in new[] { (second, 2), (First, 3) })
        {
            fixture.Tell("idle", shown);
            fixture.Log($"I conversation_manager.go:2297] Streaming conversation {shown}");
            await WaitFor(() => fixture.Streams == streams);
            fixture.Frames.Add(Fixture.Update(Said("now")));
            await WaitFor(() => fixture.Agent.State() is { Consistent: true } state && state.SessionId == shown);
        }
        var before = fixture.Agent.State();
        going.Set();
        await told.Task.WithinAsync(TestTime.Seconds(30));
        await Task.Delay(TestTime.Milliseconds(300));
        Assert.AreEqual(before.Generation, fixture.Agent.State().Generation);
        Assert.AreEqual("now", fixture.Agent.Read(0).Rows.Single().Text);
        // The stream that is shown goes on.
        fixture.Frames.Add(Fixture.Update(Said("now") + "," + Said("next")));
        await WaitFor(() => fixture.Agent.Read(0).Rows.Length == 2);
    }

    [TestMethod]
    public async Task TheStreamsOfConversationsThatWereLeftEndAndTheLastOneIsShown()
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        for (var number = 2; number <= 6; number++)
        {
            var shown = First.Replace('1', (char)('0' + number));
            fixture.Tell("idle", shown);
            fixture.Log($"I conversation_manager.go:2297] Streaming conversation {shown}");
            await WaitFor(() => fixture.Streams == number);
            fixture.Frames.Add(Fixture.Update());
            await WaitFor(() => fixture.Agent.State() is { Consistent: true } state && state.SessionId == shown);
        }
        // The end of the link waits for every stream: with one that did not end it would take all its patience.
        var began = System.Diagnostics.Stopwatch.StartNew();
        await fixture.Link.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(30));
        Assert.IsTrue(began.Elapsed < ClaudeLink.EndPatience, began.Elapsed.ToString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{\"version\":")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("{\"version\":\"9.9.9\",\"agent_state\":\"idle\"}")]
    [DataRow("{\"version\":\"9.9.9\",\"agent_state\":\"idle\",\"conversation_id\":7}")]
    [DataRow(null)]
    public async Task AStateThatCannotBeReadIsForgottenAfterAWhileAndNotAtOnce(string? content)
    {
        await using var fixture = new Fixture();
        fixture.Editor();
        File.WriteAllText(fixture.Transcript, string.Empty);
        fixture.Tell("idle", First, version: "9.9.9");
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, Limited: true, SessionId: First });
        var generation = fixture.Agent.State().Generation;
        content ??= new string(' ', AntigravityLink.MaximumStateBytes + 1);
        // The program writes it: one look can find it so.
        fixture.Garble(content);
        await Task.Delay(AntigravityLink.LogPace * 2);
        fixture.Tell("idle", First, version: "9.9.9");
        await Task.Delay(AntigravityLink.LogPace * AntigravityLink.LooksWithoutState);
        Assert.AreEqual(generation, fixture.Agent.State().Generation);
        fixture.Garble(content);
        await WaitFor(() => fixture.Agent.State().State == "changing");
        Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
        fixture.Tell("idle", First, version: "9.9.9");
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, State: "idle" });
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
    [DataRow(500, "{}")]
    [DataRow(200, "{\"code\":\"unknown\"}")]
    [DataRow(200, "not json")]
    public async Task AnAnswerIsGivenOnceAndIsUncertainWhenTheServerDoesNotSayWhatItDid(int answerStatus, string reply)
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        fixture.Frames.Add(Fixture.Update(Asking, running: true));
        await WaitFor(() => fixture.Agent.State().Question is { Kind: "permission", Text: "$ ls" });
        var (generation, question) = (fixture.Agent.State().Generation, fixture.Agent.State().Question!.Id);

        fixture.AnswerStatus = 400;
        Assert.AreEqual(new AgentSendResult("refused", "not_answered"), await fixture.Agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30)));
        await WaitFor(() => fixture.Agent.State().Question is not null);
        fixture.AnswerStatus = answerStatus;
        fixture.Reply = reply;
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
        await WaitFor(() => fixture.Agent.Editor('!') is not null);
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

        // While it works, a message is queued once the program shows it among those it keeps. That the editor let go
        // of it, which the user can do too, does not say so.
        foreach (var kept in new[] { true, false })
        {
            var before = fixture.Program.Typed.Length;
            var sending = fixture.Agent.SendAsync(generation, "later");
            await WaitFor(() => fixture.Program.Typed[before..] == "\u001b[200~later\u001b[201~");
            fixture.Editor("later");
            await WaitFor(() => fixture.Program.Typed.EndsWith('\r'));
            await Task.Delay(TestTime.Milliseconds(300));
            Assert.IsFalse(sending.IsCompleted);
            if (kept) fixture.Keeping("later");
            else fixture.Editor();
            Assert.AreEqual(kept ? "queued" : "uncertain", (await sending.WithinAsync(TestTime.Seconds(60))).Status);
            Assert.AreEqual(1, fixture.Program.Typed[before..].Count(static letter => letter == '\r'));
            fixture.Editor();
        }

        // A conversation that starts is named before its file is there, which its first message makes.
        fixture.Tell("idle", First);
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, SessionId: First, State: "idle" });
        generation = fixture.Agent.State().Generation;
        var start = fixture.Program.Typed.Length;
        var opening = fixture.Agent.SendAsync(generation, "Said first");
        await WaitFor(() => fixture.Program.Typed[start..] == "\u001b[200~Said first\u001b[201~");
        fixture.Editor("Said first");
        await WaitFor(() => fixture.Program.Typed.EndsWith('\r'));
        File.WriteAllText(fixture.Transcript, Recorded(0, "Said first", DateTime.UtcNow));
        Assert.AreEqual("delivered", (await opening.WithinAsync(TestTime.Seconds(60))).Status);
        Assert.AreEqual(("Said first", generation), (fixture.Agent.Read(0).Rows.Single().Text, fixture.Agent.State().Generation));
        fixture.Editor();

        File.Delete(Path.Combine(fixture.Private, AntigravityLink.StateName));
        await WaitFor(() => fixture.Agent.State().State == "changing");
        Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
    }

    private static string Recorded(int index, string text, DateTime at)
        => "{\"step_index\":" + index + ",\"source\":\"USER_EXPLICIT\",\"type\":\"USER_INPUT\",\"status\":\"DONE\",\"created_at\":\"" + at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\",\"content\":\"<USER_REQUEST>\\n" + text + "\\n</USER_REQUEST>\"}\n";

    [TestMethod]
    public async Task ARecordThatIsThereLateIsNotOfAConversationThatJustStarted()
    {
        await using var fixture = new Fixture();
        fixture.Editor();
        fixture.Tell("idle", First, version: "9.9.9");
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, Limited: true, SessionId: First });
        var generation = fixture.Agent.State().Generation;
        var sending = fixture.Agent.SendAsync(generation, "old");
        await WaitFor(() => fixture.Program.Typed == "\u001b[200~old\u001b[201~");
        fixture.Editor("old");
        await WaitFor(() => fixture.Program.Typed.EndsWith('\r'));
        // The conversation was resumed: the same words are in it from long ago.
        File.WriteAllText(fixture.Transcript, Recorded(0, "old", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.AreEqual("uncertain", (await sending.WithinAsync(TestTime.Seconds(60))).Status);
        await WaitFor(() => fixture.Agent.State() is { Consistent: true } state && state.Generation != generation && fixture.Agent.Read(0).Rows.Length == 1);
        // Its record is gone: it is not a conversation in which nothing was said.
        File.Delete(fixture.Transcript);
        await WaitFor(() => !fixture.Agent.State().Consistent);
        await Task.Delay(AntigravityLink.LogPace * 4);
        Assert.IsFalse(fixture.Agent.State().Consistent);
        Assert.AreNotEqual("delivered", (await fixture.Agent.SendAsync(fixture.Agent.State().Generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
        // Nor is one whose file was emptied.
        foreach (var content in new[] { string.Empty, "\n", "not json\n", "{\"step_index\":null}\n", "{\"step_index\":-1,\"type\":\"USER_INPUT\"}\n", "{\"step_index\":\"0\",\"type\":\"USER_INPUT\"}\n" })
        {
            File.WriteAllText(fixture.Transcript, content);
            await Task.Delay(AntigravityLink.LogPace * 4);
            Assert.IsFalse(fixture.Agent.State().Consistent, content);
        }
        File.WriteAllText(fixture.Transcript, Recorded(0, "back", DateTime.UtcNow));
        await WaitFor(() => fixture.Agent.State().Consistent && fixture.Agent.Read(0).Rows.Single().Text == "back");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Another conversation than the one of the server")]
    [DataRow(false, DisplayName = "One the log never named")]
    public async Task NothingIsSentFromTheFirstSignThatConsoleShowsAnotherConversation(bool served)
    {
        const string second = "22222222-2222-2222-2222-222222222222";
        await using var fixture = new Fixture();
        if (served) await fixture.Serve();
        else
        {
            fixture.Editor();
            fixture.Listen();
            fixture.Tell("idle");
            await WaitFor(() => fixture.Agent.State() is { Consistent: true, SessionId: null, State: "idle" });
        }
        var generation = fixture.Agent.State().Generation;
        File.WriteAllText(fixture.Transcript, string.Empty);
        fixture.Tell("idle", second);
        await Task.Delay(AntigravityLink.LogPace * 3);
        // It can be one that just changes: the conversation is not closed yet, and takes nothing.
        Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
        Assert.AreEqual(string.Empty, fixture.Program.Typed);
        await WaitFor(() => fixture.Agent.State() is { SessionId: second, Consistent: true, Limited: true });
    }

    [TestMethod]
    [DataRow(true, "{\"version\":\"1.6.4\",\"agent_state\":\"idle\",\"conversation_id\":\"\"}", DisplayName = "With its server, no conversation")]
    [DataRow(false, "{\"version\":\"9.9.9\",\"agent_state\":\"idle\",\"conversation_id\":\"\"}", DisplayName = "No conversation")]
    [DataRow(true, "{}", DisplayName = "With its server, nothing")]
    [DataRow(false, null, DisplayName = "A conversation of a name that is too long")]
    public async Task NothingIsSentWhileTheStateDoesNotNameTheConversation(bool served, string? state)
    {
        await using var fixture = new Fixture();
        var version = served ? "1.6.4" : "9.9.9";
        if (served) await fixture.Serve();
        else
        {
            fixture.Editor();
            fixture.Tell("idle", First, version);
            await WaitFor(() => fixture.Agent.State() is { Consistent: true, Limited: true, SessionId: First });
        }
        var generation = fixture.Agent.State().Generation;
        if (served)
        {
            fixture.Frames.Add(Fixture.Update(Asking, running: true));
            await WaitFor(() => fixture.Agent.State().Question is not null);
            var question = fixture.Agent.State().Question!.Id;
            fixture.Garble(state!);
            await Task.Delay(AntigravityLink.LogPace * 3);
            Assert.AreEqual("refused", (await fixture.Agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30))).Status);
        }
        else
        {
            fixture.Garble(state ?? "{\"version\":\"9.9.9\",\"agent_state\":\"idle\",\"conversation_id\":\"" + new string('1', 129) + "\"}");
            await Task.Delay(AntigravityLink.LogPace * 3);
            Assert.AreEqual((First, generation), (fixture.Agent.State().SessionId, fixture.Agent.State().Generation), "it is no other conversation");
            Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
        }
        Assert.AreEqual((0, string.Empty), (fixture.Answers.Count, fixture.Program.Typed));
        // The state names it again: it takes messages.
        fixture.Tell("idle", First, version);
        if (served) fixture.Frames.Add(Fixture.Update(Asking.Replace("WAITING", "DONE", StringComparison.Ordinal)));
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, SessionId: First, State: "idle" });
        await Task.Delay(AntigravityLink.LogPace * 3);
        var sending = fixture.Agent.SendAsync(fixture.Agent.State().Generation, "hello");
        await WaitFor(() => fixture.Program.Typed == "\u001b[200~hello\u001b[201~");
        fixture.Editor("typed hello");
        Assert.AreEqual("uncertain", (await sending.WithinAsync(TestTime.Seconds(60))).Status);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task AProgramThatNoLongerNamesItsConversationIsNotKnownToShowAnyUntilItNamesOne(bool served, bool garbled)
    {
        const string second = "22222222-2222-2222-2222-222222222222";
        await using var fixture = new Fixture();
        var version = served ? "1.6.4" : "9.9.9";
        // Before its first prompt it names none, for as long as it likes, and takes messages.
        fixture.Editor();
        if (served) fixture.Listen();
        fixture.Tell("idle", version: version);
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, SessionId: null });
        var generation = fixture.Agent.State().Generation;
        await Task.Delay(AntigravityLink.LogPace * (AntigravityLink.LooksWithoutState + 3));
        Assert.AreEqual((generation, "idle", !served), (fixture.Agent.State().Generation, fixture.Agent.State().State, fixture.Agent.State().Limited));
        File.WriteAllText(fixture.Transcript, string.Empty);
        fixture.Tell("idle", First, version);
        if (served)
        {
            fixture.Log($"I conversation_manager.go:2297] Streaming conversation {First}");
            fixture.Frames.Add(Fixture.Update());
        }
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, SessionId: First });
        if (garbled)
        {
            fixture.Garble("{}");
            await WaitFor(() => fixture.Agent.State().State == "changing");
        }
        // The log can be read all along: it says nothing while nothing changes.
        fixture.Tell("idle", version: version);
        await WaitFor(() => fixture.Agent.State().State == "changing");
        await Task.Delay(AntigravityLink.LogPace * (AntigravityLink.LooksWithoutState + 3));
        var lost = fixture.Agent.State();
        Assert.AreEqual(("changing", false), (lost.State, lost.Consistent));
        Assert.AreEqual("refused", (await fixture.Agent.SendAsync(lost.Generation, "hello").WithinAsync(TestTime.Seconds(30))).Status);
        Assert.AreEqual(string.Empty, fixture.Program.Typed);
        fixture.Tell("idle", second, version);
        await WaitFor(() => fixture.Agent.State() is { Consistent: true, SessionId: second, State: "idle" });
        var sending = fixture.Agent.SendAsync(fixture.Agent.State().Generation, "hello");
        await WaitFor(() => fixture.Program.Typed == "\u001b[200~hello\u001b[201~");
        fixture.Editor("typed hello");
        Assert.AreEqual("uncertain", (await sending.WithinAsync(TestTime.Seconds(60))).Status);
    }

    [TestMethod]
    public async Task AnAnswerWhoseQuestionChangedBeforeItLeftDoesNotReachTheServer()
    {
        await using var fixture = new Fixture();
        await fixture.Serve();
        fixture.Frames.Add(Fixture.Update(Asking, running: true));
        await WaitFor(() => fixture.Agent.State().Question is { Text: "$ ls" });
        var (generation, question) = (fixture.Agent.State().Generation, fixture.Agent.State().Question!.Id);
        // The same call of the same step, which now asks for something else.
        fixture.Frames.Add(Fixture.Update(Asking.Replace("ls", "rm file", StringComparison.Ordinal), running: true));
        await WaitFor(() => fixture.Agent.State().Question is { Text: "$ rm file" });
        Assert.AreEqual(new AgentSendResult("refused", "not_asked"), await fixture.Agent.AnswerAsync(generation, question, "allow").WithinAsync(TestTime.Seconds(30)));
        Assert.AreEqual(0, fixture.Answers.Count);
        // A choice that is no text is Console's; the one that follows is read, by the same stream.
        const string choice = "{\"type\":\"CORTEX_STEP_TYPE_ASK_QUESTION\",\"status\":\"CORTEX_STEP_STATUS_WAITING\",\"metadata\":{\"toolCall\":{\"id\":\"NAME\",\"name\":\"ask_question\",\"argumentsJson\":\"{}\"}},\"requestedInteraction\":{\"askQuestion\":{\"questions\":[{\"question\":\"Pick?\",\"options\":[{\"id\":\"1\",\"text\":\"red\"},{\"id\":\"2\",\"text\":\"LABEL\"}]}]}}}";
        static string Choice(string name, string label) => choice.Replace("NAME", name, StringComparison.Ordinal).Replace("LABEL", label, StringComparison.Ordinal);
        fixture.Frames.Add(Fixture.Update(Choice("k1", "\\uFFFE"), running: true));
        await WaitFor(() => fixture.Agent.State() is { State: "asking", Question: null });
        fixture.Frames.Add(Fixture.Update(Choice("k2", "blue"), running: true));
        await WaitFor(() => fixture.Agent.State().Question is { Kind: "choice" });
        Assert.AreEqual(1, fixture.Streams);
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
