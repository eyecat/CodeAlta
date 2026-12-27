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

        /// <summary>The hook of a question was given the answer of Chat.</summary>
        public ClaudeOutput Given(string question, bool given = true) => Do((conversation, output) => conversation.Given(question, given, output));

        /// <summary>The terminal was looked at so many times, and showed the editor or something else.</summary>
        public ClaudeOutput Looked(bool editor, int times = 1) => Do((conversation, output) => { for (var look = 0; look < times; look++) conversation.Looked(editor, output); });

        /// <summary>A tool of the main conversation is called and asks whether it may run.</summary>
        public ClaudeOutput Ask(string question, string tool, string input, string? call = null)
        {
            var fields = "\"tool_name\":\"" + tool + "\",\"tool_input\":" + input;
            Hook("PreToolUse", fields + ",\"tool_use_id\":\"" + (call ?? "call-" + question) + "\"");
            return Hook("PermissionRequest", fields, question: question);
        }

        /// <summary>The message on its way was pasted, and Enter was pressed when it is told so.</summary>
        public void Typed(ClaudeOutput sent, bool enter = true)
        {
            Assert.IsTrue(sent.Typed!.ClaimPaste());
            if (enter) _conversation.Entered();
        }

        public ClaudeOutput Do(Action<ClaudeConversation, ClaudeOutput> act)
        {
            var output = new ClaudeOutput();
            act(_conversation, output);
            return output;
        }

        /// <summary>A hook came, and the transcript is read before it is.</summary>
        public ClaudeOutput Coming(string name, string session = "s1") => Read("{\"hook_event_name\":\"" + name + "\",\"session_id\":\"" + session + "\"}", (element, output) => Held = _conversation.Coming(element, output));
        public ClaudeComing Held { get; private set; }
        public bool IsHeld => Held != ClaudeComing.Nothing;
        public void Came() => _conversation.Came(Held);
        public void Came(ClaudeComing coming) => _conversation.Came(coming);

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
        Assert.AreEqual("control_characters", Reason(reader.Send("\u0001/model")), "without it, it would be a command");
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
    public void AMessageWithBlanksInFrontIsNotTheOneWithout()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Typed(reader.Send("  hello  "));
        Assert.AreEqual(0, reader.Hook("UserPromptSubmit", "\"prompt\":\"hello\"").Results.Count);
        reader.Hook("Stop");
        Assert.AreEqual("delivered", Status(reader.Hook("UserPromptSubmit", "\"prompt\":\"  hello\"")), "Claude Code leaves out those at the end");
        // In a message it keeps for later it leaves out those in front too.
        reader.Typed(reader.Send("  later", id: "c2"));
        Assert.AreEqual("queued", Status(reader.Hook("UserPromptSubmit", "\"prompt\":\"later\"")));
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

        var asked = reader.Ask("q1", "Bash", "{}", call: "t1");
        Assert.IsTrue(asked.Events.Single()["asking"]!.GetValue<bool>());
        var refused = reader.Send("Hello");
        Assert.AreEqual("asking", Reason(refused));
        Assert.IsNull(refused.Typed);
        // What only tells of the question does not answer it; what the tool did afterwards does.
        Assert.AreEqual(0, reader.Hook("Notification", "\"notification_type\":\"permission_prompt\"").Events.Count);
        Assert.AreEqual(0, reader.Hook("PostToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"t2\"").Events.Count, "another call");
        Assert.IsFalse(reader.Hook("PostToolUse", "\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\"").Events.Single()["asking"]!.GetValue<bool>());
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
        reader.Looked(editor: false);
        Assert.AreEqual("q3", reader.Looked(editor: true, ClaudeConversation.LooksWithoutQuestion).Settled.Single(), "its place shows the editor again");
        reader.Hook("PermissionRequest", Permission("four"), question: "q4");
        Assert.AreEqual("q4", reader.Hook("Interrupt").Settled.Single());
    }

    [TestMethod]
    public void TheSameCallMadeAgainAsksAnotherQuestion()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"ls\"}", call: "t1");
        Assert.AreEqual("q1", reader.Hook("PostToolUse", Call("t1", "ls")).Settled.Single());
        reader.Ask("q2", "Bash", "{\"command\":\"ls\"}", call: "t2");
        Assert.AreEqual(0, reader.Hook("PostToolUse", Call("t1", "ls")).Settled.Count, "the end of the first is told again");
        Assert.AreEqual("q2", reader.Hook("PostToolUse", Call("t2", "ls")).Settled.Single());

        // The question comes before the hook of its call: that call is the one it is about.
        reader.Hook("PermissionRequest", Permission("ls"), question: "q3");
        reader.Hook("PreToolUse", Call("t3", "ls"));
        Assert.AreEqual(0, reader.Hook("PostToolUse", Call("t9", "pwd")).Settled.Count);
        Assert.AreEqual("q3", reader.Hook("PostToolUse", Call("t3", "ls")).Settled.Single());

        // Two calls that are alike: nobody knows which one is asked about, so neither is answered from Chat.
        reader.Hook("PreToolUse", Call("t4", "ls"));
        reader.Hook("PreToolUse", Call("t5", "ls"));
        var alike = reader.Hook("PermissionRequest", Permission("ls"), question: "q4").Events.Single();
        Assert.IsTrue(alike["asking"]!.GetValue<bool>());
        Assert.IsNull(alike["question"]);
        Assert.AreEqual(0, reader.Hook("PostToolUse", Call("t4", "ls")).Settled.Count);
    }

    [TestMethod]
    public void EachQuestionIsOverAfterItsOwnLooksAtTheEditor()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"one\"}");
        reader.Ask("q2", "Bash", "{\"command\":\"two\"}");
        Assert.AreEqual(0, reader.Looked(editor: true, ClaudeConversation.LooksWithoutQuestion * 3).Settled.Count, "Console did not show either yet");
        reader.Looked(editor: false);
        Assert.AreEqual(0, reader.Looked(editor: true, ClaudeConversation.LooksWithoutQuestion - 1).Settled.Count);
        CollectionAssert.AreEqual(new[] { "q1" }, reader.Looked(editor: true).Settled);
        // The one behind it was not shown until then, and its looks count from when it is.
        Assert.AreEqual(0, reader.Looked(editor: true, ClaudeConversation.LooksWithoutQuestion * 3).Settled.Count);
        reader.Looked(editor: false);
        Assert.AreEqual(0, reader.Looked(editor: true, ClaudeConversation.LooksWithoutQuestion - 1).Settled.Count);
        Assert.AreEqual("asking", Reason(reader.Send("Hello")));
        CollectionAssert.AreEqual(new[] { "q2" }, reader.Looked(editor: true).Settled);
    }

    private static string Result(string call, bool failed, string? decision = null, string source = "hook")
        => "{\"type\":\"user\",\"uuid\":\"r-" + call + "\"" + (decision is null ? "" : ",\"permissionDecision\":{\"decision\":\"" + decision + "\",\"source\":\"" + source + "\"}")
            + ",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"" + call + "\",\"is_error\":" + (failed ? "true" : "false") + ",\"content\":\"x\"}]}}";

    [TestMethod]
    [DataRow("allow", "accept", "hook", "answered", null)]
    [DataRow("allow", "accept", "user_temporary", "refused", "answered_in_console")]
    [DataRow("allow", "reject", "user_reject", "refused", "answered_in_console")]
    [DataRow("deny", "reject", "hook", "answered", null)]
    [DataRow("deny", "accept", "user_temporary", "refused", "answered_in_console")]
    public void AnAnswerIsAnsweredWhenTheTranscriptSaysItWasTheOneThatCounted(string answer, string decision, string source, string status, string? reason)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"ls\"}", call: "t1");
        reader.Answer("q1", answer);
        Assert.AreEqual(0, reader.Given("q1").Results.Count, "that the hook was answered is not that the answer counted");
        var told = reader.Lines(Result("t1", decision == "reject", decision, source));
        Assert.AreEqual((status, reason), (Status(told), Reason(told)));
        Assert.IsFalse(told.Events.Last()["asking"]!.GetValue<bool>());
    }

    [TestMethod]
    public void AnAnswerNothingConfirmsIsUncertainAndTheQuestionStaysConsoles()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"ls\"}");
        reader.Answer("q1", "allow");
        reader.Given("q1");
        reader.Now += TypedMessage.Patience + 1;
        var late = reader.Tick();
        Assert.AreEqual(("uncertain", "not_confirmed"), (Status(late), Reason(late)));
        Assert.AreEqual(0, reader.Tick().Results.Count, "it is said once");
        Assert.AreEqual("asking", Reason(reader.Send("Hello")), "a message would answer what still stands there");
        // Claude Code was gone when it was given.
        reader.Looked(editor: false);
        reader.Looked(editor: true, ClaudeConversation.LooksAfterAnswer);
        reader.Ask("q2", "Bash", "{\"command\":\"pwd\"}");
        reader.Answer("q2", "allow", id: "a2");
        var gone = reader.Given("q2", given: false);
        Assert.AreEqual(("uncertain", "not_taken"), (Status(gone), Reason(gone)));
    }

    [TestMethod]
    [DataRow("allow", null, "uncertain", "not_reported", DisplayName = "What it allowed runs for long")]
    [DataRow("deny", null, "uncertain", "not_reported", DisplayName = "Nothing says that it was denied")]
    [DataRow("allow", "accept", "answered", null, DisplayName = "It ran")]
    [DataRow("deny", "accept", "refused", "answered_in_console", DisplayName = "The user was faster in Console")]
    public void ThatAQuestionLeftConsoleDoesNotSayWhoseAnswerItTook(string answer, string? decision, string status, string? reason)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"sleep 9\"}", call: "t1");
        reader.Looked(editor: false);
        reader.Answer("q1", answer);
        reader.Given("q1");
        var left = reader.Looked(editor: true, ClaudeConversation.LooksAfterAnswer);
        Assert.AreEqual((0, 1, false), (left.Results.Count, left.Settled.Count, left.Events.Last()["asking"]!.GetValue<bool>()), "there is nothing to press, and nothing is known");
        reader.Now += TypedMessage.Patience + 1;
        var told = decision is null ? reader.Tick() : reader.Lines(Result("t1", failed: false, decision, answer == "allow" ? "hook" : "user_temporary"));
        Assert.AreEqual((status, reason), (Status(told), Reason(told)));
        Assert.AreEqual(0, reader.Tick().Results.Count + reader.Hook("Stop").Results.Count, "it is said once");
    }

    [TestMethod]
    [DataRow("Blue", "answered", null)]
    [DataRow("Red", "refused", "answered_in_console")]
    [DataRow(null, null, null)]
    public void AChoiceWasMadeInChatOnlyWhenItsToolSaysThatChoice(string? said, string? status, string? reason)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "AskUserQuestion", "{\"questions\":[{\"question\":\"Which color?\",\"options\":[{\"label\":\"Red\"},{\"label\":\"Blue\"}]}]}", call: "t1");
        reader.Answer("q1", "o1");
        reader.Given("q1");
        var done = reader.Hook("PostToolUse", "\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"t1\"" + (said is null ? "" : ",\"tool_response\":{\"answers\":{\"Which color?\":\"" + said + "\"}}"));
        Assert.AreEqual("q1", done.Settled.Single());
        if (status is not null) Assert.AreEqual((status, reason), (Status(done), Reason(done)));
        else
        {
            // The transcript can still say it. That the hook was believed is not that this was chosen.
            Assert.AreEqual(0, done.Results.Count + reader.Lines(Result("t1", failed: false, "accept")).Results.Count);
            reader.Now += TypedMessage.Patience + 1;
            Assert.AreEqual("uncertain", Status(reader.Tick()));
        }
    }

    [TestMethod]
    [DataRow("Which color?", "Blue", "answered", null)]
    [DataRow("Which color?", "Red", "refused", "answered_in_console")]
    [DataRow("Which size?", "Blue", null, null)]
    public void WhatTheTranscriptSaysWasChosenCountsWhoeverItSaysAnswered(string question, string said, string? status, string? reason)
    {
        foreach (var byHook in new[] { true, false })
        {
            var reader = new Reader();
            reader.Hook("SessionStart");
            reader.Ask("q1", "AskUserQuestion", "{\"questions\":[{\"question\":\"Which color?\",\"options\":[{\"label\":\"Red\"},{\"label\":\"Blue\"}]}]}", call: "t1");
            reader.Answer("q1", "o1");
            reader.Given("q1");
            var answers = "{\"answers\":{\"" + question + "\":\"" + said + "\"}}";
            var told = byHook ? reader.Lines(Result("t1", failed: false, "accept")[..^1] + ",\"toolUseResult\":" + answers + "}")
                : reader.Hook("PostToolUse", "\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"t1\",\"tool_response\":" + answers);
            if (status is null) Assert.AreEqual(0, told.Results.Count, "an answer to something else");
            else Assert.AreEqual((status, reason), (Status(told), Reason(told)));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TheCallOfAnAnsweredQuestionIsNotTakenForAnotherQuestionLikeIt(bool late)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"ls\"}", call: "t1");
        reader.Looked(editor: false);
        reader.Answer("q1", "allow");
        reader.Given("q1");
        Assert.AreEqual("q1", reader.Looked(editor: true, ClaudeConversation.LooksAfterAnswer).Settled.Single());
        if (late)
        {
            reader.Now += TypedMessage.Patience + 1;
            Assert.AreEqual("uncertain", Status(reader.Tick()));
        }
        // The same is asked before its own call is told.
        var again = reader.Hook("PermissionRequest", Permission("ls"), question: "q2").Events.Last();
        Assert.IsTrue(again["asking"]!.GetValue<bool>());
        Assert.IsNull(again["question"]);
        var refused = reader.Answer("q2", "allow", id: "a2");
        Assert.AreEqual((0, "not_asked"), (refused.Decisions.Count, Reason(refused)));
        // The end of the first call is the end of the first question only.
        var ended = reader.Hook("PostToolUse", Call("t1", "ls"));
        Assert.AreEqual(late ? 0 : 1, ended.Results.Count(static result => result.Command == "a1"));
        Assert.AreEqual(0, ended.Settled.Count, "the second still stands in Console");
        reader.Answered("q2");
        Assert.AreEqual("q3", reader.Ask("q3", "Bash", "{\"command\":\"ls\"}", call: "t2").Events.Last()["question"]!["id"]!.GetValue<string>(), "a call of its own");
    }

    [TestMethod]
    [DataRow("told again")]
    [DataRow("late")]
    [DataRow("rewritten")]
    [DataRow("resumed")]
    public void ACallThatWasAnsweredAndIsToldAgainIsOfNoOtherQuestion(string how)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"ls\"}", call: "t1");
        reader.Looked(editor: false);
        reader.Answer("q1", "allow");
        reader.Given("q1");
        reader.Looked(editor: true, ClaudeConversation.LooksAfterAnswer);
        var epoch = 1;
        if (how == "late")
        {
            reader.Now += TypedMessage.Patience + 1;
            reader.Tick();
        }
        else if (how == "rewritten")
        {
            reader.Do(static (conversation, output) => conversation.Rewritten(output));
            epoch = 2;
        }
        else if (how == "resumed")
        {
            reader.Hook("SessionEnd", "\"reason\":\"resume\"");
            reader.Hook("SessionStart", "\"source\":\"resume\"");
            epoch = 2;
        }
        // The same is asked before its own call is told, and the hook of the first call comes once more.
        reader.Hook("PermissionRequest", Permission("ls"), question: "q2");
        Assert.IsNull(reader.Hook("PreToolUse", Call("t1", "ls")).Events.LastOrDefault(static item => item["type"]!.GetValue<string>() == "state")?["question"]);
        Assert.AreEqual(("not_asked", 0), (Reason(reader.Answer("q2", "allow", id: "a2", epoch: epoch)), reader.Answer("q2", "allow", id: "a2", epoch: epoch).Decisions.Count));
        // Its result ends the first question, and the second still stands in Console.
        var ended = reader.Hook("PostToolUse", Call("t1", "ls"));
        Assert.AreEqual(how == "told again" ? 1 : 0, ended.Results.Count(static result => result.Command == "a1"));
        Assert.AreEqual(0, ended.Settled.Count);
        // Its own call makes it one Chat can answer.
        Assert.AreEqual("q2", reader.Hook("PreToolUse", Call("t2", "ls")).Events.Last()["question"]!["id"]!.GetValue<string>());
        Assert.AreEqual(1, reader.Answer("q2", "allow", id: "a3", epoch: epoch).Decisions.Count);
        reader.Given("q2");
        Assert.AreEqual("a3", reader.Hook("PostToolUse", Call("t2", "ls")).Results.Single().Command);
    }

    [TestMethod]
    public void AQuestionOfASubAgentIsConsolesAlsoWhenItsCallIsToldLater()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        const string sub = "\"agent_id\":\"sub-1\",";
        reader.Hook("PermissionRequest", sub + Permission("ls"), question: "q1");
        Assert.IsNull(reader.Hook("PreToolUse", sub + Call("t1", "ls")).Events.LastOrDefault()?["question"]);
        Assert.AreEqual("not_asked", Reason(reader.Answer("q1", "allow")));
    }

    [TestMethod]
    public void AfterAsManyAnswersAsAreRememberedQuestionsAreConsoles()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        for (var number = 0; number <= ClaudeConversation.MaximumAnswers; number++)
        {
            var offered = reader.Ask("q" + number, "Bash", "{\"command\":\"ls\"}", call: "t" + number).Events.Last()["question"] is not null;
            var given = reader.Answer("q" + number, "allow", id: "a" + number);
            Assert.AreEqual((number < ClaudeConversation.MaximumAnswers, offered ? 1 : 0), (offered, given.Decisions.Count), "question " + number);
            reader.Given("q" + number);
            reader.Hook("PostToolUse", Call("t" + number, "ls"));
        }
    }

    [TestMethod]
    public void NothingIsAnsweredWhileTheSessionConsoleShowsMayChange()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"ls\"}");
        reader.Coming("SessionStart", "s2");
        var refused = reader.Answer("q1", "allow");
        Assert.AreEqual((0, "changing"), (refused.Decisions.Count, Reason(refused)));
        reader.Came();
        // Another question of the same session changes nothing of this one.
        reader.Coming("PermissionRequest");
        Assert.AreEqual(1, reader.Answer("q1", "allow", id: "a2").Decisions.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void WhatASessionThatMayBeBackAsksHoldsMessagesUntilItIsRead(bool startWaits)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s2");
        // The first one is said to be back, and asks before that is known to be so.
        reader.Coming("SessionStart");
        var start = reader.Held;
        if (!startWaits) { reader.Came(start); reader.Hook("SessionStart", "\"source\":\"resume\""); }
        reader.Coming("PermissionRequest");
        var asks = reader.Held;
        Assert.AreEqual(ClaudeComing.Session, asks);
        if (startWaits) { reader.Came(start); reader.Hook("SessionStart", "\"source\":\"resume\""); }
        reader.Hook("SessionEnd", "\"reason\":\"resume\"", session: "s2");
        Assert.AreEqual("/t/s1.jsonl", reader.Transcript);
        Assert.AreEqual("changing", Reason(reader.Send("Hello", epoch: 3)));
        reader.Came(asks);
        reader.Hook("PermissionRequest", Permission("ls"), question: "q1");
        Assert.AreEqual("asking", Reason(reader.Send("Hello", id: "c2", epoch: 3)));
    }

    [TestMethod]
    [DataRow("\\uFFFE")]
    [DataRow("\\ud800")]
    public void AChoiceThatIsNoTextIsLeftToConsoleAndTheNextQuestionIsRead(string label)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        static string Choice(string other) => "{\"questions\":[{\"question\":\"Which?\",\"header\":\"Color\",\"options\":[{\"label\":\"red\"},{\"label\":\"" + other + "\"}]}]}";
        var asked = reader.Ask("q1", "AskUserQuestion", Choice(label)).Events.Last();
        Assert.IsTrue(asked["asking"]!.GetValue<bool>());
        Assert.AreEqual("asking", Reason(reader.Send("Hello")));
        reader.Answered("q1");
        Assert.IsNotNull(reader.Ask("q2", "AskUserQuestion", Choice("blue")).Events.Last()["question"]);
    }

    [TestMethod]
    public void AQuestionThatIsAnsweredBeforeItWasLookedAtIsOverOnceConsoleShowsTheEditor()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Ask("q1", "Bash", "{\"command\":\"one\"}", call: "t1");
        reader.Ask("q2", "Bash", "{\"command\":\"two\"}", call: "t2");
        // Whoever passes the answer on saw that Console shows no editor.
        reader.Answer("q1", "allow");
        reader.Given("q1");
        CollectionAssert.AreEqual(new[] { "q1" }, reader.Looked(editor: true, ClaudeConversation.LooksAfterAnswer).Settled);
        Assert.AreEqual(0, reader.Looked(editor: true, ClaudeConversation.LooksWithoutQuestion * 3).Settled.Count, "the one behind it was not seen yet");
        reader.Now += TypedMessage.Patience + 1;
        Assert.AreEqual("uncertain", Status(reader.Tick()));
        Assert.AreEqual("asking", Reason(reader.Send("Hello")));
    }

    [TestMethod]
    [DataRow("PermissionRequest", "s1", "asking")]
    [DataRow("SessionStart", "s2", "changing")]
    [DataRow("SessionEnd", "s1", "changing")]
    public void AHookThatWaitsForTheTranscriptEndsTheMessageOnItsWayAtOnce(string hook, string session, string reason)
    {
        foreach (var pasted in new[] { false, true })
        {
            var reader = new Reader();
            reader.Hook("SessionStart");
            var sent = reader.Send("Hello");
            if (pasted) reader.Typed(sent, enter: false);
            var ended = reader.Coming(hook, session);
            Assert.IsTrue(reader.IsHeld);
            Assert.AreEqual(pasted ? ("uncertain", "pasted_not_submitted") : ("refused", reason), (Status(ended), Reason(ended)));
            Assert.IsFalse(pasted ? sent.Typed!.ClaimEnter() : sent.Typed!.ClaimPaste(), "nothing more is written of it");
            Assert.AreEqual("changing", Reason(reader.Send("Again", id: "c2")));
            reader.Came();
            Assert.IsNotNull(reader.Send("Again", id: "c3").Typed);
        }
        // One that changes nothing holds nothing up; nor does one of a session that was left.
        var other = new Reader();
        other.Hook("SessionStart");
        other.Hook("SessionStart", session: "s2");
        foreach (var (name, of) in new[] { ("PostToolUse", "s2"), ("PermissionRequest", "s1"), ("SessionEnd", "s1") })
        {
            other.Coming(name, of);
            Assert.IsFalse(other.IsHeld, name);
        }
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
        reader.Answered("q1");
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
        // Resuming it, once the other one said that it ended, is what brings it back.
        reader.Hook("SessionEnd", "\"reason\":\"resume\"", session: "s2");
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Hook("SessionStart", "\"source\":\"resume\"")));
        Assert.AreEqual("/t/s1.jsonl", reader.Transcript);
        // Something was told of a session before its start was: the start opens it no second time.
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\"", session: "s3");
        Assert.AreEqual(0, reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s3").Events.Count);
    }

    [TestMethod]
    public void AResumeThatIsToldWhileAnotherSessionIsOpenIsBelievedOnceSomethingSaysSo()
    {
        // The start was told late: the session that was opened after it goes on.
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s2");
        CollectionAssert.AreEqual(new[] { "closing" }, Types(reader.Hook("SessionStart", "\"source\":\"resume\"")), "nothing is sent to either");
        Assert.AreEqual("stale", Reason(reader.Send("Hello", epoch: 2)));
        CollectionAssert.AreEqual(new[] { "open", "state" }, Types(reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\"", session: "s2")));
        Assert.AreEqual("/t/s2.jsonl", reader.Transcript);
        // It takes a prompt, or the other one ends: it is the one Console shows.
        reader.Hook("SessionStart", "\"source\":\"resume\"");
        Assert.AreEqual("open", Types(reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\""))[0]);
        Assert.AreEqual("/t/s1.jsonl", reader.Transcript);
        reader.Hook("SessionStart", "\"source\":\"resume\"", session: "s2");
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Hook("SessionEnd", "\"reason\":\"resume\"")));
        Assert.AreEqual("/t/s2.jsonl", reader.Transcript);
    }

    [TestMethod]
    public void AResumeThatWasNotTrueIsNotBelievedLaterEither()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s2");
        // Told twice, it is as doubtful as told once.
        reader.Hook("SessionStart", "\"source\":\"resume\"");
        Assert.AreEqual(0, reader.Hook("SessionStart", "\"source\":\"resume\"").Events.Count);
        Assert.IsNull(reader.Transcript);
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\"", session: "s2");
        Assert.AreEqual("/t/s2.jsonl", reader.Transcript);
        // The other one went on, and ends later: that says nothing of the first.
        CollectionAssert.AreEqual(new[] { "closing" }, Types(reader.Hook("SessionEnd", "\"reason\":\"clear\"", session: "s2")));
        Assert.IsNull(reader.Transcript);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ASessionThatEndedWhileItWasInDoubtIsNotShownWhenTheOtherOneEnds(bool goesOn)
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("SessionStart", "\"source\":\"clear\"", session: "s2");
        reader.Hook("SessionStart", "\"source\":\"resume\"");
        reader.Hook("SessionEnd", "\"reason\":\"resume\"");
        if (goesOn)
        {
            reader.Hook("UserPromptSubmit", "\"prompt\":\"Hi\"", session: "s2");
            Assert.AreEqual("/t/s2.jsonl", reader.Transcript);
        }
        CollectionAssert.DoesNotContain(Types(reader.Hook("SessionEnd", "\"reason\":\"clear\"", session: "s2")), "open");
        Assert.IsNull(reader.Transcript);
        // Said to be back anew, with nothing else open, it is.
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Hook("SessionStart", "\"source\":\"resume\"")));
        Assert.AreEqual("/t/s1.jsonl", reader.Transcript);
    }

    [TestMethod]
    public void ASessionThatWasLeftLongAgoIsStillKnownToBeLeft()
    {
        var reader = new Reader();
        for (var number = 0; number < 4200; number++) reader.Hook("SessionStart", "\"source\":\"clear\"", session: "n" + number);
        // The first is remembered; one that came when as many were as are kept is not, and is not believed either.
        foreach (var left in new[] { "n0", "n4150" }) Assert.AreEqual(0, reader.Hook("Stop", session: left).Events.Count);
        Assert.AreEqual("/t/n4199.jsonl", reader.Transcript);
    }

    [TestMethod]
    public void AnAnswerThatIsInTheRecordAlreadyIsNotShownASecondTime()
    {
        var reader = new Reader();
        reader.Hook("SessionStart");
        reader.Hook("UserPromptSubmit", "\"prompt\":\"Tell me\"");
        // The record is read after the line was written and before the hook that shows it.
        reader.Record(User("u-0", "Earlier"), Assistant("a-0", "hello"), User("u-1", "Tell me"), Assistant("a-1", "hello"));
        Assert.AreEqual(0, reader.Hook("MessageDisplay", Display("m1", 0, "hello", final: true)).Events.Count);
        // The same words again are another answer, and so are those of an earlier turn.
        Assert.AreEqual("message_start", Types(reader.Hook("MessageDisplay", Display("m2", 0, "hello", final: true))).Single());
        reader.Hook("Stop");
        reader.Record(Assistant("a-1", "hello"), User("u-2", "More"));
        reader.Hook("UserPromptSubmit", "\"prompt\":\"More\"");
        CollectionAssert.Contains(Types(reader.Hook("MessageDisplay", Display("m3", 0, "hello", final: true))), "message_start");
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
        var calls = 0;
        JsonNode? Ask(string input, string tool = "Write")
        {
            var state = reader.Ask("q1", tool, input, call: "t" + ++calls).Events.Last();
            Assert.IsTrue(state["asking"]!.GetValue<bool>());
            reader.Answered("q1");
            reader.Hook("PostToolUse", "\"tool_name\":\"" + tool + "\",\"tool_use_id\":\"t" + calls + "\"");
            return state["question"];
        }
        string Text(string input) => Ask(input, "Bash")!["text"]!.GetValue<string>();
        // Two calls that are not the same are not shown the same.
        Assert.AreNotEqual(Text("{\"command\":\"echo hi\\ndescription: test\"}"), Text("{\"command\":\"echo hi\",\"description\":\"test\"}"));
        Assert.AreNotEqual(Text("{\"command\":\"a\",\"x\":\"true\"}"), Text("{\"command\":\"a\",\"x\":true}"));
        Assert.AreNotEqual(Text("{\"command\":\"ls\"}"), Text("{\"commandLine\":\"ls\"}"));
        Assert.IsNull(Ask("{\"command\":\"ls \\u202egnp\"}", "Bash"), "a letter that turns the others around");
        Assert.AreEqual("file_path: /work/a\ncontent:\n  one\n  two", Ask("{\"file_path\":\"/work/a\",\"content\":\"one\\ntwo\"}")!["text"]!.GetValue<string>());
        Assert.AreEqual("$ ls\ndangerouslyDisableSandbox: true", Ask("{\"dangerouslyDisableSandbox\":true,\"command\":\"ls\"}", "Bash")!["text"]!.GetValue<string>());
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
        var asked = reader.Ask("q1", "Bash", "{\"command\":\"rm -r build\",\"description\":\"clean\"}");
        var shown = asked.Events.Single()["question"]!;
        Assert.AreEqual(("q1", "permission", "Bash", "$ rm -r build\ndescription: clean"), (shown["id"]!.GetValue<string>(), shown["kind"]!.GetValue<string>(), shown["title"]!.GetValue<string>(), shown["text"]!.GetValue<string>()));
        // A second tool asks meanwhile: Console shows the first one first, and so does Chat.
        var second = reader.Ask("q2", "Write", "{\"file_path\":\"/work/a.txt\"}");
        Assert.AreEqual(0, second.Events.Count, "what is shown did not change");
        Assert.AreEqual("not_asked", Reason(reader.Answer("q2", "allow")), "only the question that is shown");
        Assert.AreEqual("invalid", Reason(reader.Answer("q1", "maybe", id: "a2")));

        var denied = reader.Answer("q1", "deny", id: "a3");
        Assert.AreEqual(0, denied.Results.Count, "what came of it is known later");
        Assert.AreEqual("q1", denied.Decisions.Single().Question);
        Assert.AreEqual("deny", denied.Decisions.Single().Decision["behavior"]!.GetValue<string>());
        Assert.IsNull(denied.Events.Single()["question"], "nothing to press until Console shows the next one");
        Assert.AreEqual("not_asked", Reason(reader.Answer("q1", "allow", id: "a4")), "nothing is answered twice");
        reader.Given("q1");
        var over = reader.Lines(Result("call-q1", failed: true, "reject"));
        Assert.AreEqual("answered", Status(over));
        Assert.AreEqual("q2", over.Events.Last()["question"]!["id"]!.GetValue<string>(), "the next question is shown");
        var allowed = reader.Answer("q2", "allow", id: "a5");
        Assert.AreEqual("allow", allowed.Decisions.Single().Decision["behavior"]!.GetValue<string>());
        Assert.IsNull(allowed.Decisions.Single().Decision["updatedInput"]);
        reader.Given("q2");
        Assert.AreEqual("answered", Status(reader.Hook("PostToolUse", "\"tool_name\":\"Write\",\"tool_use_id\":\"call-q2\"")));

        // One question with one choice: the answer is the option, given back with what was asked.
        const string questions = "\"questions\":[{\"question\":\"Which color?\",\"header\":\"Color\",\"multiSelect\":false,\"options\":[{\"label\":\"Red\",\"description\":\"warm\"},{\"label\":\"Blue\",\"description\":\"cool\"}]}]";
        var choice = reader.Ask("q3", "AskUserQuestion", "{" + questions + "}").Events.Last()["question"]!;
        Assert.AreEqual(("choice", "Color", "Which color?"), (choice["kind"]!.GetValue<string>(), choice["title"]!.GetValue<string>(), choice["text"]!.GetValue<string>()));
        CollectionAssert.AreEqual(new[] { "o0 Red warm", "o1 Blue cool" }, choice["options"]!.AsArray().Select(static option => $"{option!["id"]} {option["label"]} {option["description"]}").ToArray());
        Assert.AreEqual("invalid", Reason(reader.Answer("q3", "Blue", id: "a7")), "an option is named, not worded");
        var chosen = reader.Answer("q3", "o1", id: "a6").Decisions.Single().Decision;
        Assert.AreEqual("allow", chosen["behavior"]!.GetValue<string>());
        Assert.AreEqual("Blue", chosen["updatedInput"]!["answers"]!["Which color?"]!.GetValue<string>());
        Assert.AreEqual("Which color?", chosen["updatedInput"]!["questions"]![0]!["question"]!.GetValue<string>());

        // Several questions at once, several answers to one, or a plan to approve: answered in Console only.
        reader.Given("q3");
        reader.Looked(editor: false);
        reader.Looked(editor: true, ClaudeConversation.LooksAfterAnswer);
        foreach (var (tool, input) in new[] { ("AskUserQuestion", "{" + questions.Replace("\"multiSelect\":false", "\"multiSelect\":true") + "}"), ("AskUserQuestion", "{" + questions.Replace("Blue", "red ").Replace("Red", "red") + "}"), ("ExitPlanMode", "{\"plan\":\"p\"}") })
        {
            var console = reader.Ask("q9", tool, input).Events.Last();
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
        reader.Do(static (conversation, output) => conversation.End("console", null, output));
        Assert.IsFalse(reader.Send("/clear\nand more", id: "c5").Typed!.Enter);
        reader.Do(static (conversation, output) => conversation.End("console", null, output));
        var template = reader.Send("/quokka penguin", id: "c2");
        Assert.AreEqual(("/quokka penguin", true), (template.Typed!.Text, template.Typed.Enter));
        reader.Typed(template);
        Assert.AreEqual("delivered", Status(reader.Hook("UserPromptSubmit", "\"prompt\":\"/quokka penguin\"")));

        Assert.AreEqual("quokka", ClaudeConversation.CommandOf(" /quokka penguin "));
        Assert.AreEqual("plugin:run", ClaudeConversation.CommandOf("/plugin:run"));
        Assert.IsNull(ClaudeConversation.CommandOf("/usr/bin is a path"));
        // Claude Code runs a command whatever lines follow it.
        Assert.AreEqual("clear", ClaudeConversation.CommandOf("/clear\nand more"));
        Assert.IsNull(ClaudeConversation.CommandOf("and\n/clear"));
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
    [DataRow("<pasted_content id=\">\nis no opening", "<pasted_content id=\">\nis no opening")]
    [DataRow("a <pasted_content id=\"a\">\none\n</pasted_content id=\"a\">", "a <pasted_content id=\"a\">\none\n</pasted_content id=\"a\">")]
    [DataRow("<pasted_content id=\"1\">\none\n</pasted_content id=\"1\">\n\n<pasted_content id=\"2\">\ntwo\n</pasted_content id=\"2\">", "onetwo")]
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
