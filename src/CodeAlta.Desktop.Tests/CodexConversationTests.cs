using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// What the host understands of the messages between the interface of Codex and its app-server, given the
/// messages as Codex 0.180.0 writes them.
/// </summary>
[TestClass]
public sealed class CodexConversationTests
{
    private sealed class Reader
    {
        private readonly CodexConversation _conversation;
        public long Now = 1000;

        public Reader() => _conversation = new CodexConversation("host-", () => Now, () => Now);

        public CodexOutput Interface(string message) => Read(message, (element, output) => _conversation.FromInterface(element, output));

        public CodexOutput Server(string message, bool forwarded = true)
            => Read(message, (element, output) => Assert.AreEqual(forwarded, _conversation.FromServer(element, output), message));

        public CodexOutput Command(string command) => Read(command, (element, output) => _conversation.Begin(element, output));

        private static CodexOutput Read(string json, Action<JsonElement, CodexOutput> read)
        {
            using var document = JsonDocument.Parse(json);
            var output = new CodexOutput();
            read(document.RootElement, output);
            return output;
        }

        /// <summary>The interface starts a thread and the app-server answers.</summary>
        public CodexOutput Start(string thread, string method = "thread/start", int id = 1, bool ephemeral = false, string status = "idle")
        {
            Interface("{\"id\":" + id + ",\"method\":\"" + method + "\",\"params\":{\"threadId\":\"" + thread + "\"}}");
            return Server("{\"id\":" + id + ",\"result\":{\"thread\":{\"id\":\"" + thread + "\",\"ephemeral\":" + (ephemeral ? "true" : "false") + ",\"path\":\"/rollout\",\"status\":{\"type\":\"" + status + "\"}},\"model\":\"gpt\"}}");
        }
    }

    private static string[] Types(CodexOutput output) => [.. output.Events.Select(static item => item["type"]!.GetValue<string>())];

    [TestMethod]
    public void TheConversationIsTheThreadTheInterfaceAskedForNotOneItOpensForItself()
    {
        var reader = new Reader();
        var opened = reader.Start("t1");
        CollectionAssert.AreEqual(new[] { "open" }, Types(opened));
        Assert.AreEqual("t1", opened.Events[0]["sessionId"]!.GetValue<string>());
        Assert.AreEqual(1, opened.Events[0]["epoch"]!.GetValue<long>());
        Assert.AreEqual("gpt", opened.Events[0]["model"]!["id"]!.GetValue<string>());

        // The thread of a title: its turn is not the conversation, whatever comes last.
        Assert.AreEqual(0, reader.Start("aux", id: 2, ephemeral: true).Events.Count);
        Assert.AreEqual(0, reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"aux\",\"turn\":{\"id\":\"ua\"}}}").Events.Count);

        // Another conversation in the same process: the one before is retired first.
        var replaced = reader.Start("t2", id: 3);
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(replaced));
        Assert.AreEqual(1, replaced.Events[0]["epoch"]!.GetValue<long>());
        Assert.AreEqual(2, replaced.Events[1]["epoch"]!.GetValue<long>());
        // The interface then leaves the old thread: nothing changes for the new one.
        reader.Interface("{\"id\":4,\"method\":\"thread/unsubscribe\",\"params\":{\"threadId\":\"t1\"}}");
        Assert.AreEqual(0, reader.Server("{\"id\":4,\"result\":{\"status\":\"unsubscribed\"}}").Events.Count);
        // A thread that is resumed is a conversation as one that is started.
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(reader.Start("t1", "thread/resume", id: 5)));
    }

    [TestMethod]
    public void AnAnswerIsShownWhileItIsWrittenAndRecordedOnceUnderTheSameNumber()
    {
        var reader = new Reader();
        reader.Start("t1");
        CollectionAssert.AreEqual(new[] { "state" }, Types(reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"u1\"}}}")));
        var user = reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"userMessage\",\"id\":\"i1\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"}]}}}");
        Assert.AreEqual("user", user.Events[0]["role"]!.GetValue<string>());
        var live = reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i2\",\"text\":\"\"}}}").Events[0]["live"]!.GetValue<long>();

        reader.Now += 100;
        var first = reader.Server("{\"method\":\"item/agentMessage/delta\",\"params\":{\"threadId\":\"t1\",\"itemId\":\"i2\",\"delta\":\"Hel\"}}");
        Assert.AreEqual("Hel", first.Events.Single()["text"]!.GetValue<string>());
        // What follows at once is kept for the next telling.
        Assert.AreEqual(0, reader.Server("{\"method\":\"item/agentMessage/delta\",\"params\":{\"threadId\":\"t1\",\"itemId\":\"i2\",\"delta\":\"lo\"}}").Events.Count);
        reader.Now += 100;
        Assert.AreEqual("Hello.", reader.Server("{\"method\":\"item/agentMessage/delta\",\"params\":{\"threadId\":\"t1\",\"itemId\":\"i2\",\"delta\":\".\"}}").Events.Single()["text"]!.GetValue<string>());
        // A delta of another thread is not of this conversation.
        Assert.AreEqual(0, reader.Server("{\"method\":\"item/agentMessage/delta\",\"params\":{\"threadId\":\"aux\",\"itemId\":\"i2\",\"delta\":\"x\"}}").Events.Count);

        var recorded = reader.Server("{\"method\":\"item/completed\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i2\",\"text\":\"Hello.\"}}}");
        var entry = recorded.Events.Single()["entries"]![0]!;
        Assert.AreEqual("recorded", recorded.Events[0]["type"]!.GetValue<string>());
        Assert.AreEqual(live, entry["live"]!.GetValue<long>());
        Assert.AreEqual("i2", entry["id"]!.GetValue<string>());
        Assert.AreEqual("assistant", entry["role"]!.GetValue<string>());

        var idle = reader.Server("{\"method\":\"thread/status/changed\",\"params\":{\"threadId\":\"t1\",\"status\":{\"type\":\"idle\"}}}");
        Assert.IsFalse(idle.Events.Single()["busy"]!.GetValue<bool>());
    }

    [TestMethod]
    public void AnAnswerCutShortByAMessageThatJoinsTheTurnIsWithdrawn()
    {
        var reader = new Reader();
        reader.Start("t1");
        reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"u1\"}}}");
        var cut = reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i1\",\"text\":\"\"}}}").Events[0]["live"]!.GetValue<long>();
        // The message that joins the turn is recorded; the answer that was being written never is.
        reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"userMessage\",\"id\":\"i2\",\"content\":[{\"type\":\"text\",\"text\":\"wait\"}]}}}");
        var next = reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i3\",\"text\":\"\"}}}");
        CollectionAssert.AreEqual(new[] { "message_discard", "message_start" }, Types(next));
        Assert.AreEqual(cut, next.Events[0]["live"]!.GetValue<long>());
        // A turn that ends leaves nothing being written.
        var ended = reader.Server("{\"method\":\"turn/completed\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"u1\"}}}");
        CollectionAssert.AreEquivalent(new[] { "message_discard", "message_discard" }, Types(ended));
    }

    [TestMethod]
    public void ACommandOfAToolIsARowThatItsResultCompletes()
    {
        var reader = new Reader();
        reader.Start("t1");
        var begun = reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"commandExecution\",\"id\":\"c1\",\"command\":\"ls\",\"status\":\"inProgress\"}}}");
        Assert.AreEqual("tool_start", begun.Events.Single()["type"]!.GetValue<string>());
        Assert.AreEqual("ls", begun.Events[0]["args"]!.GetValue<string>());
        var ended = reader.Server("{\"method\":\"item/completed\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"commandExecution\",\"id\":\"c1\",\"command\":\"ls\",\"status\":\"completed\",\"exitCode\":2,\"aggregatedOutput\":\"no\"}}}");
        CollectionAssert.AreEqual(new[] { "tool_end", "recorded" }, Types(ended));
        Assert.IsTrue(ended.Events[0]["isError"]!.GetValue<bool>(), "A command that exits with an error failed.");
        Assert.AreEqual("c1", ended.Events[1]["entries"]![0]!["toolCallId"]!.GetValue<string>());
        // What is not shown (the reasoning of the model) is no row.
        Assert.AreEqual(0, reader.Server("{\"method\":\"item/completed\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"reasoning\",\"id\":\"r1\"}}}").Events.Count);
    }

    [TestMethod]
    public void AMessageStartsATurnOrJoinsTheOneThatRunsAndItsAnswerIsNotForTheInterface()
    {
        var reader = new Reader();
        reader.Start("t1");
        var idle = reader.Command("{\"id\":\"k1\",\"type\":\"send\",\"epoch\":1,\"text\":\"hello\"}");
        var request = idle.Requests.Single();
        Assert.AreEqual("turn/start", request["method"]!.GetValue<string>());
        Assert.AreEqual("t1", request["params"]!["threadId"]!.GetValue<string>());
        Assert.AreEqual("hello", request["params"]!["input"]![0]!["text"]!.GetValue<string>());
        Assert.AreEqual(0, idle.Results.Count, "Nothing is said before the app-server answered.");
        var answered = reader.Server("{\"id\":" + request["id"]!.ToJsonString() + ",\"result\":{\"turn\":{\"id\":\"u1\"}}}", forwarded: false);
        Assert.AreEqual(("k1", "delivered"), (answered.Results.Single().Command, answered.Results[0].Result["status"]!.GetValue<string>()));

        reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"u1\"}}}");
        var busy = reader.Command("{\"id\":\"k2\",\"type\":\"send\",\"epoch\":1,\"text\":\"and this\"}").Requests.Single();
        Assert.AreEqual("turn/steer", busy["method"]!.GetValue<string>());
        Assert.AreEqual("u1", busy["params"]!["expectedTurnId"]!.GetValue<string>());
        var joined = reader.Server("{\"id\":" + busy["id"]!.ToJsonString() + ",\"result\":{\"turnId\":\"u1\"}}", forwarded: false);
        Assert.AreEqual("delivered", joined.Results.Single().Result["status"]!.GetValue<string>());
    }

    [TestMethod]
    public void AMessageIsSentOnceWhateverTheAppServerAnswers()
    {
        var reader = new Reader();
        reader.Start("t1");
        reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"u1\"}}}");
        CodexOutput Answer(string command, string answer)
        {
            var request = reader.Command("{\"id\":\"" + command + "\",\"type\":\"send\",\"epoch\":1,\"text\":\"join\"}").Requests.Single();
            return reader.Server("{\"id\":" + request["id"]!.ToJsonString() + "," + answer + "}", forwarded: false);
        }

        // The turn ended before the message joined it: the app-server did not take it, and it is not sent to another turn.
        reader.Server("{\"method\":\"turn/completed\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"u0\"}}}");
        var rejected = Answer("k1", "\"error\":{\"code\":-32600,\"message\":\"no active turn\"}");
        Assert.AreEqual(0, rejected.Requests.Count, "Nothing is sent again.");
        Assert.AreEqual("failed", rejected.Results.Single().Result["status"]!.GetValue<string>());
        // An error that does not say the message was refused, or an answer that names no turn: nobody knows.
        Assert.AreEqual("uncertain", Answer("k2", "\"error\":{\"code\":-32603,\"message\":\"internal\"}").Results.Single().Result["status"]!.GetValue<string>());
        Assert.AreEqual("uncertain", Answer("k3", "\"result\":{}").Results.Single().Result["status"]!.GetValue<string>());
        var nothing = Answer("k4", "\"other\":1");
        Assert.AreEqual("uncertain", nothing.Results.Single().Result["status"]!.GetValue<string>(), "An answer with neither a result nor an error is not a delivery.");

        // An answer that comes after the host stopped waiting changes nothing and sends nothing.
        var slow = reader.Command("{\"id\":\"k5\",\"type\":\"send\",\"epoch\":1,\"text\":\"slow\"}").Requests.Single();
        reader.Now += CodexConversation.OwnPatience + 1;
        var late = reader.Server("{\"id\":" + slow["id"]!.ToJsonString() + ",\"error\":{\"code\":-32600,\"message\":\"no active turn\"}}", forwarded: false);
        Assert.AreEqual((0, 0, 0), (late.Requests.Count, late.Results.Count, late.Events.Count));
        var inTime = reader.Command("{\"id\":\"k6\",\"type\":\"send\",\"epoch\":1,\"text\":\"slow\"}").Requests.Single();
        reader.Now += CodexConversation.OwnPatience - 1;
        Assert.AreEqual(1, reader.Server("{\"id\":" + inTime["id"]!.ToJsonString() + ",\"result\":{\"turnId\":\"u1\"}}", forwarded: false).Results.Count);
    }

    [TestMethod]
    public void NothingIsSentWhileTheInterfaceAsksForAnotherThread()
    {
        static string Reason(CodexOutput output) => output.Results.Single().Result["reason"]!.GetValue<string>();
        const string resume = "\"method\":\"thread/resume\",\"params\":{\"threadId\":";
        var reader = new Reader();
        reader.Start("t1");
        CodexOutput Send() => reader.Command("{\"id\":\"k\",\"type\":\"send\",\"epoch\":1,\"text\":\"hello\"}");
        reader.Interface("{\"id\":2," + resume + "\"t2\"}}");
        var held = Send();
        Assert.AreEqual((0, "changing"), (held.Requests.Count, Reason(held)));
        // It could not be resumed: the thread before is still the one that is shown.
        Assert.AreEqual(0, reader.Server("{\"id\":2,\"error\":{\"code\":-32600,\"message\":\"no such thread\"}}").Events.Count);
        Assert.AreEqual(1, Send().Requests.Count);
        // It leaves the thread that is shown, and one that is not.
        reader.Interface("{\"id\":3,\"method\":\"thread/unsubscribe\",\"params\":{\"threadId\":\"t9\"}}");
        Assert.AreEqual(1, Send().Requests.Count);
        reader.Interface("{\"id\":4,\"method\":\"thread/unsubscribe\",\"params\":{\"threadId\":\"t1\"}}");
        Assert.AreEqual("changing", Reason(Send()));
        reader.Server("{\"id\":4,\"error\":{\"code\":-32600,\"message\":\"no\"}}");
        // A thread the interface opens for itself changes nothing, once it is known to be one.
        reader.Interface("{\"id\":5,\"method\":\"thread/start\",\"params\":{\"ephemeral\":true}}");
        Assert.AreEqual(1, Send().Requests.Count);
        reader.Start("aux", id: 6, ephemeral: true);
        Assert.AreEqual(1, Send().Requests.Count);

        // Two answers in the other order than they were asked for: which thread is shown is not known.
        reader.Interface("{\"id\":7," + resume + "\"t2\"}}");
        reader.Interface("{\"id\":8," + resume + "\"t3\"}}");
        Assert.AreEqual("t3", reader.Server("{\"id\":8,\"result\":{\"thread\":{\"id\":\"t3\"}}}").Events.Last()["sessionId"]!.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "closing" }, Types(reader.Server("{\"id\":7,\"result\":{\"thread\":{\"id\":\"t2\"}}}")));
        Assert.AreEqual("stale", Reason(reader.Command("{\"id\":\"k\",\"type\":\"send\",\"epoch\":2,\"text\":\"hello\"}")));
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Start("t2", "thread/resume", id: 9)));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{\"thread\":1}")]
    public void AnAnswerThatDoesNotSayWhichThreadIsShownOnlyEndsChat(string result)
    {
        var reader = new Reader();
        reader.Start("t1");
        reader.Interface("{\"id\":2,\"method\":\"thread/resume\",\"params\":{\"threadId\":\"t2\"}}");
        CollectionAssert.AreEqual(new[] { "closing" }, Types(reader.Server("{\"id\":2,\"result\":" + result + "}")));
        Assert.AreEqual("unavailable", reader.Command("{\"id\":\"k\",\"type\":\"send\",\"epoch\":1,\"text\":\"hello\"}").Results.Single().Result["reason"]!.GetValue<string>());
        // Console goes on: what it asks and what it is answered are passed on.
        reader.Interface("{\"id\":3,\"method\":\"thread/list\",\"params\":{}}");
        reader.Server("{\"id\":3,\"result\":{}}");
        reader.Server("{\"method\":\"turn/started\",\"params\":7}");
    }

    [TestMethod]
    public void AThreadThatIsReadAgainHasItsRecordAndNothingOfTheTurnBefore()
    {
        var reader = new Reader();
        reader.Start("t1");
        reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"old\"}}}");
        var live = reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i1\",\"text\":\"half\"}}}").Events[0]["live"]!.GetValue<long>();
        reader.Interface("{\"id\":2,\"method\":\"thread/resume\",\"params\":{\"threadId\":\"t1\",\"excludeTurns\":true}}");
        var again = reader.Server("{\"id\":2,\"result\":{\"thread\":{\"id\":\"t1\",\"status\":{\"type\":\"active\"}}}}");
        Assert.AreEqual(live, again.Events.Single(static item => item["type"]!.GetValue<string>() == "message_discard")["live"]!.GetValue<long>());
        // Which turn runs is not said: nothing joins it until something says so.
        CodexOutput Send() => reader.Command("{\"id\":\"k\",\"type\":\"send\",\"epoch\":1,\"text\":\"hello\"}");
        Assert.AreEqual("working", Send().Results.Single().Result["reason"]!.GetValue<string>());
        reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"turnId\":\"new\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i2\",\"text\":\"\"}}}");
        Assert.AreEqual("new", Send().Requests.Single()["params"]!["expectedTurnId"]!.GetValue<string>());

        // One that was started without a record has one once it is resumed.
        var started = new Reader();
        started.Start("t1");
        started.Start("t1", "thread/resume", id: 2);
        Assert.AreEqual("thread/turns/list", started.Command("{\"id\":\"b\",\"type\":\"branch\",\"epoch\":1,\"count\":10}").Requests.Single()["method"]!.GetValue<string>());
    }

    [TestMethod]
    public void HistoryThatIsRewrittenIsAnotherConversationInTheSameThread()
    {
        var reader = new Reader();
        reader.Start("t1", "thread/resume");
        var waiting = reader.Command("{\"id\":\"k1\",\"type\":\"send\",\"epoch\":1,\"text\":\"about the last answer\"}");
        Assert.AreEqual(1, waiting.Requests.Count);

        var reverted = reader.Server("{\"method\":\"thread/reverted\",\"params\":{\"threadId\":\"t1\"}}");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(reverted));
        Assert.AreEqual(2, reverted.Events[1]["epoch"]!.GetValue<long>());
        Assert.AreEqual("t1", reverted.Events[1]["sessionId"]!.GetValue<string>());
        Assert.AreEqual("k1", reverted.Results.Single().Command, "What waited for the history before is answered.");
        // What was written for the history before is not sent to the one after.
        Assert.AreEqual("stale", reader.Command("{\"id\":\"k2\",\"type\":\"send\",\"epoch\":1,\"text\":\"old\"}").Results.Single().Result["reason"]!.GetValue<string>());
        Assert.AreEqual("thread/turns/list", reader.Command("{\"id\":\"k3\",\"type\":\"branch\",\"epoch\":2,\"count\":60}").Requests.Single()["method"]!.GetValue<string>());
        // Codex 0.180.0 says a compaction as an item of the turn that made it; the turn goes on being the one that runs.
        reader.Server("{\"method\":\"turn/started\",\"params\":{\"threadId\":\"t1\",\"turn\":{\"id\":\"uc\"}}}");
        var compacted = reader.Server("{\"method\":\"item/completed\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"contextCompaction\",\"id\":\"c1\"}}}");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(compacted));
        Assert.AreEqual(3, compacted.Events[1]["epoch"]!.GetValue<long>());
        Assert.IsTrue(compacted.Events[1]["busy"]!.GetValue<bool>());
        Assert.AreEqual("uc", reader.Command("{\"id\":\"k4\",\"type\":\"send\",\"epoch\":3,\"text\":\"join\"}").Requests.Single()["params"]!["expectedTurnId"]!.GetValue<string>());
        // A thread that is compacted is rewritten too; a rewriting of another thread is not of this conversation.
        Assert.AreEqual(0, reader.Server("{\"method\":\"thread/compacted\",\"params\":{\"threadId\":\"other\"}}").Events.Count);
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(reader.Server("{\"method\":\"thread/compacted\",\"params\":{\"threadId\":\"t1\"}}")));
    }

    [TestMethod]
    public void ARequestIsKnownByItsIdentifierHoweverItIsWritten()
    {
        var reader = new Reader();
        reader.Start("t1");
        // The app-server writes the same text its own way.
        reader.Interface("{\"id\":\"r\\u00e9view\",\"method\":\"thread/resume\",\"params\":{\"threadId\":\"t2\"}}");
        var opened = reader.Server("{\"id\":\"r\u00e9view\",\"result\":{\"thread\":{\"id\":\"t2\",\"ephemeral\":false,\"status\":{\"type\":\"idle\"}}}}");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(opened));
        // A number and the text of its digits are two requests.
        reader.Interface("{\"id\":5,\"method\":\"thread/resume\",\"params\":{\"threadId\":\"t3\"}}");
        Assert.AreEqual(0, reader.Server("{\"id\":\"5\",\"result\":{\"thread\":{\"id\":\"t3\",\"ephemeral\":false}}}").Events.Count);
        Assert.AreEqual(2, reader.Server("{\"id\":5,\"result\":{\"thread\":{\"id\":\"t3\",\"ephemeral\":false}}}").Events.Count);
        // A question is resolved by the identifier it was asked with.
        Assert.IsTrue(reader.Server("{\"id\":40,\"method\":\"item/commandExecution/requestApproval\",\"params\":{\"threadId\":\"t3\"}}").Events.Single()["asking"]!.GetValue<bool>());
        Assert.AreEqual(0, reader.Server("{\"method\":\"serverRequest/resolved\",\"params\":{\"threadId\":\"t3\",\"requestId\":\"40\"}}").Events.Count);
        Assert.IsFalse(reader.Server("{\"method\":\"serverRequest/resolved\",\"params\":{\"threadId\":\"t3\",\"requestId\":40}}").Events.Single()["asking"]!.GetValue<bool>());
    }

    [TestMethod]
    public void TheThreadThatIsShownIsToldAgainAsTheAppServerSaysItIsNow()
    {
        var reader = new Reader();
        reader.Start("t1");
        // The interface reads the thread it shows again, and the app-server says it waits for an approval.
        reader.Interface("{\"id\":2,\"method\":\"thread/resume\",\"params\":{\"threadId\":\"t1\"}}");
        var again = reader.Server("{\"id\":2,\"result\":{\"thread\":{\"id\":\"t1\",\"ephemeral\":false,\"status\":{\"type\":\"active\",\"activeFlags\":[\"waitingOnApproval\"]}},\"model\":\"other\"}}");
        CollectionAssert.AreEqual(new[] { "state", "model", "lost" }, Types(again), "The same conversation: its state, then its rows read again.");
        Assert.IsTrue(again.Events[0]["asking"]!.GetValue<bool>());
        Assert.AreEqual("other", again.Events[1]["model"]!["id"]!.GetValue<string>());
        Assert.AreEqual(1, again.Events[2]["epoch"]!.GetValue<long>());
        Assert.AreEqual("asking", reader.Command("{\"id\":\"k1\",\"type\":\"send\",\"epoch\":1,\"text\":\"go\"}").Results.Single().Result["reason"]!.GetValue<string>());

        // The model chosen in Console is the model of the conversation.
        var chosen = reader.Server("{\"method\":\"thread/settings/updated\",\"params\":{\"threadId\":\"t1\",\"threadSettings\":{\"model\":\"third\"}}}");
        Assert.AreEqual("third", chosen.Events.Single()["model"]!["id"]!.GetValue<string>());
        // A thread that failed takes no message.
        reader.Server("{\"method\":\"thread/status/changed\",\"params\":{\"threadId\":\"t1\",\"status\":{\"type\":\"systemError\"}}}");
        Assert.AreEqual("unavailable", reader.Command("{\"id\":\"k2\",\"type\":\"send\",\"epoch\":1,\"text\":\"go\"}").Results.Single().Result["reason"]!.GetValue<string>());
    }

    [TestMethod]
    public void AConversationThatCanNoLongerBeFollowedTakesNothingMore()
    {
        static string Reason(CodexOutput output) => output.Results.Single().Result["reason"]!.GetValue<string>();
        // More questions than are kept: one that is forgotten would let a message be sent behind it.
        var reader = new Reader();
        reader.Start("t1");
        for (var number = 0; number < CodexConversation.MaximumRemembered; number++)
            reader.Server("{\"id\":" + (100 + number) + ",\"method\":\"item/commandExecution/requestApproval\",\"params\":{\"threadId\":\"t1\"}}");
        var over = reader.Server("{\"id\":9000,\"method\":\"item/commandExecution/requestApproval\",\"params\":{\"threadId\":\"t1\"}}");
        CollectionAssert.AreEqual(new[] { "closing" }, Types(over), "The conversation is retired; the message is still passed on.");
        Assert.AreEqual("unavailable", Reason(reader.Command("{\"id\":\"k1\",\"type\":\"send\",\"epoch\":1,\"text\":\"go\"}")));
        // Nothing is opened again, whatever the interface asks from here on.
        Assert.AreEqual(0, reader.Start("t2", id: 5).Events.Count);

        // Answers that never come: each has room to be kept from the interface, and nothing more is asked without it.
        var silent = new Reader();
        silent.Start("t1");
        var asked = new List<string>();
        for (var refused = false; !refused && asked.Count <= CodexConversation.MaximumRemembered;)
        {
            silent.Now += CodexConversation.OwnPatience + 1;
            var sent = silent.Command("{\"id\":\"k\",\"type\":\"send\",\"epoch\":1,\"text\":\"go\"}");
            if (refused = sent.Requests.Count == 0) Assert.AreEqual("busy", Reason(sent));
            else asked.Add(sent.Requests.Single()["id"]!.ToJsonString());
        }
        Assert.AreEqual(CodexConversation.MaximumRemembered, asked.Count);
        silent.Now += CodexConversation.OwnPatience + 1;
        foreach (var id in asked) silent.Server("{\"id\":" + id + ",\"result\":{}}", forwarded: false);

        // A request of the interface that uses an identifier of the host, or several messages in one.
        var reserved = new Reader();
        reserved.Start("t1");
        var own = reserved.Command("{\"id\":\"k1\",\"type\":\"send\",\"epoch\":1,\"text\":\"hello\"}").Requests.Single();
        var taken = reserved.Interface("{\"id\":\"host-77\",\"method\":\"thread/list\",\"params\":{}}");
        CollectionAssert.AreEqual(new[] { "closing" }, Types(taken));
        Assert.AreEqual("stale", Reason(taken), "What waited is answered.");
        // The answers to the identifiers of the host are still kept from the interface, once; those to its own reach it.
        reserved.Server("{\"id\":\"host-77\",\"result\":{}}");
        reserved.Server("{\"id\":" + own["id"]!.ToJsonString() + ",\"result\":{\"turn\":{\"id\":\"u1\"}}}", forwarded: false);
        reserved.Interface("{\"id\":78,\"method\":\"thread/list\",\"params\":{}}");
        reserved.Server("{\"id\":78,\"result\":{}}");
        var batch = new Reader();
        batch.Start("t1");
        CollectionAssert.AreEqual(new[] { "closing" }, Types(batch.Interface("[{\"id\":1,\"method\":\"thread/resume\",\"params\":{\"threadId\":\"t2\"}}]")));
    }

    [TestMethod]
    public void OnePieceOfAnAnswerIsKeptNoLongerThanARowIs()
    {
        var reader = new Reader();
        reader.Start("t1");
        reader.Server("{\"method\":\"item/started\",\"params\":{\"threadId\":\"t1\",\"item\":{\"type\":\"agentMessage\",\"id\":\"i1\",\"text\":\"\"}}}");
        reader.Now += 100;
        var told = reader.Server("{\"method\":\"item/agentMessage/delta\",\"params\":{\"threadId\":\"t1\",\"itemId\":\"i1\",\"delta\":\"" + new string('a', 300 * 1024) + "\"}}");
        Assert.AreEqual(256 * 1024, told.Events.Single()["text"]!.GetValue<string>().Length);
    }

    [TestMethod]
    public void NothingIsSentToAnotherConversationBehindAQuestionOrAsACommand()
    {
        var reader = new Reader();
        reader.Start("t1");
        static string Reason(CodexOutput output) => output.Results.Single().Result["reason"]!.GetValue<string>();
        Assert.AreEqual("console_command", Reason(reader.Command("{\"id\":\"k1\",\"type\":\"send\",\"epoch\":1,\"text\":\"/model gpt\"}")));
        Assert.AreEqual(1, reader.Command("{\"id\":\"k2\",\"type\":\"send\",\"epoch\":1,\"text\":\"/home/user is the folder\"}").Requests.Count, "A path is a message.");
        Assert.AreEqual("unavailable", reader.Command("{\"id\":\"k3\",\"type\":\"commands\",\"epoch\":1,\"query\":\"\"}").Results.Single().Result["status"]!.GetValue<string>());

        // The app-server asks whether a command may run: the interface shows it, and Chat sends nothing behind it.
        var asked = reader.Server("{\"id\":40,\"method\":\"item/commandExecution/requestApproval\",\"params\":{\"threadId\":\"t1\"}}");
        Assert.IsTrue(asked.Events.Single()["asking"]!.GetValue<bool>());
        Assert.AreEqual("asking", Reason(reader.Command("{\"id\":\"k4\",\"type\":\"send\",\"epoch\":1,\"text\":\"go on\"}")));
        // What the app-server asks for itself is no question to the user.
        Assert.AreEqual(0, reader.Server("{\"id\":41,\"method\":\"account/chatgptAuthTokens/refresh\",\"params\":{}}").Events.Count);
        Assert.IsFalse(reader.Interface("{\"id\":40,\"result\":{\"decision\":\"accept\"}}").Events.Single()["asking"]!.GetValue<bool>());

        // A conversation the interface has left takes no message, and what waited for it is refused.
        var waiting = reader.Command("{\"id\":\"k5\",\"type\":\"send\",\"epoch\":1,\"text\":\"late\"}");
        Assert.AreEqual(1, waiting.Requests.Count);
        var left = reader.Start("t2", id: 9);
        CollectionAssert.AreEquivalent(new[] { "k2:stale", "k5:stale" }, left.Results.Select(static result => result.Command + ":" + result.Result["reason"]!.GetValue<string>()).ToArray(), "Every message that still waited.");
        Assert.AreEqual("stale", Reason(reader.Command("{\"id\":\"k6\",\"type\":\"send\",\"epoch\":1,\"text\":\"old\"}")));
    }

    [TestMethod]
    public void TheRecordIsReadFromTheAppServerTheOldestFirst()
    {
        var reader = new Reader();
        // A thread that was just started has no record, and is not asked for one.
        reader.Start("t0");
        var empty = reader.Command("{\"id\":\"k0\",\"type\":\"branch\",\"epoch\":1,\"count\":60}");
        Assert.AreEqual(0, empty.Requests.Count);
        Assert.AreEqual(0, empty.Results.Single().Result["entries"]!.AsArray().Count);

        reader.Start("t1", "thread/resume", id: 2);
        var request = reader.Command("{\"id\":\"k1\",\"type\":\"branch\",\"epoch\":2,\"count\":2}").Requests.Single();
        Assert.AreEqual("thread/turns/list", request["method"]!.GetValue<string>());
        Assert.AreEqual("full", request["params"]!["itemsView"]!.GetValue<string>());
        var loaded = reader.Server("{\"id\":" + request["id"]!.ToJsonString() + ",\"result\":{\"nextCursor\":null,\"data\":["
            + "{\"id\":\"u2\",\"items\":[{\"type\":\"userMessage\",\"id\":\"i3\",\"content\":[{\"type\":\"text\",\"text\":\"second\"}],\"completedAtMs\":5},{\"type\":\"agentMessage\",\"id\":\"i4\",\"text\":\"two\"}]},"
            + "{\"id\":\"u1\",\"items\":[{\"type\":\"userMessage\",\"id\":\"i1\",\"content\":[{\"type\":\"text\",\"text\":\"first\"}]},{\"type\":\"reasoning\",\"id\":\"r\"},{\"type\":\"agentMessage\",\"id\":\"i2\",\"text\":\"one\"}]}]}}", forwarded: false);
        var result = loaded.Results.Single().Result;
        Assert.AreEqual("ok", result["status"]!.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "second", "two" }, result["entries"]!.AsArray().Select(static entry => entry!["text"]!.GetValue<string>()).ToArray(), "The last rows, in the order of the conversation.");
        Assert.AreEqual(5, result["entries"]![0]!["timestamp"]!.GetValue<long>());
        Assert.IsTrue(result["more"]!.GetValue<bool>());
    }

    [TestMethod]
    public void OlderTurnsAreReadUntilTheRowsAskedForAreThere()
    {
        var reader = new Reader();
        reader.Start("t1", "thread/resume");
        var first = reader.Command("{\"id\":\"k1\",\"type\":\"branch\",\"epoch\":1,\"count\":3}").Requests.Single();
        Assert.IsNull(first["params"]!["cursor"]);
        // The latest turns hold one row that is shown; the app-server says there are older ones.
        var second = reader.Server("{\"id\":" + first["id"]!.ToJsonString() + ",\"result\":{\"nextCursor\":\"c1\",\"data\":[{\"id\":\"u3\",\"items\":[{\"type\":\"reasoning\",\"id\":\"r\"},{\"type\":\"agentMessage\",\"id\":\"i5\",\"text\":\"five\"}]}]}}", forwarded: false);
        Assert.AreEqual(0, second.Results.Count);
        Assert.AreEqual("c1", second.Requests.Single()["params"]!["cursor"]!.GetValue<string>());
        var done = reader.Server("{\"id\":" + second.Requests[0]["id"]!.ToJsonString() + ",\"result\":{\"nextCursor\":\"c2\",\"data\":["
            + "{\"id\":\"u2\",\"items\":[{\"type\":\"userMessage\",\"id\":\"i3\",\"content\":[{\"type\":\"text\",\"text\":\"three\"}]},{\"type\":\"agentMessage\",\"id\":\"i4\",\"text\":\"four\"}]},"
            + "{\"id\":\"u1\",\"items\":[{\"type\":\"agentMessage\",\"id\":\"i2\",\"text\":\"two\"}]}]}}", forwarded: false);
        Assert.AreEqual(0, done.Requests.Count, "No more is read than is asked for.");
        var result = done.Results.Single().Result;
        CollectionAssert.AreEqual(new[] { "three", "four", "five" }, result["entries"]!.AsArray().Select(static entry => entry!["text"]!.GetValue<string>()).ToArray());
        Assert.IsTrue(result["more"]!.GetValue<bool>());

        // Every page is waited for from the time the record was asked for.
        var slow = reader.Command("{\"id\":\"k2\",\"type\":\"branch\",\"epoch\":1,\"count\":3}").Requests.Single();
        // The host stops waiting then, whatever the relay counts.
        var patience = (int)TerminalAgent.CommandPatience.TotalMilliseconds;
        reader.Now += patience - 1;
        string Page(JsonObject asked) => "{\"id\":" + asked["id"]!.ToJsonString() + ",\"result\":{\"nextCursor\":\"c1\",\"data\":[]}}";
        var paged = reader.Server(Page(slow), forwarded: false).Requests.Single();
        reader.Now += 1;
        var expired = reader.Server(Page(paged), forwarded: false);
        Assert.AreEqual((0, 0), (expired.Requests.Count, expired.Results.Count));
        // It counts from when the host asked, which can be before the relay was given it.
        // However late it is read after it was taken: the time it was given at says it.
        foreach (var (left, pages) in new[] { (1, 1), (0, 0), (-1000, 0) })
        {
            var given = reader.Now - 2000;
            var delayed = reader.Command("{\"id\":\"k3\",\"type\":\"branch\",\"epoch\":1,\"count\":3,\"given\":" + given + "}").Requests.Single();
            reader.Now = given + patience - left;
            Assert.AreEqual(pages, reader.Server(Page(delayed), forwarded: false).Requests.Count, left + " ms are left");
        }
    }
}
