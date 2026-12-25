using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// What the host understands of the hooks and of the transcript of a running Claude Code, given both as Claude
/// Code 2.1.358 writes them.
/// </summary>
[TestClass]
public sealed class ClaudeConversationTests
{
    private sealed class Reader
    {
        private readonly ClaudeConversation _conversation;
        public long Now = 1000;
        public HashSet<string> Commands { get; } = new(StringComparer.Ordinal);

        public Reader() => _conversation = new ClaudeConversation(() => Now);

        public ClaudeOutput Hook(string name, string fields = "", string session = "s1", string? question = null)
            => Read("{\"hook_event_name\":\"" + name + "\",\"session_id\":\"" + session + "\",\"transcript_path\":\"/t/" + session + ".jsonl\",\"cwd\":\"/work\"" + (fields.Length > 0 ? "," + fields : "") + "}",
                (element, output) => _conversation.Hook(element, question, output));

        public ClaudeOutput Lines(params string[] lines)
        {
            var output = new ClaudeOutput();
            _conversation.Lines(lines, output);
            return output;
        }

        public JsonArray Record(params string[] lines) => _conversation.Record(lines);

        public ClaudeOutput Send(string text, string id = "c1", long epoch = 1, bool pastes = true)
            => Read(new JsonObject { ["id"] = id, ["type"] = "send", ["epoch"] = epoch, ["text"] = text }.ToJsonString(), (element, output) => _conversation.Begin(element, pastes, Commands, output));

        public ClaudeOutput Answer(string question, string answer, string id = "a1", long epoch = 1)
            => Read(new JsonObject { ["id"] = id, ["type"] = "answer", ["epoch"] = epoch, ["question"] = question, ["answer"] = answer }.ToJsonString(), (element, output) => _conversation.Begin(element, true, Commands, output));

        public ClaudeOutput Tick()
        {
            var output = new ClaudeOutput();
            _conversation.Tick(output);
            return output;
        }

        public ClaudeOutput Answered(string question)
        {
            var output = new ClaudeOutput();
            _conversation.Answered(question, output);
            return output;
        }

        /// <summary>The message on its way was pasted, and Enter was pressed when it is told so.</summary>
        public void Typed(ClaudeOutput sent, bool enter = true)
        {
            sent.Typed!.Pasted = true;
            if (enter) _conversation.Entered();
        }

        public ClaudeOutput Do(Action<ClaudeConversation, ClaudeOutput> act)
        {
            var output = new ClaudeOutput();
            act(_conversation, output);
            return output;
        }

        public string? Transcript => _conversation.Transcript;

        private static ClaudeOutput Read(string json, Action<JsonElement, ClaudeOutput> read)
        {
            using var document = JsonDocument.Parse(json);
            var output = new ClaudeOutput();
            read(document.RootElement, output);
            return output;
        }
    }

    private static string[] Types(ClaudeOutput output) => [.. output.Events.Select(static item => item["type"]!.GetValue<string>())];

    private static string Status(ClaudeOutput output) => output.Results.Single().Result["status"]!.GetValue<string>();

    private static string? Reason(ClaudeOutput output) => output.Results.Single().Result["reason"]?.GetValue<string>();

    private static string Display(string message, int index, string delta, bool final = false)
        => "\"turn_id\":\"u1\",\"message_id\":\"" + message + "\",\"index\":" + index + ",\"final\":" + (final ? "true" : "false") + ",\"delta\":" + JsonSerializer.Serialize(delta);

    private static string Assistant(string id, string text)
        => "{\"type\":\"assistant\",\"uuid\":\"" + id + "\",\"timestamp\":\"2026-12-25T07:10:20.647Z\",\"message\":{\"id\":\"msg_1\",\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":" + JsonSerializer.Serialize(text) + "}]}}";

    private static string User(string id, string text, bool prompt = true)
        => "{\"type\":\"user\",\"uuid\":\"" + id + "\",\"timestamp\":\"2026-12-25T07:10:10.449Z\"," + (prompt ? "\"promptId\":\"p1\"," : "") + "\"message\":{\"role\":\"user\",\"content\":" + JsonSerializer.Serialize(text) + "}}";

    [TestMethod]
    public void ASessionOpensAConversationAndItsAnswerIsShownByLinesThenReplacedByItsRecordedLine()
    {
        var reader = new Reader();
        var opened = reader.Hook("SessionStart", "\"source\":\"startup\",\"model\":\"claude-opus-5-6\"");
        CollectionAssert.AreEqual(new[] { "open" }, Types(opened));
        Assert.AreEqual("s1", opened.Events[0]["sessionId"]!.GetValue<string>());
        Assert.AreEqual("claude-opus-5-6", opened.Events[0]["model"]!["id"]!.GetValue<string>());
        Assert.AreEqual("/t/s1.jsonl", reader.Transcript);

        var taken = reader.Hook("UserPromptSubmit", "\"prompt\":\"Tell me\"");
        CollectionAssert.AreEqual(new[] { "state" }, Types(taken));
        Assert.IsTrue(taken.Events[0]["busy"]!.GetValue<bool>());

        var first = reader.Hook("MessageDisplay", Display("m1", 0, "One.\n"));
        CollectionAssert.AreEqual(new[] { "message_start" }, Types(first));
        var live = first.Events[0]["live"]!.GetValue<long>();
        var second = reader.Hook("MessageDisplay", Display("m1", 1, "Two.\n"));
        Assert.AreEqual("One.\nTwo.\n", second.Events.Single()["text"]!.GetValue<string>());
        // The last batch of a message that ended on a line is empty: the message ended, nothing changed.
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m1", 2, "", final: true)).Events.Count);

        // The identifier of the hook is not the one of the transcript: the line is the oldest message without one.
        var recorded = reader.Lines(User("u-1", "Tell me"), Assistant("a-1", "One.\nTwo.\n"));
        var entries = recorded.Events.Single()["entries"]!.AsArray();
        Assert.AreEqual(2, entries.Count);
        Assert.AreEqual("user", entries[0]!["role"]!.GetValue<string>());
        Assert.IsNull(entries[0]!["live"]);
        Assert.AreEqual(live, entries[1]!["live"]!.GetValue<long>());

        var stopped = reader.Hook("Stop");
        CollectionAssert.AreEqual(new[] { "state" }, Types(stopped));
        Assert.IsFalse(stopped.Events[0]["busy"]!.GetValue<bool>());
        // A line that is read again for the record takes no message that is being shown.
        Assert.IsNull(reader.Record(Assistant("a-1", "One.\nTwo.\n"))[0]!["live"]);
    }

    [TestMethod]
    public void AnAnswerThatWasCutShortAndNeverRecordedIsWithdrawn()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Tell me\"");
        var live = reader.Hook("MessageDisplay", Display("m1", 0, "One.\n")).Events[0]["live"]!.GetValue<long>();
        var interrupted = reader.Hook("Interrupt");
        CollectionAssert.AreEqual(new[] { "message_discard", "state" }, Types(interrupted));
        Assert.AreEqual(live, interrupted.Events[0]["live"]!.GetValue<long>());
        // The next answer is not taken for the one that was cut.
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Again\"");
        var next = reader.Hook("MessageDisplay", Display("m2", 0, "Three.", final: true)).Events[0]["live"]!.GetValue<long>();
        Assert.AreEqual(next, reader.Lines(Assistant("a-2", "Three.")).Events.Single()["entries"]![0]!["live"]!.GetValue<long>());
    }

    [TestMethod]
    public void AMessageIsPastedWithEnterAndIsDeliveredWhenClaudeCodeSaysItTookIt()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        var sent = reader.Send("Hello\nthere");
        Assert.AreEqual(0, sent.Results.Count, "nothing is known until Claude Code says so");
        Assert.AreEqual(("\u001b[200~Hello\rthere\u001b[201~", true), (sent.Typed!.Paste, sent.Typed.Enter));
        // One message at a time: a second paste would join the first in the same line.
        Assert.AreEqual("busy", Reason(reader.Send("Other", id: "c2")));
        // The user can send the same words in Console before Enter is pressed here: they are not this message.
        Assert.AreEqual(0, reader.Hook("UserPromptSubmit", "\"prompt\":\"Hello\\nthere\"").Results.Count);
        reader.Hook("Stop");
        reader.Typed(sent);
        Assert.AreEqual(0, reader.Hook("UserPromptSubmit", "\"prompt\":\"typed before Hello\\nthere\"").Results.Count, "a prompt that only contains it is another one");
        reader.Hook("Stop");
        Assert.AreEqual("delivered", Status(reader.Hook("UserPromptSubmit", "\"prompt\":\"Hello\\nthere\"")));

        // While it answers, Claude Code keeps the message for after the answer, and says it took it at once.
        var queued = reader.Send("And then?", id: "c3");
        reader.Typed(queued);
        Assert.AreEqual("queued", Status(reader.Hook("UserPromptSubmit", "\"prompt\":\"And then?\"")));
        reader.Hook("Stop");
        // Two prompts were taken: the second answer is still to come.
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m2", 0, "x\n")).Events.Count(static item => item["type"]!.GetValue<string>() == "state"));
        Assert.IsFalse(reader.Hook("Stop").Events.Single(static item => item["type"]!.GetValue<string>() == "state")["busy"]!.GetValue<bool>());
    }

    [TestMethod]
    public void AMessageClaudeCodeDoesNotSayItTookIsUncertainAndIsNotTypedAgain()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Typed(reader.Send("Hello"));
        reader.Now += TypedMessage.Patience;
        Assert.AreEqual(0, reader.Tick().Results.Count);
        reader.Now += 1;
        var late = reader.Tick();
        Assert.AreEqual("uncertain", Status(late));
        Assert.AreEqual("not_confirmed", Reason(late));
        Assert.IsNull(late.Typed);
        // What comes later is the prompt of the user, not the answer to a command that was let go.
        Assert.AreEqual(0, reader.Hook("UserPromptSubmit", "\"prompt\":\"Hello\"").Results.Count);
    }

    [TestMethod]
    public void NothingIsTypedForAnotherConversationOrBehindAQuestionOrInAProgramThatTakesNoPaste()
    {
        var reader = new Reader();
        Assert.AreEqual("stale", Reason(reader.Send("Hello")), "before any session");
        reader.Hook("SessionStart");
        Assert.AreEqual("not_ready", Reason(reader.Send("Hello", pastes: false)));
        Assert.AreEqual("empty", Reason(reader.Send("  \n")));
        Assert.AreEqual("stale", Reason(reader.Send("Hello", epoch: 7)));

        var asked = reader.Hook("PermissionRequest", "\"tool_name\":\"Bash\"", question: "q1");
        Assert.IsTrue(asked.Events.Single()["asking"]!.GetValue<bool>());
        var refused = reader.Send("Hello");
        Assert.AreEqual("asking", Reason(refused));
        Assert.IsNull(refused.Typed);
        // What only tells of the question does not answer it; what the tool did afterwards does.
        Assert.AreEqual(0, reader.Hook("Notification", "\"notification_type\":\"permission_prompt\"").Events.Count);
        Assert.IsFalse(reader.Hook("PostToolUse", "\"tool_name\":\"Bash\"").Events.Single()["asking"]!.GetValue<bool>());
        Assert.AreEqual(0, reader.Answered("q1").Events.Count, "the hook that was held ends after the question did");

        // A question whose hook ended with nothing after it (the user said no) is over too.
        reader.Hook("PermissionRequest", "\"tool_name\":\"Bash\"", question: "q2");
        Assert.IsFalse(reader.Answered("q2").Events.Single()["asking"]!.GetValue<bool>());
        Assert.IsNotNull(reader.Send("Hello").Typed);
    }

    private static string Call(string id, string command) => "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"" + command + "\"},\"tool_use_id\":\"" + id + "\"";

    private static string Permission(string command) => "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"" + command + "\"}";

    [TestMethod]
    public void AQuestionIsOverOnlyWhenItsOwnCallEnds()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("PreToolUse", Call("t1", "one"));
        reader.Hook("PreToolUse", Call("t2", "two"));
        reader.Hook("PermissionRequest", Permission("one"), question: "q1");
        reader.Hook("PermissionRequest", Permission("two"), question: "q2");
        // A sub-agent works on, another tool ends, the answer grows: none of it answers what is asked.
        Assert.AreEqual(0, reader.Hook("PostToolUse", Call("t9", "one") + ",\"agent_id\":\"a1\"").Settled.Count);
        Assert.AreEqual(0, reader.Hook("PostToolUse", "\"tool_name\":\"Read\",\"tool_use_id\":\"t8\"").Settled.Count);
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m1", 0, "x")).Settled.Count);
        Assert.AreEqual("asking", Reason(reader.Send("Hello")));
        // The second one was answered in Console first.
        Assert.AreEqual("q2", reader.Hook("PostToolUse", Call("t2", "two")).Settled.Single());
        // One that was turned down without a hook has its result in the transcript.
        var denied = reader.Lines("{\"type\":\"user\",\"uuid\":\"u-9\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t1\",\"is_error\":true,\"content\":\"no\"}]}}");
        Assert.AreEqual("q1", denied.Settled.Single());
        Assert.IsFalse(denied.Events.Last()["asking"]!.GetValue<bool>());

        // What a sub-agent asks stands in the same Console: Chat waits behind it, and the end of the main turn does not answer it.
        var sub = reader.Hook("PermissionRequest", Permission("three") + ",\"agent_id\":\"a1\"", question: "q3");
        Assert.IsTrue(sub.Events.Single()["asking"]!.GetValue<bool>());
        Assert.IsNull(sub.Events.Single()["question"]);
        Assert.AreEqual(0, reader.Hook("Stop").Settled.Count);
        Assert.AreEqual("q3", reader.Do(static (conversation, output) => conversation.Unasked(output)).Settled.Single(), "its place shows the editor again");
        reader.Hook("PermissionRequest", Permission("four"), question: "q4");
        Assert.AreEqual("q4", reader.Hook("Interrupt").Settled.Single());
    }

    [TestMethod]
    public void AQuestionThatComesBetweenThePasteAndEnterEndsTheMessage()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Typed(reader.Send("Hello"), enter: false);
        var asked = reader.Hook("PermissionRequest", Permission("ls"), question: "q1");
        Assert.AreEqual(("uncertain", "pasted_not_submitted"), (Status(asked), Reason(asked)));
        Assert.IsFalse(reader.Do(static (conversation, output) => Assert.IsFalse(conversation.Sends("c1"))).Results.Count > 0, "Enter is not pressed for it any more");
        // Once Enter was pressed, the question is one of the turn the message started.
        reader.Hook("PostToolUse", "\"tool_name\":\"Bash\"");
        reader.Typed(reader.Send("Again", id: "c2"));
        Assert.AreEqual(0, reader.Hook("PermissionRequest", Permission("ls"), question: "q2").Results.Count);
    }

    [TestMethod]
    public void WhatIsStillSaidOfASessionThatWasLeftChangesNothing()
    {
        var reader = new Reader();
        reader.Hook("SessionStart", "\"source\":\"startup\"");
        reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s2");
        foreach (var name in new[] { "MessageDisplay", "Stop", "UserPromptSubmit", "SessionEnd" })
            Assert.AreEqual(0, reader.Hook(name, Display("m1", 0, "late")).Events.Count, name);
        Assert.AreEqual(0, reader.Hook("SessionStart", "\"source\":\"startup\"").Events.Count, "a start that is told late");
        Assert.AreEqual(0, reader.Hook("PermissionRequest", Permission("ls"), question: "q1").Events.Count);
        Assert.IsFalse(reader.Do(static (conversation, _) => Assert.IsFalse(conversation.Asks("q1"))).Events.Count > 0);
        Assert.AreEqual("/t/s2.jsonl", reader.Transcript);
        // Resuming it is what brings it back.
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(reader.Hook("SessionStart", "\"source\":\"resume\"")));
        Assert.AreEqual("/t/s1.jsonl", reader.Transcript);
        // Something was told of a session before its start was: the start opens it no second time.
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\"", session: "s3");
        Assert.AreEqual(0, reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s3").Events.Count);
    }

    [TestMethod]
    public void AnAnswerIsOneRowInWhateverOrderItsPartsAndItsLineCome()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Tell me\"");
        // The line is there before the only hook that shows it.
        Assert.IsNull(reader.Lines(Assistant("a-1", "Short.")).Events.Single()["entries"]![0]!["live"]);
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m1", 0, "Short.", final: true)).Events.Count);

        // Parts that overtook each other, and one that came twice.
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m2", 1, "Two.\n")).Events.Count);
        var both = reader.Hook("MessageDisplay", Display("m2", 0, "One.\n"));
        Assert.AreEqual("One.\nTwo.\n", both.Events.Single()["text"]!.GetValue<string>());
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m2", 1, "Two.\n")).Events.Count);
        // Its line comes before its last part, which then changes nothing.
        var live = both.Events[0]["live"]!.GetValue<long>();
        Assert.AreEqual(live, reader.Lines(Assistant("a-2", "One.\nTwo.\nThree.")).Events.Single()["entries"]![0]!["live"]!.GetValue<long>());
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m2", 2, "Three.", final: true)).Events.Count);

        // Two messages are shown: a line takes the one it records, not the first.
        var third = reader.Hook("MessageDisplay", Display("m3", 0, "Three", final: true)).Events[0]["live"]!.GetValue<long>();
        var fourth = reader.Hook("MessageDisplay", Display("m4", 0, "Four", final: true)).Events[0]["live"]!.GetValue<long>();
        Assert.AreEqual(fourth, reader.Lines(Assistant("a-4", "Four")).Events.Single()["entries"]![0]!["live"]!.GetValue<long>());
        Assert.AreEqual(third, reader.Lines(Assistant("a-3", "Three")).Events.Single()["entries"]![0]!["live"]!.GetValue<long>());

        // Messages that never get a line do not pile up.
        for (var index = 0; index < 100; index++) reader.Hook("MessageDisplay", Display("n" + index, 0, "text " + index, final: true));
        reader.Hook("Stop");
        Assert.AreEqual(64, reader.Hook("UserPromptSubmit", "\"prompt\":\"Next\"").Events.Count(static item => item["type"]!.GetValue<string>() == "message_discard"));
    }

    [TestMethod]
    public void WhatIsAllowedIsShownWholeOrNotOffered()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        JsonNode? Ask(string input, string tool = "Write")
        {
            var state = reader.Hook("PermissionRequest", "\"tool_name\":\"" + tool + "\",\"tool_input\":" + input, question: "q1").Events.Last();
            Assert.IsTrue(state["asking"]!.GetValue<bool>());
            reader.Answered("q1");
            return state["question"];
        }
        Assert.AreEqual("file_path: /work/a\ncontent:\none\ntwo", Ask("{\"file_path\":\"/work/a\",\"content\":\"one\\ntwo\"}")!["text"]!.GetValue<string>());
        Assert.AreEqual("ls\ndangerouslyDisableSandbox: true", Ask("{\"dangerouslyDisableSandbox\":true,\"command\":\"ls\"}", "Bash")!["text"]!.GetValue<string>());
        Assert.IsNull(Ask("{\"command\":\"" + new string('x', TerminalAgent.MaximumQuestionText + 1) + "\"}", "Bash"), "what cannot be shown whole is answered in Console");
        Assert.IsNull(Ask("{}"), "nothing says what would be allowed");
        var option = new string('y', TerminalAgent.MaximumOptionText + 1);
        Assert.IsNull(Ask("{\"questions\":[{\"question\":\"Which?\",\"options\":[{\"label\":\"a\"},{\"label\":\"" + option + "\"}]}]}", "AskUserQuestion"));
    }

    [TestMethod]
    public void AQuestionOneAnswerSettlesCanBeAnsweredFromChatWithTheDecisionItsHookIsGiven()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        var asked = reader.Hook("PermissionRequest", "\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"rm -r build\",\"description\":\"clean\"}", question: "q1");
        var shown = asked.Events.Single()["question"]!;
        Assert.AreEqual(("q1", "permission", "Bash", "rm -r build\ndescription: clean"), (shown["id"]!.GetValue<string>(), shown["kind"]!.GetValue<string>(), shown["title"]!.GetValue<string>(), shown["text"]!.GetValue<string>()));
        // A second tool asks meanwhile: Console shows the first one first, and so does Chat.
        var second = reader.Hook("PermissionRequest", "\"tool_name\":\"Write\",\"tool_input\":{\"file_path\":\"/work/a.txt\"}", question: "q2");
        Assert.AreEqual(0, second.Events.Count, "what is shown did not change");
        Assert.AreEqual("not_asked", Reason(reader.Answer("q2", "allow")), "only the question that is shown");
        Assert.AreEqual("invalid", Reason(reader.Answer("q1", "maybe", id: "a2")));

        var denied = reader.Answer("q1", "deny", id: "a3");
        Assert.AreEqual((0, "a3"), (denied.Results.Count, denied.Decisions.Single().Command), "the link says so once the hook was answered");
        Assert.AreEqual("q1", denied.Decisions.Single().Question);
        Assert.AreEqual("deny", denied.Decisions.Single().Decision["behavior"]!.GetValue<string>());
        Assert.AreEqual("q2", denied.Events.Single()["question"]!["id"]!.GetValue<string>(), "the next question is shown");
        Assert.AreEqual("not_asked", Reason(reader.Answer("q1", "allow", id: "a4")), "nothing is answered twice");
        var allowed = reader.Answer("q2", "allow", id: "a5");
        Assert.AreEqual("allow", allowed.Decisions.Single().Decision["behavior"]!.GetValue<string>());
        Assert.IsNull(allowed.Decisions.Single().Decision["updatedInput"]);
        Assert.IsFalse(allowed.Events.Single()["asking"]!.GetValue<bool>());

        // One question with one choice: the answer is the option, given back with what was asked.
        const string questions = "\"questions\":[{\"question\":\"Which color?\",\"header\":\"Color\",\"multiSelect\":false,\"options\":[{\"label\":\"Red\",\"description\":\"warm\"},{\"label\":\"Blue\",\"description\":\"cool\"}]}]";
        var choice = reader.Hook("PermissionRequest", "\"tool_name\":\"AskUserQuestion\",\"tool_input\":{" + questions + "}", question: "q3").Events.Single()["question"]!;
        Assert.AreEqual(("choice", "Color", "Which color?"), (choice["kind"]!.GetValue<string>(), choice["title"]!.GetValue<string>(), choice["text"]!.GetValue<string>()));
        CollectionAssert.AreEqual(new[] { "Red", "Blue" }, choice["options"]!.AsArray().Select(static option => option!["label"]!.GetValue<string>()).ToArray());
        Assert.AreEqual("invalid", Reason(reader.Answer("q3", "Blue", id: "a7")), "an option is named, not worded");
        var chosen = reader.Answer("q3", "o1", id: "a6").Decisions.Single().Decision;
        Assert.AreEqual("allow", chosen["behavior"]!.GetValue<string>());
        Assert.AreEqual("Blue", chosen["updatedInput"]!["answers"]!["Which color?"]!.GetValue<string>());
        Assert.AreEqual("Which color?", chosen["updatedInput"]!["questions"]![0]!["question"]!.GetValue<string>());

        // Several questions at once, several answers to one, or a plan to approve: answered in Console only.
        foreach (var input in new[] { "\"tool_name\":\"AskUserQuestion\",\"tool_input\":{" + questions.Replace("\"multiSelect\":false", "\"multiSelect\":true") + "}", "\"tool_name\":\"ExitPlanMode\",\"tool_input\":{\"plan\":\"p\"}" })
        {
            var console = reader.Hook("PermissionRequest", input, question: "q9").Events.Single();
            Assert.IsTrue(console["asking"]!.GetValue<bool>());
            Assert.IsNull(console["question"]);
            Assert.AreEqual("not_asked", Reason(reader.Answer("q9", "allow", id: "a9")));
            reader.Answered("q9");
        }
    }

    [TestMethod]
    public void ACommandOfTheFilesIsSentAndAnyOtherIsPutInConsoleUnsent()
    {
        var reader = new Reader();
        reader.Commands.Add("quokka");
        reader.Hook("SessionStart");
        var menu = reader.Send("/model");
        Assert.AreEqual(0, menu.Results.Count, "it is in Console once Console shows it");
        Assert.AreEqual(("/model", false), (menu.Typed!.Text, menu.Typed.Enter));
        Assert.AreEqual("console", Status(reader.Do(static (conversation, output) => conversation.End("console", null, output))));
        var template = reader.Send("/quokka penguin", id: "c2");
        Assert.AreEqual(("/quokka penguin", true), (template.Typed!.Text, template.Typed.Enter));
        reader.Typed(template);
        Assert.AreEqual("delivered", Status(reader.Hook("UserPromptSubmit", "\"prompt\":\"/quokka penguin\"")));

        Assert.AreEqual("quokka", ClaudeConversation.CommandOf(" /quokka penguin "));
        Assert.AreEqual("plugin:run", ClaudeConversation.CommandOf("/plugin:run"));
        Assert.IsNull(ClaudeConversation.CommandOf("/usr/bin is a path"));
        Assert.IsNull(ClaudeConversation.CommandOf("/quokka\nand more"), "several lines are a message");
        Assert.IsNull(ClaudeConversation.CommandOf("no slash"));
    }

    [TestMethod]
    public void AnotherSessionRetiresTheConversationAndAMessageOnItsWayIsUncertain()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Typed(reader.Send("Hello"));
        // /clear: the program says the session ends, then that another starts.
        var ended = reader.Hook("SessionEnd", "\"reason\":\"clear\"");
        CollectionAssert.AreEqual(new[] { "closing" }, Types(ended));
        Assert.AreEqual("uncertain", Status(ended));
        Assert.AreEqual("changed", Reason(ended));
        Assert.IsNull(reader.Transcript);
        var started = reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s2");
        CollectionAssert.AreEqual(new[] { "open" }, Types(started));
        Assert.AreEqual(2, started.Events[0]["epoch"]!.GetValue<long>());
        Assert.AreEqual("/t/s2.jsonl", reader.Transcript);
        Assert.AreEqual("stale", Reason(reader.Send("Old draft", id: "c2", epoch: 1)));

        // The same session rewritten (compacted) is another conversation for a draft too.
        var compacted = reader.Hook("SessionStart", "\"source\":\"compact\"", session: "s2");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(compacted));
        Assert.AreEqual(3, compacted.Events[1]["epoch"]!.GetValue<long>());

        // A session nobody announced (the hook of its start did not run) is followed from the first thing it says.
        var unannounced = reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\"", session: "s3");
        CollectionAssert.AreEqual(new[] { "closing", "open", "state" }, Types(unannounced));
        Assert.AreEqual("s3", unannounced.Events[1]["sessionId"]!.GetValue<string>());
    }

    [TestMethod]
    public void TheTranscriptGivesWhatWasSaidAndWhatToolsDidAndLeavesOutWhatIsNotTheConversation()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        var started = reader.Hook("PreToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"toolu_1\",\"tool_input\":{\"command\":\"ls -la\",\"description\":\"list\"}");
        Assert.AreEqual("tool_start", Types(started).Single());
        Assert.AreEqual("ls -la", started.Events[0]["args"]!.GetValue<string>());

        var entries = reader.Lines(
            User("u-1", "<command-name>/quokka</command-name>\n<command-message>quokka</command-message>\n<command-args>penguin</command-args>"),
            User("u-2", "<local-command-stdout>done</local-command-stdout>"),
            User("u-c", "<command-name>/clear</command-name>\n<command-message>clear</command-message>\n<command-args></command-args>", prompt: false),
            "{\"type\":\"user\",\"uuid\":\"u-3\",\"isMeta\":true,\"message\":{\"role\":\"user\",\"content\":\"Describe penguin.\"}}",
            "{\"type\":\"assistant\",\"uuid\":\"a-s\",\"isSidechain\":true,\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"from a sub-agent\"}]}}",
            "{\"type\":\"assistant\",\"uuid\":\"a-1\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"id\":\"toolu_2\",\"name\":\"Read\",\"input\":{\"file_path\":\"/work/a.txt\"}}]}}",
            "{\"type\":\"user\",\"uuid\":\"u-4\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_1\",\"content\":\"a.txt\"},{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_2\",\"is_error\":true,\"content\":[{\"type\":\"text\",\"text\":\"denied\"}]}]}}",
            "{\"type\":\"file-history-snapshot\",\"messageId\":\"x\"}",
            "not json",
            User("u-5", "Thanks")).Events.Single()["entries"]!.AsArray();

        Assert.AreEqual(4, entries.Count);
        Assert.AreEqual("/quokka penguin", entries[0]!["text"]!.GetValue<string>());
        Assert.AreEqual("toolResult", entries[1]!["role"]!.GetValue<string>());
        Assert.AreEqual("toolu_1", entries[1]!["toolCallId"]!.GetValue<string>());
        Assert.AreEqual("Bash", entries[1]!["toolName"]!.GetValue<string>());
        Assert.AreEqual("ls -la\na.txt", entries[1]!["text"]!.GetValue<string>());
        Assert.AreEqual("u-4:0", entries[1]!["id"]!.GetValue<string>());
        Assert.AreEqual("Read", entries[2]!["toolName"]!.GetValue<string>());
        Assert.AreEqual("/work/a.txt\ndenied", entries[2]!["text"]!.GetValue<string>());
        Assert.IsTrue(entries[2]!["isError"]!.GetValue<bool>());
        Assert.AreEqual("Thanks", entries[3]!["text"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow("\n\n<pasted_content id=\"17b9\">\none\n\n<two>\n</pasted_content id=\"17b9\">\n", "one\n\n<two>")]
    [DataRow("Explain: \n\n<pasted_content id=\"a\">\none\n</pasted_content id=\"b\">\n</pasted_content id=\"a\">\n twice", "Explain: one\n</pasted_content id=\"b\">\n twice")]
    [DataRow("What is <pasted_content id=\"a\">\nfor?", "What is <pasted_content id=\"a\">\nfor?")]
    public void ALongPasteIsTheMessageThatWasSentWithoutTheLinesPutAroundIt(string recorded, string written)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Typed(reader.Send(written));
        Assert.AreEqual("delivered", Status(reader.Hook("UserPromptSubmit", "\"prompt\":" + JsonSerializer.Serialize(recorded))));
        Assert.AreEqual(written, reader.Lines(User("u-1", recorded)).Events.Single()["entries"]![0]!["text"]!.GetValue<string>());
    }

    [TestMethod]
    public void TheCommandsAreThoseOfTheFilesOfTheFolderThenOfTheUser()
    {
        var folder = Directory.CreateTempSubdirectory("codealta-claude-commands-");
        try
        {
            var project = Path.Combine(folder.FullName, "work");
            var user = Path.Combine(folder.FullName, "user");
            Directory.CreateDirectory(Path.Combine(project, ".claude", "commands", "nested"));
            Directory.CreateDirectory(Path.Combine(project, ".claude", "skills", "zebra-probe"));
            Directory.CreateDirectory(Path.Combine(project, ".claude", "skills", "empty"));
            Directory.CreateDirectory(Path.Combine(user, "commands"));
            Directory.CreateDirectory(Path.Combine(user, "skills", "hidden"));
            File.WriteAllText(Path.Combine(project, ".claude", "commands", "quokka.md"), "---\ndescription: Describe a thing\nargument-hint: <thing>\n---\nDescribe $ARGUMENTS.\n");
            File.WriteAllText(Path.Combine(project, ".claude", "commands", "nested", "deep.md"), "Deep.");
            File.WriteAllText(Path.Combine(project, ".claude", "skills", "zebra-probe", "SKILL.md"), "---\nname: zebra-probe\ndescription: \"Probe skill about zebras\"\n---\nSay zebra.\n");
            File.WriteAllText(Path.Combine(user, "commands", "quokka.md"), "---\ndescription: The one of the user\n---\n");
            File.WriteAllText(Path.Combine(user, "commands", "plain.md"), "No header.");
            File.WriteAllText(Path.Combine(user, "skills", "hidden", "SKILL.md"), "---\nname: hidden\nuser-invocable: false\n---\n");

            var commands = ClaudeCommands.Read(project, user, 10);
            CollectionAssert.AreEqual(new[] { "quokka", "zebra-probe", "plain" }, commands.Select(static command => command.Name).ToArray());
            Assert.AreEqual(new ClaudeCommand("quokka", "Describe a thing", "<thing>"), commands[0], "the folder comes before the user");
            Assert.AreEqual("Probe skill about zebras", commands[1].Description);
            Assert.AreEqual(string.Empty, commands[2].Description);
            Assert.AreEqual(1, ClaudeCommands.Read(project, user, 1).Count);
            Assert.AreEqual(0, ClaudeCommands.Read(Path.Combine(folder.FullName, "none"), Path.Combine(folder.FullName, "nobody"), 10).Count);
        }
        finally { folder.Delete(recursive: true); }
    }
}
