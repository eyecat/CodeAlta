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

        public Reader() => _conversation = new CodexConversation("host-", () => Now);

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

        // The turn ended before the message joined it: it starts the next one, once.
        reader.Server("{\"method\":\"thread/status/changed\",\"params\":{\"threadId\":\"t1\",\"status\":{\"type\":\"idle\"}}}");
        var late = reader.Server("{\"id\":" + busy["id"]!.ToJsonString() + ",\"error\":{\"code\":-32600,\"message\":\"no active turn\"}}", forwarded: false);
        Assert.AreEqual(0, late.Results.Count);
        var again = late.Requests.Single();
        Assert.AreEqual("turn/start", again["method"]!.GetValue<string>());
        var failed = reader.Server("{\"id\":" + again["id"]!.ToJsonString() + ",\"error\":{\"code\":-32600,\"message\":\"no\"}}", forwarded: false);
        Assert.AreEqual("failed", failed.Results.Single().Result["status"]!.GetValue<string>());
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
}
