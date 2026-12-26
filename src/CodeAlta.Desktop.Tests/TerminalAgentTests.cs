using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Core.Terminals;
using CodeAlta.Desktop.Terminals;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The conversation the host holds of an agent that runs in a terminal: what it takes from the agent, what it
/// refuses, and what it gives the page. The agent is played by the test, event by event.
/// </summary>
[TestClass]
public sealed class TerminalAgentTests
{
    private const string Token = "token-of-the-launch";
    private const string Launch = "0123456789abcdef";
    private static readonly TimeSpan Patience = TestTime.Seconds(30);

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("codealta-terminal-agent-");
        private readonly DesktopTerminals _terminals;
        private long _sequence;

        public Fixture(TimeProvider? time = null)
        {
            var profiles = new TerminalProfiles(static name => name == "SHELL" ? "/shell/sh" : null, static path => path == "/shell/sh", static () => [], static _ => [], windows: false, mac: false);
            _terminals = new DesktopTerminals("1.2.3", profiles, _ => Program, TimeProvider.System);
            var (status, terminal) = _terminals.Create(new TerminalRequest("project", null, _folder.FullName, null, null, false));
            Assert.AreEqual("ok", status);
            Agent = new TerminalAgent(terminal!, new PiTerminalAgentAdapter(), Launch, Token, Program.ProcessId, time ?? TimeProvider.System, _ => Started);
        }

        public FakeTerminalProgram Program { get; } = new();
        public TerminalAgent Agent { get; }
        /// <summary>When the process of the program started, as the system would say now.</summary>
        public long Started { get; set; } = 1000;

        /// <summary>The agent sends events, numbered one after the other.</summary>
        public void Emit(params string[] events) => Agent.Accept(Json("[" + string.Join(",", events.Select(item => "{\"seq\":" + ++_sequence + "," + item[1..])) + "]"));

        /// <summary>The agent sends one event with the number the test gives it.</summary>
        public long EmitAt(long sequence, string item)
        {
            _sequence = Math.Max(_sequence, sequence);
            return Agent.Accept(Json("[{\"seq\":" + sequence + "," + item[1..] + "]"));
        }

        /// <summary>The agent asks for its commands and is given the one of a type.</summary>
        public async Task<JsonObject> Take(string type)
        {
            var limit = DateTime.UtcNow + Patience;
            while (DateTime.UtcNow < limit)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)); // not a limit: one look of the loop, whose limit is Patience
                JsonArray commands;
                try { commands = await Agent.PollAsync(stop.Token); }
                catch (OperationCanceledException) { continue; }
                foreach (var command in commands)
                {
                    if ((string?)command!["type"] == type) return (JsonObject)command.DeepClone();
                }
            }
            Assert.Fail($"No '{type}' command was given to the agent.");
            return null!;
        }

        /// <summary>Links the agent and opens a conversation whose record has the entries given.</summary>
        public async Task Open(int epoch = 1, string entries = "")
        {
            if (Agent.State().State == "starting") Assert.IsNotNull(Agent.Hello(Token, Program.ProcessId));
            Emit("{\"type\":\"open\",\"epoch\":" + epoch + ",\"sessionId\":\"s" + epoch + "\"}");
            var branch = await Take("branch");
            Agent.Result((string)branch["id"]!, Json("{\"status\":\"ok\",\"entries\":[" + entries + "]}"));
            await Until(() => Agent.State().Consistent, "The rows of the conversation");
        }

        public void Dispose()
        {
            _terminals.CloseAsync().GetAwaiter().GetResult();
            _folder.Delete(recursive: true);
        }
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var limit = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > limit) Assert.Fail(what + " did not happen.");
            await Task.Delay(10);
        }
    }

    [TestMethod]
    public void TheSecretIsGivenOnceToTheProcessTheHostStarted()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        Assert.AreEqual("starting", agent.State().State);

        Assert.IsNull(agent.Hello("another-token", fixture.Program.ProcessId), "A forged token.");
        Assert.IsNull(agent.Hello(Token, fixture.Program.ProcessId + 1), "A child of the agent that read its environment.");
        fixture.Started = 2000;
        Assert.IsNull(agent.Hello(Token, fixture.Program.ProcessId), "Another process that was given the same number.");
        fixture.Started = 1000;

        var secret = agent.Hello(Token, fixture.Program.ProcessId);
        Assert.IsNotNull(secret);
        Assert.IsNull(agent.Hello(Token, fixture.Program.ProcessId), "The token used a second time.");
        Assert.IsTrue(agent.Authorized(secret));
        Assert.IsFalse(agent.Authorized(Token), "The token is not the secret.");
        Assert.IsFalse(agent.Authorized(null));
    }

    [TestMethod]
    public async Task AMessageBeingWrittenBecomesItsRecordedEntryOnce()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open(entries: "{\"id\":\"e1\",\"role\":\"user\",\"text\":\"before\",\"timestamp\":1798157088086}");
        var opened = agent.Read(0);
        Assert.AreEqual(1, opened.Rows.Length);
        Assert.AreEqual("2026-12-25T00:04:48.0860000+00:00", opened.Rows[0].Timestamp, "Milliseconds are given to the page as a date.");

        fixture.Emit("{\"type\":\"state\",\"epoch\":1,\"busy\":true}",
            "{\"type\":\"message_start\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"\"}",
            "{\"type\":\"message_update\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Hello\"}");
        var writing = agent.Read(opened.State.Revision);
        Assert.AreEqual("working", writing.State.State);
        Assert.AreEqual(1, writing.Rows.Length, "Only what changed is read again.");
        Assert.IsTrue(writing.Rows[0].Provisional);
        var key = writing.Rows[0].Key;

        fixture.Emit("{\"type\":\"message_update\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Hello world\"}");
        var grown = agent.Read(writing.State.Revision).Rows.Single();
        Assert.AreEqual("Hello world", grown.Text);
        Assert.AreEqual(5, grown.SameUntil, "The page is told what part it already has.");

        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"leafId\":\"e2\",\"entries\":[{\"id\":\"e2\",\"live\":7,\"role\":\"assistant\",\"text\":\"Hello world.\"}]}",
            "{\"type\":\"state\",\"epoch\":1,\"busy\":false}",
            // What the agent says late of the writing of a recorded message changes nothing.
            "{\"type\":\"message_update\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Hello wor\"}");
        var done = agent.Read(0);
        Assert.AreEqual("idle", done.State.State);
        CollectionAssert.AreEqual(new[] { "before", "Hello world." }, done.Rows.Select(static row => row.Text).ToArray(), "The answer is there once.");
        Assert.AreEqual(key, done.Rows[1].Key, "The row keeps its place on the page.");
        Assert.AreEqual("e2", done.Rows[1].EntryId);
        Assert.IsFalse(done.Rows[1].Provisional);

        // The record read again has the same entry: it is not a second row.
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e2\",\"role\":\"assistant\",\"text\":\"Hello world.\"}]}");
        Assert.AreEqual(2, agent.Read(0).Rows.Length);
    }

    [TestMethod]
    public async Task AnEntryThatWasNotShownWhileWrittenGoesBeforeTheAnswerThatFollowsIt()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open(entries: "{\"id\":\"e1\",\"role\":\"user\",\"text\":\"before\"}");
        fixture.Emit("{\"type\":\"message_start\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"\"}",
            "{\"type\":\"message_update\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Zebra\"}");
        var writing = agent.Read(0);

        // What the user ran in Console is known only once the turn is recorded, with the answer that was shown.
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"leafId\":\"e3\",\"entries\":[{\"id\":\"e2\",\"role\":\"user\",\"text\":\"/skill:zebra\"},{\"id\":\"e3\",\"live\":7,\"role\":\"assistant\",\"text\":\"Zebra.\"}]}");
        var done = agent.Read(writing.State.Revision);
        CollectionAssert.AreEqual(new[] { "before", "/skill:zebra", "Zebra." }, done.Rows.Select(static row => row.Text).ToArray(), "An order that changed is told as a whole.");
        Assert.IsTrue(done.State.Reset > writing.State.Revision);
    }

    [TestMethod]
    public async Task AMessageTheAgentGaveUpBeforeRecordingItLeavesTheConversation()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open(entries: "{\"id\":\"e1\",\"role\":\"user\",\"text\":\"before\"}");
        fixture.Emit("{\"type\":\"message_start\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Half an\"}");
        var writing = agent.Read(0);
        Assert.AreEqual(2, writing.Rows.Length);

        fixture.Emit("{\"type\":\"message_discard\",\"epoch\":1,\"live\":7}");
        var after = agent.Read(writing.State.Revision);
        CollectionAssert.AreEqual(new[] { "before" }, after.Rows.Select(static row => row.Text).ToArray(), "The page is told the rows that are left, as a whole.");
        Assert.IsTrue(after.State.Reset > writing.State.Revision);
        // A message that was recorded is not given up, by the number it was written under or by none.
        fixture.Emit("{\"type\":\"message_start\",\"epoch\":1,\"live\":8,\"role\":\"assistant\",\"text\":\"Whole\"}",
            "{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e2\",\"live\":8,\"role\":\"assistant\",\"text\":\"Whole.\"}]}",
            "{\"type\":\"message_discard\",\"epoch\":1,\"live\":8}",
            "{\"type\":\"message_discard\",\"epoch\":1,\"live\":0}");
        CollectionAssert.AreEqual(new[] { "before", "Whole." }, agent.Read(0).Rows.Select(static row => row.Text).ToArray());
    }

    [TestMethod]
    public async Task AnAnswerRecordedWhileTheRecordIsReadAgainIsKept()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open(entries: "{\"id\":\"e1\",\"role\":\"user\",\"text\":\"question\"}");
        fixture.Emit("{\"type\":\"message_start\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Ans\"}", "{\"type\":\"lost\",\"epoch\":1}");
        var branch = await fixture.Take("branch");
        // The agent made its answer while the message was being written, so the answer does not hold it; the message
        // is recorded before the host has applied that answer.
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e2\",\"live\":7,\"role\":\"assistant\",\"text\":\"Answer.\"}]}");
        agent.Result((string)branch["id"]!, Json("{\"status\":\"ok\",\"entries\":[{\"id\":\"e1\",\"role\":\"user\",\"text\":\"question\"}]}"));
        await Until(() => agent.State().Consistent, "The rows read again");
        CollectionAssert.AreEqual(new[] { "question", "Answer." }, agent.Read(0).Rows.Select(static row => row.Text).ToArray());

        // The next reading replaces it as any recorded row.
        fixture.Emit("{\"type\":\"lost\",\"epoch\":1}");
        var again = await fixture.Take("branch");
        agent.Result((string)again["id"]!, Json("{\"status\":\"ok\",\"entries\":[{\"id\":\"e1\",\"role\":\"user\",\"text\":\"question\"}]}"));
        await Until(() => agent.Read(0).Rows.Length == 1, "The rows of the second reading");
    }

    [TestMethod]
    public async Task WhatIsLostWhileTheRecordIsReadIsReadAgain()
    {
        using var fixture = new Fixture();
        await fixture.Open();
        var generation = fixture.Agent.State().Generation;
        fixture.Emit("{\"type\":\"lost\",\"epoch\":1}");
        var first = await fixture.Take("branch");
        // What was recorded before the second loss is in doubt as everything is.
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"old\",\"role\":\"user\",\"text\":\"obsolete\"},{\"id\":\"b\",\"role\":\"user\",\"text\":\"wrong\"}]}");
        fixture.Emit("{\"type\":\"lost\",\"epoch\":1}");
        fixture.Agent.Result((string)first["id"]!, Json("{\"status\":\"ok\",\"entries\":[{\"id\":\"a\",\"role\":\"user\",\"text\":\"before the second loss\"}]}"));
        var second = await fixture.Take("branch");
        Assert.IsFalse(fixture.Agent.State().Consistent);
        Assert.AreEqual("loading", (await fixture.Agent.SendAsync(generation, "hello")).Reason);
        fixture.Agent.Result((string)second["id"]!, Json("{\"status\":\"ok\",\"entries\":[{\"id\":\"b\",\"role\":\"user\",\"text\":\"after it\"}]}"));
        await Until(() => fixture.Agent.State().Consistent, "The rows after the second loss");
        Assert.AreEqual("after it", fixture.Agent.Read(0).Rows.Single().Text);
    }

    [TestMethod]
    [DataRow("right")]
    [DataRow("wrong")]
    public async Task ARowThatIsRecordedAgainWhileTheRecordIsReadAgainIsKept(string text)
    {
        using var fixture = new Fixture();
        await fixture.Open();
        static string Recorded(string id, string text) => "{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"" + id + "\",\"role\":\"user\",\"text\":\"" + text + "\"}]}";
        fixture.Emit("{\"type\":\"lost\",\"epoch\":1}");
        var first = await fixture.Take("branch");
        fixture.Emit(Recorded("b", "wrong"), "{\"type\":\"lost\",\"epoch\":1}");
        fixture.Agent.Result((string)first["id"]!, Json("{\"status\":\"ok\",\"entries\":[]}"));
        var second = await fixture.Take("branch");
        fixture.Emit(Recorded("b", text), Recorded("c", "later"));
        fixture.Agent.Result((string)second["id"]!, Json("{\"status\":\"ok\",\"entries\":[]}"));
        await Until(() => fixture.Agent.State().Consistent, "The rows of the second reading");
        CollectionAssert.AreEqual(new[] { text, "later" }, fixture.Agent.Read(0).Rows.Select(static row => row.Text).ToArray());
    }

    [TestMethod]
    [DataRow("a,b,c", "a,fresh b,c")]
    [DataRow("a,c", "a,c,fresh b")]
    [DataRow("a,b,b,c", "a,fresh b,c")]
    public async Task ARowThatIsKeptWhileTheRecordIsReadAgainStandsWhereTheRecordHasIt(string loaded, string shown)
    {
        using var fixture = new Fixture();
        await fixture.Open();
        static string Entry(string id, string text) => "{\"id\":\"" + id + "\",\"role\":\"user\",\"text\":\"" + text + "\"}";
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[" + Entry("b", "stale b") + "]}", "{\"type\":\"lost\",\"epoch\":1}");
        var reading = await fixture.Take("branch");
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[" + Entry("b", "fresh b") + "]}");
        fixture.Agent.Result((string)reading["id"]!, Json("{\"status\":\"ok\",\"entries\":[" + string.Join(',', loaded.Split(',').Select(static id => Entry(id, id))) + "]}"));
        await Until(() => fixture.Agent.State().Consistent, "The rows that were read again");
        Assert.AreEqual(shown, string.Join(',', fixture.Agent.Read(0).Rows.Select(static row => row.Text)));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Recorded while the record is read")]
    [DataRow(false, DisplayName = "Only in the record")]
    public async Task AnEntryThatIsStillShownByItsOwnRowHasOneRow(bool recorded)
    {
        using var fixture = new Fixture();
        await fixture.Open();
        const string message = "{\"id\":\"b\",\"role\":\"assistant\",\"live\":1,\"text\":\"whole\"}";
        const string result = "{\"id\":\"t\",\"role\":\"toolResult\",\"toolCallId\":\"c1\",\"toolName\":\"right\",\"text\":\"done\"}";
        // What is held of both is stale, and both are shown again as they are written.
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"b\",\"role\":\"assistant\",\"text\":\"stale\"},{\"id\":\"t\",\"role\":\"toolResult\",\"toolCallId\":\"c1\",\"toolName\":\"wrong\",\"text\":\"stale\"}]}",
            "{\"type\":\"lost\",\"epoch\":1}");
        var reading = await fixture.Take("branch");
        fixture.Emit("{\"type\":\"message_start\",\"epoch\":1,\"live\":1,\"role\":\"assistant\",\"text\":\"who\"}", "{\"type\":\"tool_start\",\"epoch\":1,\"toolCallId\":\"c1\",\"name\":\"wrong\",\"args\":\"ls\"}");
        var seen = fixture.Agent.Read(0).State.Revision;
        if (recorded)
        {
            fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[" + message + "," + result + "]}");
            var (state, now) = fixture.Agent.Read(seen);
            Assert.IsTrue(seen < state.Reset, "a row that leaves is told with the rows as a whole");
            CollectionAssert.AreEqual(new[] { "whole", "done" }, now.Select(static row => row.Text).ToArray());
        }
        fixture.Agent.Result((string)reading["id"]!, Json("{\"status\":\"ok\",\"entries\":[" + message + "," + result + ",{\"id\":\"z\",\"role\":\"user\",\"text\":\"last\"}]}"));
        await Until(() => fixture.Agent.State().Consistent, "The rows that were read again");
        var rows = fixture.Agent.Read(0).Rows;
        CollectionAssert.AreEqual(new[] { "whole", "done", "last" }, rows.Select(static row => row.Text).ToArray());
        Assert.AreEqual(("right", false), (rows[1].ToolName, rows[1].Running));
        Assert.IsFalse(rows.Any(static row => row.Provisional));
    }

    [TestMethod]
    public async Task WhatIsGivenLateSaysWhenItWasGiven()
    {
        var clock = new SpeechTestClock();
        using var fixture = new Fixture(clock);
        await fixture.Open();
        var started = (long)clock.GetElapsedTime(0).TotalMilliseconds;
        var sending = fixture.Agent.SendAsync(fixture.Agent.State().Generation, "hello");
        clock.Advance(TimeSpan.FromSeconds(2));
        var given = await fixture.Take("send");
        Assert.AreEqual(started, (long)given["given"]!);
        fixture.Agent.Result((string)given["id"]!, Json("{\"status\":\"delivered\"}"));
        Assert.AreEqual("delivered", (await sending.WithinAsync(Patience)).Status);
    }

    [TestMethod]
    public async Task WhatTheAgentDoesNotTakeInTimeIsNeverGivenToItAndDoesNotPileUp()
    {
        var clock = new SpeechTestClock();
        using var fixture = new Fixture(clock);
        await fixture.Open();
        var generation = fixture.Agent.State().Generation;
        for (var round = 0; round < 3; round++)
        {
            // The agent asks for nothing meanwhile.
            var sends = Enumerable.Range(0, TerminalAgent.MaximumPendingCommands).Select(number => fixture.Agent.SendAsync(generation, "late " + number)).ToArray();
            Assert.AreEqual("refused", (await fixture.Agent.SendAsync(generation, "one too many")).Status);
            clock.Advance(TerminalAgent.CommandPatience + TimeSpan.FromSeconds(1));
            foreach (var send in sends) Assert.AreEqual(new AgentSendResult("refused", "not_linked"), await send.WithinAsync(Patience));
            fixture.Agent.Seen();
        }
        var last = fixture.Agent.SendAsync(generation, "in time");
        var given = await fixture.Agent.PollAsync(CancellationToken.None).WithinAsync(Patience);
        Assert.AreEqual("in time", (string?)given.Single()!["text"]);
        fixture.Agent.Result((string)given[0]!["id"]!, Json("{\"status\":\"delivered\"}"));
        Assert.AreEqual("delivered", (await last.WithinAsync(Patience)).Status);
    }

    [TestMethod]
    public async Task AnAnswerOfAChoiceIsShownWithWhatItMeansOrTheChoiceIsNotOffered()
    {
        using var fixture = new Fixture();
        await fixture.Open();
        void Ask(string description, string label = "Red") => fixture.Emit("{\"type\":\"state\",\"epoch\":1,\"asking\":true,\"question\":{\"id\":\"q\",\"kind\":\"choice\",\"text\":\"Which?\",\"options\":[{\"id\":\"o0\",\"label\":\"" + label + "\",\"description\":\"" + description + "\"}]}}");
        Ask("warm");
        Assert.AreEqual(new AgentOption("o0", "Red", "warm"), fixture.Agent.State().Question!.Options.Single());
        // A letter that draws nothing makes an answer look like another one.
        foreach (var (description, label) in new[] { ("warm", "R\\u200Bed"), ("wa\\u202Erm", "Red"), ("warm", "Red\\u3164"), ("warm", "R\\uFE0Fed"), ("warm", "Red\\uDB40\\uDD00") })
        {
            Ask(description, label);
            Assert.IsNull(fixture.Agent.State().Question, label);
        }
        // What only colors a symbol is seen; after a digit it is only inside a key.
        foreach (var (label, offered) in new[] { ("\u2764\uFE0F Red", true), ("1\uFE0F\u20E3", true), ("#\uFE0F\u20E3", true), ("\u2194\uFE0F", true), ("\u2139\uFE0F", true), ("1\uFE0F", false), ("+\uFE0F", false), ("\uFE0F1", false), ("\u2764\uFE0F\uFE0F", false), ("Red\uFFFE", false) })
        {
            Ask("warm", label);
            Assert.AreEqual(offered, fixture.Agent.State().Question is not null, label);
        }
        // Two answers that read the same are not two answers.
        foreach (var (one, other, offered) in new[] { ("Caf\u00e9", "Cafe\u0301", false), ("Red", "R ed", false), ("Red", "Rad", true), ("1\uFE0F\u20E3", "2\uFE0F\u20E3", true), ("1\uFE0F\u20E3", "1\u20E3", false), ("\u2194\uFE0F", "\u2194", false) })
        {
            fixture.Emit("{\"type\":\"state\",\"epoch\":1,\"asking\":true,\"question\":{\"id\":\"q\",\"kind\":\"choice\",\"text\":\"Which?\",\"options\":[{\"id\":\"o0\",\"label\":\"" + one + "\",\"description\":\"\"},{\"id\":\"o1\",\"label\":\"" + other + "\",\"description\":\"\"}]}}");
            Assert.AreEqual(offered, fixture.Agent.State().Question is not null, one + " " + other);
        }
        Ask(new string('x', TerminalAgent.MaximumOptionText + 1));
        Assert.IsTrue(fixture.Agent.State() is { State: "asking", Question: null });
    }

    [TestMethod]
    public async Task AMessageRecordedAfterWhatItLedToWasShownGoesBeforeIt()
    {
        using var fixture = new Fixture();
        await fixture.Open();
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e1\",\"role\":\"assistant\",\"text\":\"Before\"}]}");
        // An agent that records the message of the user later than it shows the tool the message started.
        fixture.Emit("{\"type\":\"tool_start\",\"epoch\":1,\"toolCallId\":\"c1\",\"name\":\"bash\",\"args\":\"ls\"}",
            "{\"type\":\"message_start\",\"epoch\":1,\"live\":7,\"role\":\"assistant\",\"text\":\"Run\"}");
        var seen = fixture.Agent.Read(0).State.Revision;
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e2\",\"role\":\"user\",\"text\":\"List the files\"}]}");
        var (state, rows) = fixture.Agent.Read(seen);
        CollectionAssert.AreEqual(new[] { "Before", "List the files", "ls", "Run" }, rows.Select(static row => row.Text).ToArray());
        Assert.IsTrue(seen < state.Reset, "the page is given the rows as a whole: it adds rows at the end");

        // A tool that no longer runs and was never recorded holds nothing back.
        fixture.Emit("{\"type\":\"message_discard\",\"epoch\":1,\"live\":7}", "{\"type\":\"tool_end\",\"epoch\":1,\"toolCallId\":\"c1\",\"text\":\"ls\"}",
            "{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e3\",\"role\":\"user\",\"text\":\"Next\"}]}");
        Assert.AreEqual("Next", fixture.Agent.Read(0).Rows[^1].Text);
    }

    [TestMethod]
    public async Task AToolResultTakesTheRowOfItsCall()
    {
        using var fixture = new Fixture();
        await fixture.Open();
        fixture.Emit("{\"type\":\"tool_start\",\"epoch\":1,\"toolCallId\":\"c1\",\"name\":\"bash\",\"args\":\"ls\"}");
        var running = fixture.Agent.Read(0).Rows.Single();
        Assert.IsTrue(running.Running);
        Assert.AreEqual("bash", running.ToolName);

        fixture.Emit("{\"type\":\"tool_end\",\"epoch\":1,\"toolCallId\":\"c1\",\"text\":\"a.txt\"}",
            "{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"e9\",\"role\":\"toolResult\",\"toolCallId\":\"c1\",\"toolName\":\"bash\",\"text\":\"a.txt\"}]}");
        var result = fixture.Agent.Read(0).Rows.Single();
        Assert.AreEqual(running.Key, result.Key);
        Assert.IsFalse(result.Running);
        Assert.IsFalse(result.Provisional);
        Assert.AreEqual("a.txt", result.Text);
    }

    [TestMethod]
    public async Task EventsSentAgainAreNotAppliedAgain()
    {
        using var fixture = new Fixture();
        await fixture.Open();
        Assert.AreEqual(2, fixture.EmitAt(2, "{\"type\":\"message_update\",\"epoch\":1,\"live\":1,\"role\":\"assistant\",\"text\":\"one\"}"));
        var revision = fixture.Agent.State().Revision;

        // The same request arrives twice, as after an answer that was lost.
        Assert.AreEqual(2, fixture.EmitAt(2, "{\"type\":\"message_update\",\"epoch\":1,\"live\":1,\"role\":\"assistant\",\"text\":\"one changed\"}"));
        Assert.AreEqual(2, fixture.EmitAt(1, "{\"type\":\"open\",\"epoch\":5}"));

        Assert.AreEqual(revision, fixture.Agent.State().Revision);
        Assert.AreEqual("one", fixture.Agent.Read(0).Rows.Single().Text);
    }

    [TestMethod]
    public async Task MissingEventsMakeTheHostReadTheRecordAgain()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open();
        var generation = agent.State().Generation;

        // Event 2 never arrives.
        fixture.EmitAt(3, "{\"type\":\"state\",\"epoch\":1,\"busy\":false}");
        Assert.IsFalse(agent.State().Consistent);
        Assert.AreEqual(new AgentSendResult("refused", "loading"), await agent.SendAsync(generation, "hello"), "Nothing is sent to rows that may be wrong.");

        var branch = await fixture.Take("branch");
        agent.Result((string)branch["id"]!, Json("{\"status\":\"ok\",\"entries\":[{\"id\":\"e1\",\"role\":\"user\",\"text\":\"what was missed\"}]}"));
        await Until(() => agent.State().Consistent, "The rows read again");
        Assert.AreEqual("what was missed", agent.Read(0).Rows.Single().Text);
        Assert.AreEqual(generation, agent.State().Generation, "It is the same conversation.");
    }

    [TestMethod]
    public async Task AMessageGoesToTheConversationItWasWrittenFor()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        Assert.AreEqual(new AgentSendResult("refused", "not_linked"), await agent.SendAsync(1, "hello"));
        await fixture.Open();
        var generation = agent.State().Generation;

        var sending = agent.SendAsync(generation, "hello");
        var command = await fixture.Take("send");
        Assert.AreEqual("hello", (string?)command["text"]);
        Assert.AreEqual(1, (long)command["epoch"]!);
        agent.Result((string)command["id"]!, Json("{\"status\":\"queued\"}"));
        Assert.AreEqual(new AgentSendResult("queued"), await sending);
        // An answer that arrives twice is the answer of nothing.
        agent.Result((string)command["id"]!, Json("{\"status\":\"delivered\"}"));

        // A command of the interface of the agent is left in its editor: the page is told so.
        sending = agent.SendAsync(generation, "/settings");
        command = await fixture.Take("send");
        agent.Result((string)command["id"]!, Json("{\"status\":\"console\"}"));
        Assert.AreEqual("console", (await sending).Status);

        // An answer the host does not understand is not a delivery.
        sending = agent.SendAsync(generation, "again");
        command = await fixture.Take("send");
        agent.Result((string)command["id"]!, Json("{\"status\":\"whatever\"}"));
        Assert.AreEqual("uncertain", (await sending).Status);

        Assert.AreEqual(new AgentSendResult("refused", "stale"), await agent.SendAsync(generation - 1, "old draft"));
    }

    [TestMethod]
    public async Task AConversationThatChangesRefusesWhatWasWrittenForTheOneBefore()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open(entries: "{\"id\":\"e1\",\"role\":\"user\",\"text\":\"first conversation\"}");
        var first = agent.State().Generation;
        fixture.Emit("{\"type\":\"message_update\",\"epoch\":1,\"live\":3,\"role\":\"assistant\",\"text\":\"half an ans\"}");

        // A message is on its way when the agent says it leaves the conversation.
        var sending = agent.SendAsync(first, "for the first conversation");
        fixture.Emit("{\"type\":\"closing\",\"epoch\":1}");
        Assert.AreEqual(new AgentSendResult("refused", "stale"), await sending);
        Assert.AreEqual("changing", agent.State().State);
        Assert.IsTrue(agent.State().Generation > first);
        Assert.IsFalse(agent.Read(0).Rows.Any(static row => row.Provisional), "Nothing is still being written in a conversation that was left.");
        Assert.AreEqual("refused", (await agent.SendAsync(agent.State().Generation, "between two conversations")).Status);

        await fixture.Open(epoch: 2);
        var second = agent.State().Generation;
        Assert.IsTrue(second > first);
        Assert.AreEqual(0, agent.Read(0).Rows.Length, "The rows of the conversation before are gone.");
        Assert.AreEqual("s2", agent.State().SessionId);
        Assert.AreEqual(new AgentSendResult("refused", "stale"), await agent.SendAsync(first, "for the first conversation"));

        // What the agent still says of the conversation it left changes nothing.
        fixture.Emit("{\"type\":\"message_update\",\"epoch\":1,\"live\":3,\"role\":\"assistant\",\"text\":\"half an answer\"}");
        Assert.AreEqual(0, agent.Read(0).Rows.Length);

        var sent = agent.SendAsync(second, "for the second conversation");
        var command = await fixture.Take("send");
        Assert.AreEqual(2, (long)command["epoch"]!);
        agent.Result((string)command["id"]!, Json("{\"status\":\"delivered\"}"));
        Assert.AreEqual("delivered", (await sent).Status);
    }

    [TestMethod]
    public async Task AConversationOpenedWhileTheOneBeforeWasBeingReadIsRead()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        Assert.IsNotNull(agent.Hello(Token, fixture.Program.ProcessId));
        // The first conversation opens; before the agent gave its rows, it leaves it and opens another, and the host
        // hears of both in one request.
        fixture.Emit("{\"type\":\"open\",\"epoch\":1}");
        fixture.Emit("{\"type\":\"closing\",\"epoch\":1}", "{\"type\":\"open\",\"epoch\":2,\"sessionId\":\"second\"}");

        JsonObject branch;
        do branch = await fixture.Take("branch");
        while ((long)branch["epoch"]! != 2);
        agent.Result((string)branch["id"]!, Json("{\"status\":\"ok\",\"entries\":[{\"id\":\"e1\",\"role\":\"user\",\"text\":\"of the second\"}]}"));
        await Until(() => agent.State().Consistent, "The rows of the second conversation");
        Assert.AreEqual("of the second", agent.Read(0).Rows.Single().Text);
    }

    [TestMethod]
    public async Task TheRowsAreAskedAgainWhenTheAgentDoesNotGiveThem()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        Assert.IsNotNull(agent.Hello(Token, fixture.Program.ProcessId));
        fixture.Emit("{\"type\":\"open\",\"epoch\":1}");
        var branch = await fixture.Take("branch");
        agent.Result((string)branch["id"]!, Json("{\"status\":\"failed\"}"));

        branch = await fixture.Take("branch");
        // More rows than were asked for, and one longer than the host keeps.
        var entries = string.Join(",", Enumerable.Range(0, TerminalAgent.MaximumLoadedRows + 40).Select(static index => "{\"id\":\"e" + index + "\",\"role\":\"user\",\"text\":\"" + (index == 0 ? new string('x', TerminalAgent.MaximumRowText + 10) : "row") + "\"}"));
        agent.Result((string)branch["id"]!, Json("{\"status\":\"ok\",\"entries\":[" + entries + "]}"));
        await Until(() => agent.State().Consistent, "The rows");
        var rows = agent.Read(0).Rows;
        Assert.AreEqual(TerminalAgent.MaximumLoadedRows, rows.Length, "The host keeps what it asked for, whatever the agent sends.");
        Assert.AreEqual(TerminalAgent.MaximumRowText, rows[0].Text.Length);
        Assert.IsTrue(rows[0].Truncated);
    }

    [TestMethod]
    public async Task AMessageTheAgentTookBeforeItLeftTheConversationIsNotSaidRefused()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open();
        var sending = agent.SendAsync(agent.State().Generation, "taken, then the conversation changed");
        await fixture.Take("send");

        // The agent has the message and may have delivered it. Saying "not sent" would have the user send it twice.
        fixture.Emit("{\"type\":\"closing\",\"epoch\":1}");
        Assert.AreEqual(new AgentSendResult("uncertain", "no_answer"), await sending);
    }

    [TestMethod]
    public async Task WhatIsSaidOfAConversationTheHostWasNotToldOfRetiresTheOneItHolds()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open(entries: "{\"id\":\"e1\",\"role\":\"user\",\"text\":\"old\"}");
        var generation = agent.State().Generation;

        // The opening of conversation 2 was lost on the way.
        fixture.Emit("{\"type\":\"state\",\"epoch\":2,\"busy\":true}");
        Assert.AreEqual("changing", agent.State().State);
        Assert.IsFalse(agent.State().Consistent);
        Assert.AreEqual(new AgentSendResult("refused", "stale"), await agent.SendAsync(generation, "for the old conversation"));
    }

    [TestMethod]
    public async Task NothingIsSentBehindAQuestionOfTheAgentOrToAnotherProcess()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open();
        var generation = agent.State().Generation;

        fixture.Emit("{\"type\":\"state\",\"epoch\":1,\"asking\":true}");
        Assert.AreEqual("asking", agent.State().State);
        Assert.AreEqual(new AgentSendResult("refused", "asking"), await agent.SendAsync(generation, "hello"));
        Assert.AreEqual(AgentCapabilities.TemporarilyUnavailable, agent.Capabilities().Single(static capability => capability.Id == AgentCapabilities.Submit).State);
        fixture.Emit("{\"type\":\"state\",\"epoch\":1,\"asking\":false}");
        Assert.AreEqual(AgentCapabilities.Supported, agent.Capabilities().Single(static capability => capability.Id == AgentCapabilities.Submit).State);

        // The number of the process now belongs to a process that started at another time.
        fixture.Started = 2000;
        Assert.AreEqual(new AgentSendResult("refused", "process_changed"), await agent.SendAsync(generation, "hello"));
        fixture.Started = 1000;

        agent.Ended();
        Assert.AreEqual("ended", agent.State().State);
        Assert.AreEqual(new AgentSendResult("refused", "ended"), await agent.SendAsync(generation, "hello"));
        Assert.IsTrue(agent.Capabilities().Where(static capability => capability.Id == AgentCapabilities.Submit).All(static capability => capability.State != AgentCapabilities.Supported));
        Assert.IsNull(await agent.CommandsAsync(agent.State().Generation, ""));
    }

    [TestMethod]
    public async Task RowsThatGoBeforeWhatIsWrittenAreBoundedToo()
    {
        using var fixture = new Fixture();
        await fixture.Open();
        // An answer that is still written stays last: every recorded row goes before it.
        fixture.Emit("{\"type\":\"message_start\",\"epoch\":1,\"live\":1,\"role\":\"assistant\",\"text\":\"writing\"}");
        for (var index = 0; index < TerminalAgent.MaximumRows + 20; index++)
            fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[{\"id\":\"u" + index + "\",\"role\":\"user\",\"text\":\"" + index + "\"}]}");
        var (state, rows) = fixture.Agent.Read(0);
        Assert.AreEqual(TerminalAgent.MaximumRows, rows.Length);
        Assert.AreEqual("writing", rows[^1].Text);
        Assert.AreEqual((TerminalAgent.MaximumRows + 19).ToString(System.Globalization.CultureInfo.InvariantCulture), rows[^2].Text);
        Assert.IsTrue(state.More);
        // All at once, in one request.
        fixture.Emit("{\"type\":\"recorded\",\"epoch\":1,\"entries\":[" + string.Join(',', Enumerable.Range(0, TerminalAgent.MaximumRows + 5).Select(static index => "{\"id\":\"v" + index + "\",\"role\":\"user\",\"text\":\"v\"}")) + ",{\"id\":\"w\",\"role\":\"assistant\",\"live\":1,\"text\":\"written\"}]}");
        rows = fixture.Agent.Read(0).Rows;
        Assert.AreEqual((TerminalAgent.MaximumRows, "written"), (rows.Length, rows[^1].Text));
    }

    [TestMethod]
    public async Task AnAnswerIsUncertainWhenTheAgentTookItAndDidNotSayWhatItDid()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open();
        string Asks(string id, string more = "") => "{\"type\":\"state\",\"epoch\":1,\"asking\":true,\"question\":{\"id\":\"" + id + "\",\"kind\":\"choice\",\"text\":\"Which?\",\"options\":[{\"id\":\"o0\",\"label\":\"Red\"}" + more + "]}}";
        fixture.Emit(Asks("q1"));
        var generation = agent.State().Generation;
        Assert.AreEqual(new AgentOption("o0", "Red", string.Empty), agent.State().Question!.Options.Single());
        Assert.AreEqual(new AgentSendResult("refused", "invalid"), await agent.AnswerAsync(generation, "q1", "Red"));

        var answering = agent.AnswerAsync(generation, "q1", "o0");
        await fixture.Take("answer");
        fixture.Emit("{\"type\":\"closing\",\"epoch\":1}");
        Assert.AreEqual("uncertain", (await answering).Status);

        // A choice that cannot be shown whole is not offered: nothing of it is cut.
        await fixture.Open(2);
        fixture.Emit(Asks("q2", ",{\"id\":\"o1\",\"label\":\"" + new string('x', TerminalAgent.MaximumOptionText + 1) + "\"}").Replace("\"epoch\":1", "\"epoch\":2", StringComparison.Ordinal));
        Assert.IsTrue(agent.State() is { State: "asking", Question: null });
    }

    [TestMethod]
    public async Task TheCommandsAreTheOnesTheAgentLists()
    {
        using var fixture = new Fixture();
        var agent = fixture.Agent;
        await fixture.Open();
        var generation = agent.State().Generation;

        var listing = agent.CommandsAsync(generation, "ze");
        var command = await fixture.Take("commands");
        Assert.AreEqual("ze", (string?)command["query"]);
        agent.Result((string)command["id"]!, Json("{\"status\":\"ok\",\"items\":[{\"value\":\"skill:zebra\",\"label\":\"skill:zebra\",\"description\":\"A skill\"},{\"value\":\"two words\"},{\"value\":\"\"},{\"label\":\"no value\"}]}"));
        var commands = await listing;
        Assert.IsNotNull(commands);
        Assert.AreEqual(new AgentCommand("/skill:zebra", "skill:zebra", "A skill"), commands.Single(), "A name that cannot be typed as one command is not offered.");

        listing = agent.CommandsAsync(generation, "");
        command = await fixture.Take("commands");
        agent.Result((string)command["id"]!, Json("{\"status\":\"unavailable\"}"));
        Assert.IsNull(await listing, "An agent that gives no list has no list: none is made up.");
        Assert.IsNull(await agent.CommandsAsync(generation - 1, ""), "The list of a conversation that was left is not asked for.");

        var revision = agent.State().CommandsRevision;
        fixture.Emit("{\"type\":\"commands_changed\",\"epoch\":1}");
        Assert.IsTrue(agent.State().CommandsRevision > revision);
    }
}
