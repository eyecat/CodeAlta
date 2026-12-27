using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// What the host understands of the updates the server of a running Antigravity CLI streams for the conversation its
/// interface shows, given as Antigravity CLI 1.6.4 sends them.
/// </summary>
[TestClass]
public sealed class AntigravityConversationTests
{
    private const string Done = "CORTEX_STEP_STATUS_DONE", Generating = "CORTEX_STEP_STATUS_GENERATING", Waiting = "CORTEX_STEP_STATUS_WAITING";

    private sealed class Reader
    {
        private readonly AntigravityConversation _conversation;
        /// <summary>The clock: right before the steps of these tests were made.</summary>
        public long Now = At("2026-12-25T08:16:20.500Z");
        public HashSet<string> Commands { get; } = new(StringComparer.Ordinal);
        /// <summary>The trajectory the next updates name; by default the one of the conversation.</summary>
        public string? Trajectory;

        public Reader() => _conversation = new AntigravityConversation(() => Now);

        public AntigravityOutput Shown(string? conversation) => Do(output => _conversation.Shown(conversation, output));

        public AntigravityOutput Update(string conversation, bool running, params (int Index, JsonObject Step)[] steps)
        {
            // What the user says is said now, unless the step says when.
            steps = [.. steps.Select(step =>
            {
                var told = step.Step.DeepClone().AsObject();
                if (told["type"]!.GetValue<string>() == "CORTEX_STEP_TYPE_USER_INPUT" && told["metadata"] is null)
                    told["metadata"] = new JsonObject { ["createdAt"] = DateTimeOffset.FromUnixTimeMilliseconds(Now).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'471638Z'", System.Globalization.CultureInfo.InvariantCulture) };
                return (step.Index, told);
            })];
            var update = new JsonObject { ["conversationId"] = conversation, ["trajectoryId"] = Trajectory ?? "t-" + conversation, ["status"] = running ? "CASCADE_RUN_STATUS_RUNNING" : "CASCADE_RUN_STATUS_IDLE" };
            if (steps.Length > 0)
            {
                var indices = new JsonArray([.. steps.Select(static step => (JsonNode)step.Index)]);
                update["mainTrajectoryUpdate"] = new JsonObject { ["stepsUpdate"] = new JsonObject { ["indices"] = indices, ["steps"] = new JsonArray([.. steps.Select(static step => (JsonNode)step.Step.DeepClone())]) } };
            }
            return Read(new JsonObject { ["update"] = update }, (element, output) => _conversation.Update(conversation, element, output));
        }

        public AntigravityOutput Raw(string conversation, string message)
        {
            using var document = JsonDocument.Parse(message);
            return Do(output => _conversation.Update(conversation, document.RootElement, output));
        }

        public AntigravityOutput Send(string text, string id = "c1", long epoch = 1, bool pastes = true)
            => Read(new JsonObject { ["id"] = id, ["type"] = "send", ["epoch"] = epoch, ["text"] = text }, (element, output) => _conversation.Begin(element, pastes, Commands, output));

        public AntigravityOutput Answer(string question, string answer, string id = "a1", long epoch = 1)
            => Read(new JsonObject { ["id"] = id, ["type"] = "answer", ["epoch"] = epoch, ["question"] = question, ["answer"] = answer }, (element, output) => _conversation.Begin(element, true, Commands, output));

        public AntigravityOutput Branch(string id = "b1", long epoch = 1, int count = 100)
            => Read(new JsonObject { ["id"] = id, ["type"] = "branch", ["epoch"] = epoch, ["count"] = count }, (element, output) => _conversation.Begin(element, true, Commands, output));

        public AntigravityOutput Told(string state, string? conversation = "c1", bool pending = false, string file = "transcript.jsonl")
        {
            var told = new JsonObject { ["conversation_id"] = conversation ?? string.Empty, ["transcript_path"] = Path.Combine(Path.GetTempPath(), "brain", conversation ?? string.Empty, file), ["agent_state"] = state, ["version"] = "9.9.9" };
            if (pending) told["tool_confirmation_pending"] = true;
            return Read(told, _conversation.Told);
        }

        public AntigravityOutput Lines(bool record, params string[] lines) => Do(output => _conversation.Lines(lines, record, cut: false, output));

        public string? Transcript => _conversation.Transcript;

        /// <summary>The message on its way was pasted and Enter was pressed.</summary>
        public void Entered() => _conversation.Entered();

        public void Typed(AntigravityOutput sent)
        {
            Assert.IsTrue(sent.Typed!.ClaimPaste());
            _conversation.Entered();
        }

        /// <summary>The interface shows the message among those it keeps for later.</summary>
        public AntigravityOutput Queued() => Do(_conversation.Queued);

        public bool Answers(string command) => _conversation.Answers(command);

        public AntigravityOutput Answered(string command, string status) => Do(output => _conversation.Answered(command, status, output));

        public AntigravityOutput Reopen() => Do(_conversation.Reopen);

        public AntigravityOutput Doubted(bool doubted) => Do(output => _conversation.Doubted(doubted, output));

        public AntigravityOutput Covered(bool covered) => Do(output => _conversation.Covered(covered, output));

        public AntigravityOutput End(string status) => Do(output => _conversation.End(status, null, output));

        public AntigravityOutput Tick() => Do(_conversation.Tick);

        public AntigravityOutput Lost() => Do(_conversation.Lost);

        private static AntigravityOutput Do(Action<AntigravityOutput> act)
        {
            var output = new AntigravityOutput();
            act(output);
            return output;
        }

        private static AntigravityOutput Read(JsonObject json, Action<JsonElement, AntigravityOutput> read)
        {
            using var document = JsonDocument.Parse(json.ToJsonString());
            var output = new AntigravityOutput();
            read(document.RootElement, output);
            return output;
        }
    }

    private static long At(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    private static string[] Types(AntigravityOutput output) => [.. output.Events.Select(static item => item["type"]!.GetValue<string>())];

    private static string Status(AntigravityOutput output) => output.Results.Single().Result["status"]!.GetValue<string>();

    private static string? Reason(AntigravityOutput output) => output.Results.Single().Result["reason"]?.GetValue<string>();

    private static JsonObject User(string text)
        => new() { ["type"] = "CORTEX_STEP_TYPE_USER_INPUT", ["status"] = Done,
            ["userInput"] = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["text"] = text }), ["userResponse"] = text } };

    private static JsonObject Planner(string? text, string status)
    {
        var metadata = new JsonObject { ["createdAt"] = "2026-12-25T08:16:25.133088735Z" };
        if (status == Done) metadata["completedAt"] = "2026-12-25T08:16:26.155788718Z";
        return new JsonObject { ["type"] = "CORTEX_STEP_TYPE_PLANNER_RESPONSE", ["status"] = status, ["metadata"] = metadata, ["plannerResponse"] = text is null ? new JsonObject() : new JsonObject { ["response"] = text } };
    }

    private static JsonObject Tool(string status, string type = "CORTEX_STEP_TYPE_GENERIC", JsonObject? interaction = null, string name = "run_command", string arguments = "{\"CommandLine\":\"echo ok\",\"WaitMsBeforeAsync\":5000}", string call = "call-1")
    {
        var step = new JsonObject { ["type"] = type, ["status"] = status,
            ["metadata"] = new JsonObject { ["createdAt"] = "2026-12-25T08:18:44.805250855Z", ["toolCall"] = new JsonObject { ["id"] = call, ["name"] = name, ["argumentsJson"] = arguments } } };
        if (interaction is not null) step["requestedInteraction"] = interaction;
        return step;
    }

    private static JsonObject Permission() => new() { ["permission"] = new JsonObject { ["resource"] = new JsonObject { ["action"] = "command", ["target"] = "echo ok" } } };

    private static JsonObject Ask(int questions = 1)
    {
        var asked = new JsonArray();
        for (var index = 0; index < questions; index++)
            asked.Add(new JsonObject { ["question"] = "Pick one?", ["options"] = new JsonArray(new JsonObject { ["id"] = "o-red", ["text"] = "red" }, new JsonObject { ["id"] = "o-blue", ["text"] = "blue" }) });
        return new JsonObject { ["askQuestion"] = new JsonObject { ["questions"] = asked } };
    }

    private static Reader Open(params (int Index, JsonObject Step)[] record)
    {
        var reader = new Reader();
        reader.Shown("c1");
        reader.Update("c1", false, record);
        return reader;
    }

    [TestMethod]
    public void TheFirstUpdateIsTheRecordAndLaterStepsAreShownWhileWrittenThenRecorded()
    {
        var reader = new Reader();
        var opened = reader.Shown("c1");
        CollectionAssert.AreEqual(new[] { "open" }, Types(opened));
        Assert.AreEqual("c1", opened.Events[0]["sessionId"]!.GetValue<string>());
        // The record is asked for before the stream gave it: the answer waits for the first update.
        Assert.AreEqual(0, reader.Branch().Results.Count);
        var first = reader.Update("c1", false, (0, User("Tell me")), (1, Planner("Earlier answer.", Done)));
        Assert.AreEqual(0, first.Events.Count);
        var record = first.Results.Single().Result;
        Assert.AreEqual("ok", record["status"]!.GetValue<string>());
        Assert.AreEqual(2, record["entries"]!.AsArray().Count);
        Assert.AreEqual("s0", record["entries"]![0]!["id"]!.GetValue<string>());
        Assert.IsFalse(record["more"]!.GetValue<bool>());

        // The text of a step that is being written is told whole each time.
        var started = reader.Update("c1", true, (2, User("Again")), (3, Planner("One", Generating)));
        CollectionAssert.AreEqual(new[] { "message_start", "recorded", "state" }, Types(started));
        var live = started.Events[0]["live"]!.GetValue<long>();
        Assert.AreEqual("user", started.Events[1]["entries"]![0]!["role"]!.GetValue<string>());
        Assert.IsTrue(started.Events[2]["busy"]!.GetValue<bool>());
        var more = reader.Update("c1", true, (3, Planner("One two", Generating)));
        CollectionAssert.AreEqual(new[] { "message_update" }, Types(more));
        Assert.AreEqual("One two", more.Events[0]["text"]!.GetValue<string>());
        var done = reader.Update("c1", false, (3, Planner("One two three", Done)));
        CollectionAssert.AreEqual(new[] { "recorded", "state" }, Types(done));
        var entry = done.Events[0]["entries"]![0]!;
        Assert.AreEqual(live, entry["live"]!.GetValue<long>());
        Assert.AreEqual("One two three", entry["text"]!.GetValue<string>());
        Assert.AreEqual("2026-12-25T08:16:26.155788718Z", entry["timestamp"]!.GetValue<string>());
        // A step that is told again once recorded is not recorded twice.
        Assert.AreEqual(0, reader.Update("c1", false, (3, Planner("One two three", Done))).Events.Count);
        Assert.AreEqual(1, reader.Branch(count: 1).Results.Single().Result["entries"]!.AsArray().Count);
        Assert.IsTrue(reader.Branch(count: 1).Results.Single().Result["more"]!.GetValue<bool>());
    }

    [TestMethod]
    public void AnAnswerThatEndsWithoutTextIsWithdrawnAndAToolIsShownThenRecordedWithItsResult()
    {
        var reader = Open();
        var live = reader.Update("c1", true, (0, User("Run it")), (1, Planner("Let me", Generating))).Events[0]["live"]!.GetValue<long>();
        var ended = reader.Update("c1", true, (1, Planner(null, Done)));
        CollectionAssert.AreEqual(new[] { "message_discard" }, Types(ended));
        Assert.AreEqual(live, ended.Events[0]["live"]!.GetValue<long>());

        var running = reader.Update("c1", true, (2, Tool("CORTEX_STEP_STATUS_RUNNING")));
        CollectionAssert.AreEqual(new[] { "tool_start" }, Types(running));
        Assert.AreEqual("echo ok", running.Events[0]["args"]!.GetValue<string>());
        var finished = Tool(Done, "CORTEX_STEP_TYPE_RUN_COMMAND");
        finished["runCommand"] = new JsonObject { ["commandLine"] = "echo ok", ["combinedOutput"] = new JsonObject { ["full"] = "ok\r\n" } };
        var recorded = reader.Update("c1", true, (2, finished)).Events.Single()["entries"]![0]!;
        Assert.AreEqual("toolResult", recorded["role"]!.GetValue<string>());
        Assert.AreEqual("call-1", recorded["toolCallId"]!.GetValue<string>());
        Assert.AreEqual("echo ok\nok", recorded["text"]!.GetValue<string>());
        Assert.IsFalse(recorded["isError"]!.GetValue<bool>());
    }

    [TestMethod]
    public void BeforeItsFirstPromptChatCanWriteAndTheConversationThatAppearsIsTheSameOne()
    {
        var reader = new Reader();
        var opened = reader.Shown(null);
        CollectionAssert.AreEqual(new[] { "open" }, Types(opened));
        Assert.AreEqual("ok", Status(reader.Branch()));
        reader.Send("hello");
        reader.Entered();
        // The conversation the prompt made is published as what it is, and the message is still waited for.
        var appeared = reader.Shown("c1");
        CollectionAssert.AreEqual(new[] { "open" }, Types(appeared));
        Assert.AreEqual(("c1", 2L), (appeared.Events[0]["sessionId"]!.GetValue<string>(), appeared.Events[0]["epoch"]!.GetValue<long>()));
        Assert.AreEqual(0, appeared.Results.Count);
        var first = reader.Update("c1", true, (0, User("hello")));
        Assert.AreEqual("delivered", Status(first));
    }

    [TestMethod]
    public void AConversationThatIsResumedBeforeTheFirstPromptIsNotTheOneADraftWasWrittenFor()
    {
        var reader = new Reader();
        reader.Shown(null);
        reader.Send("hello");
        var resumed = reader.Shown("old");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(resumed));
        Assert.AreEqual(("refused", "stale"), (Status(resumed), Reason(resumed)), "nothing was typed yet");
        Assert.AreEqual("stale", Reason(reader.Send("hello", id: "c2")));
    }

    [TestMethod]
    public void AConversationThatWasCompactedIsAnotherOneForADraft()
    {
        var reader = Open((0, User("Before")), (1, Planner("Answer.", Done)));
        var compacted = reader.Update("c1", false, (2, new JsonObject { ["type"] = "CORTEX_STEP_TYPE_CHECKPOINT", ["status"] = Done }));
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(compacted));
        Assert.AreEqual("c1", compacted.Events[1]["sessionId"]!.GetValue<string>());
        Assert.AreEqual("stale", Reason(reader.Send("hello")));
        Assert.AreEqual(2, reader.Branch(epoch: 2).Results.Single().Result["entries"]!.AsArray().Count, "what was said stays to be read");
        Assert.AreEqual(0, reader.Update("c1", false, (2, new JsonObject { ["type"] = "CORTEX_STEP_TYPE_CHECKPOINT", ["status"] = Done })).Events.Count, "told again, it is the same one");
        // One that is found in the record happened before.
        Assert.AreEqual(1, Open((0, new JsonObject { ["type"] = "CORTEX_STEP_TYPE_CHECKPOINT", ["status"] = Done })).Send("hello").Typed is null ? 0 : 1);

        var documented = new Reader();
        documented.Told("idle");
        documented.Branch();
        documented.Lines(record: true, Request(0, "Before"));
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(documented.Lines(record: false, Line(1, "CHECKPOINT", "summary"))));
    }

    [TestMethod]
    public void AConversationThatIsReadAgainFromTheStartKeepsNothingOfWhatWasRead()
    {
        var reader = Open((0, User("Before")), (1, Planner("Undone.", Done)));
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(reader.Reopen()));
        Assert.AreEqual(0, reader.Branch(epoch: 2).Results.Count);
        var record = reader.Update("c1", false, (0, User("Before"))).Results.Single().Result["entries"]!.AsArray();
        Assert.AreEqual(1, record.Count);
    }

    [TestMethod]
    public void AMessageIsPastedThenDeliveredByItsStepOrQueuedWhileTheAgentWorks()
    {
        var reader = Open((0, User("Before")));
        // Nothing of a message ends the paste or presses a key, and nothing is left out of one.
        foreach (var text in new[] { "two\nlines\u001b[201~", "\u0001/model" }) Assert.AreEqual("control_characters", Reason(reader.Send(text)));
        var sent = reader.Send("two\nlines");
        Assert.AreEqual(("\u001b[200~two\rlines\u001b[201~", true), (sent.Typed!.Paste, sent.Typed.Enter));
        Assert.AreEqual(0, sent.Results.Count);
        Assert.AreEqual("busy", Reason(reader.Send("another", id: "c2")));
        // The same words sent in Console before Enter was pressed here are not this message.
        Assert.AreEqual(0, reader.Update("c1", false, (1, User("two\nlines"))).Results.Count);
        reader.Entered();
        // An earlier step with the same text is not this message.
        Assert.AreEqual(0, reader.Update("c1", false, (0, User("two\nlines"))).Results.Count);
        Assert.AreEqual(0, reader.Update("c1", false, (2, User("two lines"))).Results.Count, "other words");
        var delivered = reader.Update("c1", true, (3, User("two\nlines")));
        Assert.AreEqual(("c1", "delivered"), (delivered.Results.Single().Command, Status(delivered)));

        // While it works, the interface keeps the message for later and shows no step: it says so in its list.
        Assert.AreEqual(0, reader.Send("later", id: "c3").Results.Count);
        Assert.AreEqual(0, reader.Queued().Results.Count, "one that was there before Enter is another one");
        reader.Entered();
        Assert.AreEqual(0, reader.Update("c1", true).Results.Count);
        var queued = reader.Queued();
        Assert.AreEqual(("c3", "queued"), (queued.Results.Single().Command, Status(queued)));
    }

    [TestMethod]
    public void AMessageThatShowsNoStepIsUncertainAndOneTheTerminalCannotTakeIsRefused()
    {
        var reader = Open();
        Assert.AreEqual("not_ready", Reason(reader.Send("hello", pastes: false)));
        Assert.AreEqual("empty", Reason(reader.Send("  ")));
        Assert.AreEqual("stale", Reason(reader.Send("hello", epoch: 7)));
        reader.Send("hello");
        reader.Entered();
        reader.Now += TypedMessage.Patience;
        Assert.AreEqual(0, reader.Tick().Results.Count);
        reader.Now += 1;
        var late = reader.Tick();
        Assert.AreEqual(("uncertain", "not_confirmed"), (Status(late), Reason(late)));
        // It is let go of: a step that comes later answers nothing.
        Assert.AreEqual(0, reader.Update("c1", true, (0, User("hello"))).Results.Count);
    }

    [TestMethod]
    public void ACommandTheAgentListsIsSentAndOneOfItsInterfaceIsPutInConsoleUnsent()
    {
        var reader = Open();
        reader.Commands.Add("plan");
        var console = reader.Send("/model");
        Assert.AreEqual((0, "/model", false), (console.Results.Count, console.Typed!.Text, console.Typed.Enter));
        Assert.AreEqual("console", Status(reader.End("console")));

        var sent = reader.Send("/plan tidy", id: "c2");
        Assert.AreEqual(("/plan tidy", true), (sent.Typed!.Text, sent.Typed.Enter));
        reader.Entered();
        // That the agent works, or that something else was said, is not that it took this one.
        Assert.AreEqual(0, reader.Update("c1", true, (0, User("/other"))).Results.Count);
        var started = reader.Update("c1", true, (1, User("/plan tidy")));
        Assert.AreEqual(("c2", "delivered"), (started.Results.Single().Command, Status(started)));
    }

    [TestMethod]
    public void APermissionIsAskedInChatAndAnsweredWithExactlyWhatTheAgentExpects()
    {
        var reader = Open();
        var asked = reader.Update("c1", true, (0, User("Run it")), (1, Tool(Waiting, interaction: Permission())));
        var state = asked.Events.Last();
        Assert.AreEqual("state", state["type"]!.GetValue<string>());
        Assert.IsTrue(state["asking"]!.GetValue<bool>());
        var question = state["question"]!["id"]!.GetValue<string>();
        Assert.AreEqual("permission", state["question"]!["kind"]!.GetValue<string>());
        Assert.AreEqual("run_command", state["question"]!["title"]!.GetValue<string>());
        Assert.AreEqual("$ echo ok\nWaitMsBeforeAsync: 5000", state["question"]!["text"]!.GetValue<string>(), "everything the call is given");

        Assert.AreEqual("asking", Reason(reader.Send("hello")));
        Assert.AreEqual("not_asked", Reason(reader.Answer("s9", "allow")));
        Assert.AreEqual("invalid", Reason(reader.Answer(question, "maybe")));
        var allowed = reader.Answer(question, "allow");
        Assert.AreEqual(0, allowed.Results.Count);
        Assert.AreEqual("{\"cascadeId\":\"c1\",\"interaction\":{\"trajectoryId\":\"t-c1\",\"stepIndex\":1,\"permission\":{\"allow\":true}}}", allowed.Interactions.Single().Interaction.ToJsonString());
        // One answer: a second one is given to nothing.
        Assert.IsNull(allowed.Events.Single()["question"]);
        Assert.AreEqual("not_asked", Reason(reader.Answer(question, "deny", id: "a2")));
        // Only the server turning it down makes it a question again.
        var refused = reader.Answered("a1", "refused");
        Assert.AreEqual(question, refused.Events.Single()["question"]!["id"]!.GetValue<string>());
        var denied = reader.Answer(question, "deny").Interactions.Single().Interaction["interaction"]!["permission"]!;
        Assert.IsFalse(denied["allow"]!.GetValue<bool>());

        // The same step told again asks nothing new; another call in its place is another question.
        Assert.AreEqual(0, reader.Update("c1", true, (1, Tool(Waiting, interaction: Permission()))).Events.Count);
        var replaced = reader.Update("c1", true, (1, Tool(Waiting, interaction: Permission(), arguments: "{\"CommandLine\":\"rm -r .\"}", call: "call-2"))).Events.Single()["question"]!;
        Assert.AreNotEqual(question, replaced["id"]!.GetValue<string>());
        Assert.AreEqual("not_asked", Reason(reader.Answer(question, "allow", id: "a3")));

        // The step that stops waiting is no longer a question, whoever answered it.
        var failed = reader.Update("c1", true, (1, Tool("CORTEX_STEP_STATUS_ERROR", "CORTEX_STEP_TYPE_RUN_COMMAND")));
        CollectionAssert.AreEqual(new[] { "recorded", "state" }, Types(failed));
        Assert.IsTrue(failed.Events[0]["entries"]![0]!["isError"]!.GetValue<bool>());
        Assert.IsFalse(failed.Events[1]["asking"]!.GetValue<bool>());
        Assert.AreEqual("not_asked", Reason(reader.Answer(replaced["id"]!.GetValue<string>(), "allow")));
    }

    [TestMethod]
    public void AQuestionWithOneChoiceIsAnsweredByItsOptionAndAnyOtherStaysInConsole()
    {
        var reader = Open();
        var asked = reader.Update("c1", true, (0, Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", Ask(), "ask_question", "{}")));
        var question = asked.Events.Last()["question"]!;
        Assert.AreEqual("choice", question["kind"]!.GetValue<string>());
        Assert.AreEqual("Pick one?", question["text"]!.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "o0:red", "o1:blue" }, question["options"]!.AsArray().Select(static option => option!["id"]!.GetValue<string>() + ":" + option["label"]!.GetValue<string>()).ToArray());
        var named = question["id"]!.GetValue<string>();
        Assert.AreEqual("invalid", Reason(reader.Answer(named, "blue")));
        var answered = reader.Answer(named, "o1").Interactions.Single().Interaction["interaction"]!;
        Assert.AreEqual(0, answered["stepIndex"]!.GetValue<int>());
        Assert.AreEqual("{\"responses\":[{\"question\":\"Pick one?\",\"selectedOptionIds\":[\"o-blue\"]}]}", answered["askQuestion"]!.ToJsonString());

        // Two questions at once are not something one answer settles: Chat says it asks, and shows nothing to press.
        var other = Open();
        var several = other.Update("c1", true, (0, Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", Ask(2), "ask_question", "{}"))).Events.Last();
        Assert.IsTrue(several["asking"]!.GetValue<bool>());
        Assert.IsNull(several["question"]);
        Assert.AreEqual("not_asked", Reason(other.Answer("s0", "blue")));
    }

    // What a step says it took, as Antigravity CLI 1.6.4 says it: what was asked, and the answer with its address. A
    // field that is 0 is left out.
    private static JsonObject Took(JsonObject response, JsonObject? request = null, string trajectory = "t-c1", int index = 0)
    {
        var given = response.DeepClone().AsObject();
        given["trajectoryId"] = trajectory;
        if (index != 0) given["stepIndex"] = index;
        return new JsonObject { ["request"] = (request ?? Permission()).DeepClone(), ["response"] = given };
    }

    private static JsonObject Answered(JsonObject response, string status = Done)
    {
        var step = Tool(status, "CORTEX_STEP_TYPE_RUN_COMMAND");
        step["completedInteractions"] = new JsonArray(Took(response));
        return step;
    }

    [TestMethod]
    [DataRow("allow", true, "answered", null)]
    [DataRow("allow", false, "refused", "answered_in_console")]
    [DataRow("deny", false, "answered", null)]
    [DataRow("deny", true, "refused", "answered_in_console")]
    public void WhatBecameOfAnAnswerIsWhatItsStepSaysNotThatTheServerTookIt(string answer, bool allowed, string status, string? reason)
    {
        // Either can be told first.
        foreach (var stepFirst in new[] { false, true })
        {
            var reader = Open();
            var question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
            Assert.IsTrue(reader.Answer(question, answer).Interactions.Count == 1 && reader.Answers("a1"));
            var response = new JsonObject { ["permission"] = allowed ? new JsonObject { ["allow"] = true } : new JsonObject() };
            var first = stepFirst ? reader.Update("c1", true, (0, Answered(response))) : reader.Answered("a1", "taken");
            Assert.AreEqual(0, first.Results.Count);
            Assert.AreEqual(!stepFirst, reader.Answers("a1"), "a step that asks no more is not answered");
            var last = stepFirst ? reader.Answered("a1", "taken") : reader.Update("c1", true, (0, Answered(response)));
            Assert.AreEqual((status, reason), (Status(last), Reason(last)));
        }
        // The server took it, and the step goes on asking.
        var stuck = Open();
        var asked = stuck.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        stuck.Answer(asked, answer);
        stuck.Answered("a1", "taken");
        stuck.Now += TypedMessage.Patience + 1;
        var late = stuck.Tick();
        Assert.AreEqual(("uncertain", "not_confirmed"), (Status(late), Reason(late)));
        Assert.AreEqual(0, stuck.Tick().Results.Count, "it is said once");
        Assert.AreEqual("not_asked", Reason(stuck.Answer(asked, answer, id: "a2")));
    }

    [TestMethod]
    public void AQuestionIsNotAnsweredASecondTimeAfterTheStreamStartedAgain()
    {
        var reader = Open();
        var question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        reader.Answer(question, "allow");
        Assert.AreEqual("uncertain", Status(reader.Answered("a1", "uncertain")));
        reader.Lost();
        reader.Reopen();
        // The same step, with its fields in another order.
        var again = Tool(Waiting, interaction: new JsonObject { ["permission"] = new JsonObject { ["resource"] = new JsonObject { ["target"] = "echo ok", ["action"] = "command" } } });
        var state = reader.Update("c1", true, (0, again)).Events.Last();
        Assert.IsTrue(state["asking"]!.GetValue<bool>());
        Assert.IsNull(state["question"], "there is nothing to press for what may have been answered");
        foreach (var id in new[] { question, "s0-2" }) Assert.AreEqual(0, reader.Answer(id, "allow", id: "a2", epoch: 3).Interactions.Count + reader.Answer(id, "allow", id: "a2", epoch: 2).Interactions.Count);

        // Nor when what the call is given is written in another way, once it waited no more, or after the step said nothing of it.
        reader.Update("c1", true, (0, Tool("CORTEX_STEP_STATUS_RUNNING")));
        var spaced = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission(), arguments: "{ \"WaitMsBeforeAsync\": 5000, \"CommandLine\": \"echo ok\" }"))).Events.Last();
        Assert.IsTrue(spaced["asking"]!.GetValue<bool>());
        Assert.IsNull(spaced["question"]);
        // The step took an answer and asks the same again: that is another question.
        var second = Tool(Waiting, interaction: Permission());
        second["completedInteractions"] = new JsonArray(Took(new JsonObject()));
        Assert.IsNotNull(reader.Update("c1", true, (0, second)).Events.Last()["question"]);

        // Another call in the same place is another question.
        var other = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission(), arguments: "{\"CommandLine\":\"rm -r .\"}", call: "call-2"))).Events.Last();
        Assert.IsNotNull(other["question"]);
    }

    [TestMethod]
    [DataRow("described", "{\"CommandLine\":\"echo ok\",\"WaitMsBeforeAsync\":5000}")]
    [DataRow(null, "{\"CommandLine\":\"echo ok\",\"WaitMsBeforeAsync\":5000.0}")]
    public void AnAnswerThatMayHaveArrivedIsNotGivenAgainHoweverItsQuestionIsWorded(string? description, string arguments)
    {
        foreach (var reopened in new[] { false, true })
        {
            var reader = Open();
            var question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
            Assert.AreEqual(1, reader.Answer(question, "allow").Interactions.Count);
            reader.Answered("a1", "uncertain");
            if (reopened) reader.Reopen();
            var interaction = Permission();
            if (description is not null) interaction["permission"]!["actionDescription"] = description;
            reader.Update("c1", true, (0, Tool(Waiting, interaction: interaction, arguments: arguments)));
            foreach (var id in Enumerable.Range(1, 4).Select(static number => "s0-" + number))
                foreach (var epoch in new[] { 1, 2 }) Assert.AreEqual(0, reader.Answer(id, "allow", id: "a2", epoch: epoch).Interactions.Count, id);
        }
    }

    [TestMethod]
    public void AQuestionWhoseCallWasGivenSomethingElseIsAskedAnew()
    {
        var reader = Open();
        string? Shown(string arguments) => reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission(), name: "custom", arguments: arguments))).Events.LastOrDefault()?["question"]?["id"]?.GetValue<string>();
        var text = Shown("{\"argumentsJson\":\"true\"}");
        var value = Shown("{\"argumentsJson\":true}");
        Assert.IsTrue(text is not null && value is not null && text != value, "a text and a value are not the same");
        Assert.AreEqual("not_asked", Reason(reader.Answer(text!, "allow")));
        Assert.AreEqual(1, reader.Answer(value!, "allow", id: "a2").Interactions.Count);
    }

    private static JsonObject Completed(string status, params JsonObject[] responses)
    {
        var step = Tool(status, "CORTEX_STEP_TYPE_RUN_COMMAND", status == Waiting ? Permission() : null);
        step["completedInteractions"] = new JsonArray([.. responses.Select(static response => (JsonNode)Took(response))]);
        return step;
    }

    [TestMethod]
    [DataRow("same", "answered")]
    [DataRow("reordered", "answered")]
    [DataRow("request", "uncertain")]
    [DataRow("no request", "uncertain")]
    [DataRow("trajectory", "uncertain")]
    [DataRow("index", "uncertain")]
    [DataRow("no index", "uncertain")]
    [DataRow("call", "uncertain")]
    [DataRow("no call", "uncertain")]
    public void WhatAStepTookIsOfAnAnswerOnlyWhenItIsAboutTheSameCallRequestAndPlace(string differs, string status)
    {
        foreach (var stepFirst in new[] { false, true })
        {
            var reader = Open();
            var question = reader.Update("c1", true, (3, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
            reader.Answer(question, "allow");
            var request = Permission();
            if (differs == "request") request["permission"]!["resource"]!["target"] = "rm file";
            if (differs == "reordered") request = new JsonObject { ["permission"] = new JsonObject { ["resource"] = new JsonObject { ["target"] = "echo ok", ["action"] = "command" } } };
            var took = Took(new JsonObject { ["permission"] = new JsonObject { ["allow"] = true } }, request, differs == "trajectory" ? "t-other" : "t-c1", differs switch { "index" => 2, "no index" => 0, _ => 3 });
            if (differs == "no request") took.Remove("request");
            var step = Tool(Done, "CORTEX_STEP_TYPE_RUN_COMMAND", call: differs == "call" ? "call-2" : "call-1");
            if (differs == "no call") step["metadata"]!.AsObject().Remove("toolCall");
            step["completedInteractions"] = new JsonArray(took);
            if (stepFirst) reader.Update("c1", true, (3, step));
            else reader.Answered("a1", "taken");
            Assert.AreEqual(status, Status(stepFirst ? reader.Answered("a1", "taken") : reader.Update("c1", true, (3, step))));
        }
    }

    [TestMethod]
    [DataRow("command")]
    [DataRow("description")]
    [DataRow("source")]
    [DataRow("no call")]
    [DataRow("call")]
    public void AnAnswerThatDidNotLeaveYetIsNotGivenToAQuestionThatChanged(string change)
    {
        var reader = Open();
        var question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        Assert.AreEqual(1, reader.Answer(question, "allow").Interactions.Count);
        Assert.IsTrue(reader.Answers("a1"));
        var interaction = Permission();
        if (change == "description") interaction["permission"]!["actionDescription"] = "deletes a file";
        var step = Tool(Waiting, interaction: interaction, arguments: change == "command" ? "{\"CommandLine\":\"rm file\"}" : "{\"CommandLine\":\"echo ok\",\"WaitMsBeforeAsync\":5000}", call: change == "call" ? "call-2" : "call-1");
        if (change == "source") step["metadata"]!["sourceTrajectoryStepInfo"] = new JsonObject { ["trajectoryId"] = "t-other" };
        if (change == "no call") step["metadata"]!["toolCall"]!.AsObject().Remove("id");
        var again = reader.Update("c1", true, (0, step));
        Assert.IsFalse(reader.Answers("a1"), "it must not leave");
        // It did not leave: what is asked now can be answered by who reads it, when Chat can answer it at all.
        var refused = reader.Answered("a1", "refused");
        Assert.AreEqual(("refused", "not_answered"), (Status(refused), Reason(refused)));
        var offered = (refused.Events.LastOrDefault() ?? again.Events.Last())["question"];
        Assert.AreEqual(change is not ("source" or "no call"), offered is not null);
        if (offered is not null) Assert.AreNotEqual(question, offered["id"]!.GetValue<string>());
        // The first question that comes back has to be read again too.
        reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission())));
        Assert.AreEqual("not_asked", Reason(reader.Answer(question, "allow", id: "a2")));
    }

    [TestMethod]
    public void AQuestionWhoseCallHasNoNameIsLeftToConsole()
    {
        var reader = Open();
        var nameless = Tool(Waiting, interaction: Permission());
        nameless["metadata"]!["toolCall"]!.AsObject().Remove("id");
        var asked = reader.Update("c1", true, (0, nameless)).Events.Last();
        Assert.AreEqual((true, true), (asked["asking"]!.GetValue<bool>(), asked["question"] is null));
        Assert.AreEqual("not_asked", Reason(reader.Answer("s0-1", "allow")));
        // Once it has one it is answered once, also when the name is left out and told again.
        var question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        Assert.AreEqual(1, reader.Answer(question, "allow").Interactions.Count);
        reader.Answered("a1", "uncertain");
        foreach (var step in new[] { nameless, Tool(Waiting, interaction: Permission()) })
        {
            reader.Update("c1", true, (0, step));
            foreach (var number in Enumerable.Range(1, 5)) Assert.AreEqual(0, reader.Answer("s0-" + number, "allow", id: "a2").Interactions.Count);
        }
    }

    [TestMethod]
    public void AQuestionThatIsNoTextIsLeftToConsoleAndTheOnesAfterItAreRead()
    {
        foreach (var bad in new[] { "\uFFFE", "\uFDD0" })
        {
            var reader = Open();
            var ask = Ask();
            ask["askQuestion"]!["questions"]![0]!["options"]![1]!["text"] = bad;
            var asked = reader.Update("c1", true, (0, Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", ask, "ask_question", "{}"))).Events.Last();
            Assert.IsTrue(asked["asking"]!.GetValue<bool>());
            Assert.AreEqual("asking", Reason(reader.Send("hello")));
            Assert.IsNotNull(reader.Update("c1", true, (0, Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", Ask(), "ask_question", "{}", call: "call-2"))).Events.Last()["question"]);
        }
        // Half of a letter is no text at all.
        var half = Open();
        var broken = Ask();
        broken["askQuestion"]!["questions"]![0]!["options"]![1]!["text"] = "HALF";
        var told = half.Raw("c1", "{\"update\":{\"trajectoryId\":\"t-c1\",\"status\":\"CASCADE_RUN_STATUS_RUNNING\",\"mainTrajectoryUpdate\":{\"stepsUpdate\":{\"indices\":[0],\"steps\":["
            + Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", broken, "ask_question", "{}").ToJsonString().Replace("HALF", "\\ud800", StringComparison.Ordinal) + "]}}}}").Events.Last();
        Assert.AreEqual((true, true), (told["asking"]!.GetValue<bool>(), told["question"] is null));
    }

    [TestMethod]
    [DataRow("none", "uncertain", "not_confirmed")]
    [DataRow("other", "uncertain", "not_confirmed")]
    [DataRow("same", "answered", null)]
    [DataRow("opposite", "refused", "answered_in_console")]
    public void OnlyWhatAStepTookAfterItAskedSaysWhatBecameOfAnAnswer(string then, string status, string? reason)
    {
        var allowed = new JsonObject { ["permission"] = new JsonObject { ["allow"] = true } };
        var last = then switch { "none" => null, "other" => new JsonObject { ["askQuestion"] = new JsonObject() }, "same" => allowed, _ => new JsonObject { ["permission"] = new JsonObject() } };
        foreach (var stepFirst in new[] { false, true })
        {
            var reader = Open();
            // The step was allowed something before, and asks again.
            var question = reader.Update("c1", true, (0, Completed(Waiting, allowed))).Events.Last()["question"]!["id"]!.GetValue<string>();
            reader.Answer(question, "allow");
            var step = last is null ? Completed("CORTEX_STEP_STATUS_CANCELED", allowed) : Completed(Done, allowed, last);
            var first = stepFirst ? reader.Update("c1", true, (0, step)) : reader.Answered("a1", "taken");
            Assert.AreEqual(0, first.Results.Count);
            var end = stepFirst ? reader.Answered("a1", "taken") : reader.Update("c1", true, (0, step));
            Assert.AreEqual((status, reason), (Status(end), Reason(end)));
        }
    }

    [TestMethod]
    [DataRow("Pick one?", "o-blue", "answered")]
    [DataRow("Pick one?", "o-red", "refused")]
    [DataRow("Pick two?", "o-blue", "uncertain")]
    public void AChoiceIsAnsweredByTheOptionOfItsOwnQuestion(string about, string option, string status)
    {
        var reader = Open();
        var question = reader.Update("c1", true, (0, Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", Ask(), "ask_question", "{}"))).Events.Last()["question"]!["id"]!.GetValue<string>();
        reader.Answer(question, "o1");
        reader.Answered("a1", "taken");
        var response = new JsonObject { ["askQuestion"] = new JsonObject { ["responses"] = new JsonArray(new JsonObject { ["question"] = about, ["selectedOptionIds"] = new JsonArray(option) }) } };
        var done = Tool(Done, "CORTEX_STEP_TYPE_ASK_QUESTION", name: "ask_question", arguments: "{}");
        done["completedInteractions"] = new JsonArray(Took(response, Ask()));
        Assert.AreEqual(status, Status(reader.Update("c1", true, (0, done))));
    }

    [TestMethod]
    public void AfterAsManyAnswersAsAreRememberedQuestionsAreConsoles()
    {
        var reader = Open();
        JsonNode? question = null;
        for (var number = 0; number <= AntigravityConversation.MaximumAnswers; number++)
        {
            question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission(), call: "call-" + number))).Events.Last()["question"];
            Assert.AreEqual(number < AntigravityConversation.MaximumAnswers, question is not null, "question " + number);
            if (question is null) break;
            reader.Answer(question["id"]!.GetValue<string>(), "allow", id: "a" + number);
            reader.Answered("a" + number, "uncertain");
        }
        Assert.IsNull(question, "one that is forgotten could be answered twice");
        // None that was answered is offered again, also in another conversation and back.
        reader.Shown("c2");
        reader.Shown("c1");
        Assert.IsNull(reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission(), call: "call-0"))).Events.Last()["question"]);
    }

    [TestMethod]
    public void NothingIsSentOrAnsweredWhileTheProgramSaysThatItShowsSomethingElse()
    {
        var reader = Open((0, User("Before")));
        reader.Send("hello");
        Assert.AreEqual("changing", Reason(reader.Doubted(true)));
        Assert.AreEqual("changing", Reason(reader.Send("hello", id: "c2")));
        var question = reader.Update("c1", true, (1, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        Assert.AreEqual("changing", Reason(reader.Answer(question, "allow")));
        reader.Doubted(false);
        Assert.AreEqual(1, reader.Answer(question, "allow").Interactions.Count);
        reader.Doubted(true);
        Assert.IsFalse(reader.Answers("a1"), "it did not leave yet");
    }

    [TestMethod]
    public void WordsFromLongAgoInARecordThatIsFoundLateDeliverNothing()
    {
        var reader = new Reader { Now = At("2026-12-25T08:50:01.900Z") };
        reader.Told("idle");
        reader.Lines(record: true);
        reader.Send("hello");
        reader.Entered();
        Assert.AreEqual(0, reader.Lines(record: false, Request(0, "hello").Replace("2026-12-25T08:50:01Z", "2000-01-01T00:00:00Z", StringComparison.Ordinal)).Results.Count);
        Assert.AreEqual(0, reader.Lines(record: false, Request(1, "hello").Replace("\"created_at\"", "\"other\"", StringComparison.Ordinal)).Results.Count, "it does not say when");
        Assert.AreEqual("delivered", Status(reader.Lines(record: false, Request(2, "hello"))), "the times are of whole seconds");
    }

    [TestMethod]
    [DataRow("2026-12-25T08:50:01.180Z", false, DisplayName = "720 ms before Enter")]
    [DataRow("2026-12-25T08:50:00.400Z", false, DisplayName = "A second and a half before it")]
    [DataRow("2026-12-25T08:50:00Z", false, DisplayName = "The whole second before it")]
    [DataRow("2026-12-26T08:50:01.900Z", false, DisplayName = "A day after it")]
    [DataRow("2026-12-25T08:50:01.900Z", true, DisplayName = "With Enter")]
    [DataRow("2026-12-25T08:50:02.400Z", true, DisplayName = "Right after it")]
    [DataRow("2026-12-25T08:50:01Z", true, DisplayName = "The whole second of it")]
    [DataRow("2026-12-25T09:50:01.950+01:00", true, DisplayName = "In another zone")]
    [DataRow("2026-12-25T08:50:01.000000123Z", false, DisplayName = "Not a whole second")]
    [DataRow("2026-12-25T08:50:01.000Z", false, DisplayName = "A whole second said to the millisecond")]
    [DataRow("2026-12-25T08:50:02.401Z", false, DisplayName = "Still to come")]
    [DataRow("yesterday", false, DisplayName = "No time")]
    [DataRow("2026-13-45T08:50:01Z", false, DisplayName = "No date")]
    [DataRow("08:50:02", false, DisplayName = "No day")]
    [DataRow("", false, DisplayName = "Nothing")]
    public void AMessageIsTheOneOfChatOnlyWhenItWasSaidOnceEnterWasPressed(string at, bool delivered)
    {
        // A file that is found late, one that was read before, and the stream of the server.
        foreach (var way in new[] { "late", "known", "stream" })
        {
            var reader = new Reader { Now = At("2026-12-25T08:50:01.900Z") };
            if (way == "stream")
            {
                reader.Shown("c1");
                reader.Update("c1", false, (0, User("Before")));
            }
            else
            {
                reader.Told("idle");
                reader.Lines(record: true, way == "known" ? [Request(0, "Before")] : []);
            }
            reader.Typed(reader.Send("hello"));
            reader.Now += 500;
            var step = User("hello");
            step["metadata"] = new JsonObject { ["createdAt"] = at };
            var said = way == "stream" ? reader.Update("c1", true, (1, step))
                : reader.Lines(record: false, Request(1, "hello").Replace("\"created_at\":\"2026-12-25T08:50:01Z\"", "\"created_at\":\"" + at + "\"", StringComparison.Ordinal));
            Assert.AreEqual(delivered ? "delivered" : null, said.Results.Count == 0 ? null : Status(said), way);
        }
    }

    [TestMethod]
    [DataRow("{\"step_index\":null}", false)]
    [DataRow("{\"step_index\":-1,\"type\":\"USER_INPUT\"}", false)]
    [DataRow("{\"step_index\":\"0\",\"type\":\"USER_INPUT\"}", false)]
    [DataRow("{\"step_index\":0.5,\"type\":\"USER_INPUT\"}", false)]
    [DataRow("{\"step_index\":0}", false)]
    [DataRow("{\"step_index\":0,\"type\":\"USER_INPUT\"}", true)]
    [DataRow("{\"step_index\":0,\"type\":\"GENERIC\",\"source\":\"MODEL\"}", true)]
    public void ARecordIsOneThatHoldsAStep(string line, bool record)
        => Assert.AreEqual(record, AntigravityConversation.IsRecord(["not json", line]));

    [TestMethod]
    public void AProgramThatHadAConversationIsNotTakenForOneThatHasNoneYet()
    {
        var reader = new Reader();
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Told("idle", conversation: null)));
        reader.Told("idle", conversation: null);
        Assert.IsNotNull(reader.Send("hello").Typed, "before its first prompt it takes one");
        reader.Told("idle", conversation: "c1");
        reader.Lost();
        // What it says without a name opens nothing, however often.
        foreach (var _ in Enumerable.Range(0, 3)) Assert.AreEqual(0, reader.Told("idle", conversation: null).Events.Count);
        foreach (var epoch in new[] { 1, 2, 3 }) Assert.AreEqual("stale", Reason(reader.Send("hello", id: "c2", epoch: epoch)));
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Told("idle", conversation: "c2")));
        Assert.IsNotNull(reader.Send("hello", id: "c3", epoch: 3).Typed);
    }

    [TestMethod]
    public void AMessageIsTheSameWithoutTheBlanksAroundItAndOtherwiseExact()
    {
        var reader = Open((0, User("Before")));
        reader.Typed(reader.Send("  two  words "));
        Assert.AreEqual(0, reader.Update("c1", true, (1, User("two words"))).Results.Count);
        Assert.AreEqual("delivered", Status(reader.Update("c1", true, (2, User("two  words")))));
    }

    [TestMethod]
    public void AMessageIsKeptForLaterOnlyByAProgramThatWorks()
    {
        var reader = Open((0, User("Before")));
        reader.Typed(reader.Send("hello"));
        Assert.AreEqual(0, reader.Queued().Results.Count);
        reader.Update("c1", true);
        Assert.AreEqual("queued", Status(reader.Queued()));
    }

    [TestMethod]
    public void AnAnswerIsForTheTrajectoryItsQuestionWasAskedIn()
    {
        var reader = Open();
        var question = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        reader.Trajectory = "t-other";
        var moved = reader.Update("c1", true).Events.Last();
        Assert.IsFalse(moved["asking"]!.GetValue<bool>());
        var late = reader.Answer(question, "allow");
        Assert.AreEqual(("not_asked", 0), (Reason(late), late.Interactions.Count));
        // What was answered and not sent yet no longer answers anything.
        var next = reader.Update("c1", true, (0, Tool(Waiting, interaction: Permission()))).Events.Last()["question"]!["id"]!.GetValue<string>();
        Assert.AreEqual("t-other", reader.Answer(next, "allow", id: "a2").Interactions.Single().Interaction["interaction"]!["trajectoryId"]!.GetValue<string>());
        reader.Trajectory = null;
        reader.Update("c1", true);
        Assert.IsFalse(reader.Answers("a2"));
    }

    [TestMethod]
    public void AChoiceThatCannotBeToldApartOrShownWholeIsLeftToConsole()
    {
        static JsonNode? Shown(JsonObject step) => Open().Update("c1", true, (0, step)).Events.Last()["question"];
        var alike = Ask();
        alike["askQuestion"]!["questions"]![0]!["options"]![1]!["text"] = " red";
        Assert.IsNull(Shown(Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", alike, "ask_question", "{}")));
        alike = Ask();
        alike["askQuestion"]!["questions"]![0]!["options"]![1]!["text"] = "r\ufe0fed";
        Assert.IsNull(Shown(Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", alike, "ask_question", "{}")));
        // What names an option is kept for the whole launch.
        foreach (var length in new[] { 128, 129 })
        {
            var named = Ask();
            named["askQuestion"]!["questions"]![0]!["options"]![1]!["id"] = new string('i', length);
            Assert.AreEqual(length == 128, Shown(Tool(Waiting, "CORTEX_STEP_TYPE_ASK_QUESTION", named, "ask_question", "{}")) is not null);
        }
        Assert.IsNull(Shown(Tool(Waiting, interaction: Permission(), arguments: new JsonObject { ["CommandLine"] = new string('x', TerminalAgent.MaximumQuestionText) }.ToJsonString())));
        Assert.IsNull(Shown(Tool(Waiting, interaction: Permission(), arguments: "not json")));
        // What is asked about something the call does not name is said too.
        StringAssert.Contains(Shown(Tool(Waiting, interaction: Permission(), arguments: "{\"CommandLine\":\"ls\"}"))!["text"]!.GetValue<string>(), "resource: echo ok");
    }

    [TestMethod]
    public void AnotherConversationIsANewEpochAndWhatWaitedForTheOldOneIsNotCertain()
    {
        var reader = Open((0, User("Before")));
        reader.Send("hello");
        reader.Entered();
        var changed = reader.Shown("c2");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(changed));
        Assert.AreEqual(1, changed.Events[0]["epoch"]!.GetValue<long>());
        Assert.AreEqual(2, changed.Events[1]["epoch"]!.GetValue<long>());
        Assert.AreEqual(("uncertain", "changed"), (Status(changed), Reason(changed)));
        // What the stream of the conversation that was left still says is nothing of this one.
        var late = reader.Update("c1", true, (1, User("hello")));
        Assert.AreEqual(0, late.Events.Count + late.Results.Count);
        Assert.AreEqual("stale", Reason(reader.Branch(epoch: 1)));
        reader.Update("c2", false);
        Assert.AreEqual(0, reader.Branch(epoch: 2).Results.Single().Result["entries"]!.AsArray().Count);

        // The program that stops answering closes the conversation: nothing is taken any more.
        CollectionAssert.AreEqual(new[] { "closing" }, Types(reader.Lost()));
        Assert.AreEqual("stale", Reason(reader.Send("hello", epoch: 2)));
    }

    private static string Line(int index, string type, string content, string status = "DONE", string source = "MODEL", string? tool = null, string? error = null)
    {
        var line = new JsonObject { ["step_index"] = index, ["source"] = source, ["type"] = type, ["status"] = status, ["created_at"] = "2026-12-25T08:50:01Z" };
        if (content.Length > 0) line["content"] = content;
        if (error is not null) line["error"] = error;
        if (tool is not null) line["tool_calls"] = new JsonArray(new JsonObject { ["name"] = tool, ["args"] = new JsonObject() });
        return line.ToJsonString();
    }

    private static string Request(int index, string text)
        => Line(index, "USER_INPUT", "<USER_REQUEST>\n" + text + "\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nThe current local time is: 2026-12-25T08:50:01Z.\n</ADDITIONAL_METADATA>", source: "USER_EXPLICIT");

    [TestMethod]
    public void AVersionWithoutItsServerIsReadFromTheStateItTellsAndTheTranscriptItWrites()
    {
        var reader = new Reader { Now = At("2026-12-25T08:50:01.500Z") };
        // Before its first prompt the program has no conversation: Chat is open, with nothing to read.
        CollectionAssert.AreEqual(new[] { "open" }, Types(reader.Told("idle", conversation: null)));
        Assert.IsNull(reader.Transcript);
        Assert.AreEqual("ok", Status(reader.Branch()));
        reader.Send("hello");
        reader.Entered();
        // The conversation of the first prompt is the one that was open; its transcript is then the record.
        var appeared = reader.Told("working");
        CollectionAssert.AreEqual(new[] { "open", "state" }, Types(appeared));
        Assert.IsTrue(appeared.Events[1]["busy"]!.GetValue<bool>());
        StringAssert.EndsWith(reader.Transcript, "transcript.jsonl");
        Assert.AreEqual(0, reader.Branch(epoch: 2).Results.Count);
        var found = reader.Lines(record: true, Request(0, "hello"));
        Assert.AreEqual(0, found.Events.Count);
        CollectionAssert.AreEquivalent(new[] { "delivered", "ok" }, found.Results.Select(static item => item.Result["status"]!.GetValue<string>()).ToArray());

        // A line is a step that is done: an answer that only calls a tool is no row, and the result has its name.
        var written = reader.Lines(record: false, Line(1, "PLANNER_RESPONSE", "", tool: "run_command"), "not json", Line(2, "GENERIC", "Command output:\nok"), Line(3, "PLANNER_RESPONSE", "Done."));
        var entries = written.Events.Single()["entries"]!.AsArray();
        Assert.AreEqual(2, entries.Count);
        Assert.AreEqual(("s2", "toolResult", "run_command"), (entries[0]!["id"]!.GetValue<string>(), entries[0]!["role"]!.GetValue<string>(), entries[0]!["toolName"]!.GetValue<string>()));
        Assert.IsFalse(entries[0]!["isError"]!.GetValue<bool>());
        Assert.AreEqual(("assistant", "Done."), (entries[1]!["role"]!.GetValue<string>(), entries[1]!["text"]!.GetValue<string>()));
        // What the program adds around the words of the user for the model is not what the user wrote.
        var record = reader.Branch(epoch: 2).Results.Single().Result["entries"]!.AsArray();
        Assert.AreEqual("hello", record[0]!["text"]!.GetValue<string>());
        Assert.AreEqual(3, record.Count);
        // A line that is read again is not recorded twice.
        Assert.AreEqual(0, reader.Lines(record: false, Line(3, "PLANNER_RESPONSE", "Done.")).Events.Count);
        var failed = reader.Lines(record: false, Line(4, "PLANNER_RESPONSE", "", tool: "run_command"), Line(5, "GENERIC", "Encountered error", status: "ERROR", error: "denied")).Events.Single()["entries"]![0]!;
        Assert.AreEqual(("denied", true), (failed["text"]!.GetValue<string>(), failed["isError"]!.GetValue<bool>()));
    }

    [TestMethod]
    public void WithoutItsServerAQuestionIsOnlyKnownToBeAskedAndAnotherConversationIsANewEpoch()
    {
        var reader = new Reader();
        reader.Told("idle");
        reader.Lines(record: true);
        var asked = reader.Told("tool_use", pending: true).Events.Single();
        Assert.AreEqual(("state", true, true), (asked["type"]!.GetValue<string>(), asked["busy"]!.GetValue<bool>(), asked["asking"]!.GetValue<bool>()));
        // What it asks is not told: nothing to press in Chat, and nothing is typed over the question.
        Assert.IsNull(asked["question"]);
        Assert.AreEqual("asking", Reason(reader.Send("hello")));
        Assert.AreEqual("not_asked", Reason(reader.Answer("s0", "allow")));
        // A question that is no tool of its own is told as work. Console shows no editor then, and that is what says it.
        reader.Told("tool_use");
        Assert.IsTrue(reader.Covered(true).Events.Single()["asking"]!.GetValue<bool>());
        Assert.AreEqual("asking", Reason(reader.Send("hello")));
        Assert.IsFalse(reader.Covered(false).Events.Single()["asking"]!.GetValue<bool>());
        reader.Told("tool_use", pending: true);
        // The same state told again changes nothing.
        Assert.AreEqual(0, reader.Told("tool_use", pending: true).Events.Count);
        Assert.IsFalse(reader.Told("idle").Events.Single()["asking"]!.GetValue<bool>());

        var changed = reader.Told("idle", conversation: "c2");
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(changed));
        Assert.AreEqual(2, changed.Events[1]["epoch"]!.GetValue<long>());
        StringAssert.Contains(reader.Transcript, "c2");
        // A state without a conversation, once there was one, leaves the conversation as it is.
        Assert.AreEqual(0, reader.Told("idle", conversation: null).Events.Count);
        StringAssert.Contains(reader.Transcript, "c2");
        // The record of the same conversation in another file is another record.
        reader.Lines(record: true, Request(0, "Before"));
        CollectionAssert.AreEqual(new[] { "closing", "open" }, Types(reader.Told("idle", conversation: "c2", file: "moved.jsonl")));
        StringAssert.EndsWith(reader.Transcript, "moved.jsonl");
        reader.Branch(epoch: 3);
        Assert.AreEqual(0, reader.Lines(record: true).Results.Single().Result["entries"]!.AsArray().Count);
    }

    [TestMethod]
    public void TheServerIsUsedOnlyByAVersionItWasRunWithAndTheSettingsOfTheLaunchTellTheState()
    {
        Assert.AreEqual(AntigravityLink.Route.Undecided, AntigravityLink.Choose(null, server: true, TimeSpan.FromMinutes(1)));
        Assert.AreEqual(AntigravityLink.Route.Server, AntigravityLink.Choose(AntigravityLink.ServerVersions[0], server: true, TimeSpan.Zero));
        Assert.AreEqual(AntigravityLink.Route.Documented, AntigravityLink.Choose("1.7.0", server: true, TimeSpan.Zero));
        // A version that has the server is given the time to say where it listens, and is read without it after that.
        Assert.AreEqual(AntigravityLink.Route.Undecided, AntigravityLink.Choose(AntigravityLink.ServerVersions[0], server: false, AntigravityLink.ServerPatience));
        Assert.AreEqual(AntigravityLink.Route.Documented, AntigravityLink.Choose(AntigravityLink.ServerVersions[0], server: false, AntigravityLink.ServerPatience + TimeSpan.FromSeconds(1)));

        using var settings = JsonDocument.Parse(AntigravityLink.Settings(Path.Combine(Path.GetTempPath(), "it's", "agy-1.state")));
        var title = settings.RootElement.GetProperty("title");
        Assert.AreEqual("command", title.GetProperty("type").GetString());
        StringAssert.Contains(title.GetProperty("command").GetString(), "agy-1.state");
        Assert.AreEqual(1, settings.RootElement.EnumerateObject().Count());
    }
}
