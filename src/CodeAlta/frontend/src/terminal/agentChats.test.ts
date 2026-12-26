import assert from "node:assert/strict";
import test from "node:test";
import type { TerminalAgentEvent, TerminalAgentRow, TerminalAgentStateItem } from "#neoastra";
import { applyAgentEvent, capabilityOf, createAgentChats, draftIsCurrent, slashQuery, maximumGiven, type AgentChatApi } from "./agentChats";

const row = (key: string, text: string, more: Partial<TerminalAgentRow> = {}): TerminalAgentRow => ({
  key, role: "assistant", entryId: null, textFrom: 0, text, provisional: false, tools: [], toolName: null, running: false, isError: false, truncated: false, timestamp: null, ...more });
const state = (generation: number, more: Partial<TerminalAgentStateItem> = {}): TerminalAgentStateItem => ({
  agent: "pi", name: "Pi", launch: "launch-1", generation, state: "idle", linked: true, consistent: true, sessionId: "s", model: null, processId: 7, processStarted: "1", more: false,
  commandsRevision: 1, capabilities: [{ id: "submit", state: "supported", reason: null }, { id: "commands", state: "supported", reason: null }], question: null, ...more });

// A host played by the test: it tells each conversation what the test pushes, and records what it is asked.
function host() {
  const pushes = new Map<string, (event: TerminalAgentEvent) => void>();
  const sent: { terminal: string; launch: string; generation: number; text: string }[] = [];
  const asked: string[] = [];
  const answered: string[] = [];
  let answer: () => Promise<{ status: string; reason: string | null }> = async () => ({ status: "delivered", reason: null });
  let reply: typeof answer = async () => ({ status: "answered", reason: null });
  const api = {
    available: async () => ({ status: "ok", agents: [{ id: "pi", name: "Pi", links: true }] }),
    start: async () => ({ status: "ok", terminal: "t1" }),
    kinds: async (request: { terminals: string[] }) => ({ status: "ok", agents: request.terminals.filter(id => id === "t1").map(terminal => ({ terminal, agent: "pi", name: "Pi" })) }),
    watch: async (request: { terminal: string }, options: { signal: AbortSignal }) => (async function* () {
      const queue: TerminalAgentEvent[] = [];
      let wake = () => {};
      pushes.set(request.terminal, event => { queue.push(event); wake(); });
      options.signal.addEventListener("abort", () => wake());
      while (!options.signal.aborted) {
        if (queue.length === 0) await new Promise<void>(resolve => { wake = resolve; });
        while (queue.length > 0) yield queue.shift()!;
      }
    })(),
    send: async (request: { terminal: string; launch: string; generation: number; text: string }) => { sent.push({ terminal: request.terminal, launch: request.launch, generation: request.generation, text: request.text }); return answer(); },
    answer: async (request: { launch: string; generation: number; question: string; answer: string }) => { answered.push(`${request.launch}:${request.generation}:${request.question}:${request.answer}`); return reply(); },
    commands: async (request: { query: string; generation: number }) => { asked.push(`${request.generation}:${request.query}`); return { status: "ok", commands: [{ insert: "/skill:zebra", label: "skill:zebra", description: "" }] }; },
  } as unknown as AgentChatApi;
  const chats = createAgentChats(api, { set: () => null, clear: () => {} });
  chats.connect("epoch");
  return {
    chats, sent, asked, answered,
    answers(next: typeof answer) { answer = next; },
    replies(next: typeof answer) { reply = next; },
    async tell(id: string, event: TerminalAgentEvent) { pushes.get(id)!(event); await settle(); },
  };
}
const settle = async () => { for (let turn = 0; turn < 10; turn++) await new Promise<void>(resolve => setImmediate(resolve)); };

test("what follows a slash is a command being typed only while the draft is that one word", () => {
  assert.equal(slashQuery("/"), "");
  assert.equal(slashQuery("/zeb"), "zeb");
  assert.equal(slashQuery("/skill:zebra-probe"), "skill:zebra-probe");
  assert.equal(slashQuery("/zeb "), null, "a command with its arguments is no longer being chosen");
  assert.equal(slashQuery("hello /zeb"), null);
  assert.equal(slashQuery("/home/me/file"), null, "a path is not a command");
  assert.equal(slashQuery("/a\nb"), null);
  assert.equal(slashQuery(""), null);
});

test("a message being written grows on the page and becomes its recorded entry in the same place", () => {
  let rows = applyAgentEvent([], { reset: true, rows: [row("e:1", "question", { role: "user", entryId: "1" }), row("l:7", "Hel", { provisional: true })] });
  rows = applyAgentEvent(rows, { reset: false, rows: [row("l:7", "lo world", { provisional: true, textFrom: 3 })] });
  assert.equal(rows[1].text, "Hello world", "only what follows the part the page has is sent");
  rows = applyAgentEvent(rows, { reset: false, rows: [row("l:7", "Hello world.", { entryId: "2" })] });
  assert.deepEqual(rows.map(shown => [shown.key, shown.text, shown.provisional]), [["e:1", "question", false], ["l:7", "Hello world.", false]], "the answer is there once");
  assert.ok(!("textFrom" in rows[1]));
  rows = applyAgentEvent(rows, { reset: true, rows: [row("e:9", "another conversation")] });
  assert.deepEqual(rows.map(shown => shown.key), ["e:9"], "the rows of a conversation that was left are not kept");
});

test("a capability the agent does not state is unknown, never assumed", () => {
  assert.equal(capabilityOf(state(1), "submit").state, "supported");
  assert.equal(capabilityOf(state(1), "approvals").state, "unknown");
  assert.equal(capabilityOf(null, "submit").state, "unknown");
});

test("a draft is sent to the conversation it was written for, and to no other", async () => {
  const { chats, sent, answers, tell } = host();
  const stop = chats.observe("t1");
  await settle();
  await tell("t1", { reset: true, state: state(2), rows: [] });

  chats.edit("t1", "for the first conversation");
  assert.deepEqual(chats.draft("t1").target, { launch: "launch-1", generation: 2 });
  assert.ok(draftIsCurrent(chats.draft("t1"), chats.conversation("t1").state));

  // The agent starts another conversation (in Console, or by itself) while the draft waits.
  await tell("t1", { reset: true, state: state(4), rows: [] });
  assert.equal(chats.draft("t1").text, "for the first conversation", "the draft is not lost");
  chats.edit("t1", "for the first conversation, edited");
  assert.equal(chats.draft("t1").target?.generation, 2, "editing a draft does not move it to another conversation");
  assert.ok(!draftIsCurrent(chats.draft("t1"), chats.conversation("t1").state));

  // Even if something sends it, the host is told which conversation it was for, and refuses.
  answers(async () => ({ status: "refused", reason: "stale" }));
  assert.equal(await chats.send("t1"), "refused");
  assert.equal(sent[0].generation, 2);
  assert.equal(chats.draft("t1").text, "for the first conversation, edited");
  answers(async () => ({ status: "delivered", reason: null }));

  chats.retarget("t1");
  assert.ok(draftIsCurrent(chats.draft("t1"), chats.conversation("t1").state), "the user chose to send it here");
  assert.equal(await chats.send("t1"), "delivered");
  assert.deepEqual(sent[1], { terminal: "t1", launch: "launch-1", generation: 4, text: "for the first conversation, edited" });
  assert.equal(chats.draft("t1").text, "");

  // The view is a preference of the page: changing it sends nothing and keeps the conversation.
  chats.edit("t1", "kept");
  chats.setView("t1", "console");
  chats.setView("t1", "chat");
  assert.equal(chats.view("t1"), "chat");
  assert.equal(chats.draft("t1").text, "kept");
  assert.equal(sent.length, 2);
  stop();
});

test("a draft written before the conversation is known is for none", async () => {
  const { chats, sent, tell } = host();
  chats.observe("t1");
  await settle();
  chats.edit("t1", "too early");
  assert.equal(chats.draft("t1").target, null);
  await tell("t1", { reset: true, state: state(1), rows: [] });
  assert.ok(!draftIsCurrent(chats.draft("t1"), chats.conversation("t1").state));
  assert.equal(await chats.send("t1"), null);
  assert.equal(sent.length, 0);
});

test("a message is sent once, whatever comes of it", async () => {
  const { chats, sent, answers, tell } = host();
  chats.observe("t1");
  await settle();
  await tell("t1", { reset: true, state: state(1), rows: [] });

  // The answer is slow: sending again and editing meanwhile do nothing.
  let release = (_: { status: string; reason: string | null }) => {};
  answers(() => new Promise(resolve => { release = resolve; }));
  chats.edit("t1", "once");
  const sending = chats.send("t1");
  assert.equal(chats.draft("t1").sending, true);
  assert.equal(await chats.send("t1"), null);
  chats.edit("t1", "changed while sending");
  assert.equal(chats.draft("t1").text, "once");
  release({ status: "queued", reason: null });
  assert.equal(await sending, "queued");
  assert.equal(sent.length, 1);
  assert.deepEqual(chats.draft("t1"), { text: "", target: null, sending: false, notice: { status: "queued", reason: null } });

  // Refused: the draft stays for the user to decide, with the reason.
  answers(async () => ({ status: "refused", reason: "asking" }));
  chats.edit("t1", "second");
  assert.equal(await chats.send("t1"), "refused");
  assert.equal(chats.draft("t1").text, "second");
  assert.deepEqual(chats.draft("t1").notice, { status: "refused", reason: "asking" });

  // The answer is lost: nobody knows whether the message arrived, and nothing sends it again.
  answers(async () => { throw new Error("connection lost"); });
  assert.equal(await chats.send("t1"), "uncertain");
  assert.equal(chats.draft("t1").text, "second");
  assert.equal(sent.length, 3);
  assert.equal(await chats.send("t1"), null, "Enter alone does not send it a second time");
  chats.edit("t1", "second, changed");
  assert.deepEqual([chats.draft("t1").target, chats.draft("t1").notice?.status], [null, "uncertain"], "it is not said to be for another conversation");
  assert.equal(sent.length, 3);
  chats.retarget("t1");

  // A command of the interface of the agent: it is in the editor of the terminal, so it leaves the draft.
  answers(async () => ({ status: "console", reason: null }));
  chats.edit("t1", "/settings");
  assert.equal(await chats.send("t1"), "console");
  assert.equal(chats.draft("t1").text, "");
  // Only its menu was seen there: the user looks, and has lost nothing.
  answers(async () => ({ status: "console", reason: "menu" }));
  chats.edit("t1", "/settings");
  assert.equal(await chats.send("t1"), "console");
  assert.deepEqual([chats.draft("t1").text, chats.draft("t1").sending], ["/settings", false]);
});

test("an answer is for the question that was shown, whatever the agent asks by then", async () => {
  const { chats, answered, tell, replies } = host();
  const release = chats.observe("t1");
  await settle();
  const asks = (id: string, text: string) => state(2, { state: "asking", question: { id, kind: "permission", title: "Bash", text, options: [] } });
  const shown = asks("q7", "ls");
  await tell("t1", { reset: true, state: shown, rows: [] });
  await chats.answer("t1", state(2, { state: "asking" }), "allow");
  assert.deepEqual(chats.answered("t1"), [], "the agent asks in its Console only: there is nothing to answer here");
  // Another question, and another conversation, replaced the one the user read.
  await tell("t1", { reset: true, state: { ...asks("q8", "rm -r ."), generation: 3 }, rows: [] });
  await chats.answer("t1", shown, "allow");
  assert.deepEqual([chats.answered("t1"), chats.isAnswered("t1", "launch-1", "q7")], [[], true], "what was taken leaves nothing to tell");
  await chats.answer("t1", shown, "deny");
  assert.deepEqual(answered, ["launch-1:2:q7:allow"], "a question is answered once");
  release();
});

test("what came of each answer is known after its question is gone, whatever is answered meanwhile", async () => {
  const { chats, answered, tell, replies } = host();
  const release = chats.observe("t1");
  await settle();
  const asks = (id: string) => state(2, { state: "asking", question: { id, kind: "permission", title: id === "q1" ? "Bash" : "Write", text: "$ ls", options: [] } });
  const known = () => chats.answered("t1").map(given => [given.question, given.title, given.asked, given.chosen, given.status, given.reason]);
  await tell("t1", { reset: true, state: asks("q1"), rows: [] });
  const finish: ((reply: { status: string; reason: string | null } | null) => void)[] = [];
  replies(() => new Promise((resolve, reject) => { finish.push(reply => reply ? resolve(reply) : reject(new Error("connection lost"))); }));
  const first = chats.answer("t1", asks("q1"), "allow");
  assert.deepEqual(known(), [["q1", "Bash", "$ ls", "allow", "sending", null]]);
  // Another question takes its place and is answered before the host says anything of the first.
  await tell("t1", { reset: false, state: asks("q2"), rows: [] });
  const second = chats.answer("t1", asks("q2"), "deny");
  finish[0](null);
  finish[1]({ status: "answered", reason: null });
  await Promise.all([first, second]);
  assert.deepEqual(known(), [["q1", "Bash", "$ ls", "allow", "uncertain", null]], "an answer without a reply may have been given");
  // The user has read it, and the question is there again: it is still answered once.
  chats.readAnswer("t1", "launch-1", "q1");
  assert.deepEqual([known(), chats.isAnswered("t1", "launch-1", "q1")], [[], true]);
  await chats.answer("t1", asks("q1"), "allow");
  assert.deepEqual(answered, ["launch-1:2:q1:allow", "launch-1:2:q2:deny"]);
  // One the host turned down can be given again, and is then one answer.
  for (const status of ["refused", "answered"]) {
    const given = chats.answer("t1", asks("q3"), "allow");
    finish.at(-1)!({ status, reason: null });
    await given;
    assert.deepEqual(known(), status === "refused" ? [["q3", "Write", "$ ls", "allow", status, null]] : []);
    assert.equal(chats.isAnswered("t1", "launch-1", "q3"), status === "answered");
  }
  // Another start of the program knows nothing of it.
  const left = chats.answer("t1", asks("q4"), "deny");
  finish.at(-1)!(null);
  await left;
  assert.equal(known().length, 1);
  await tell("t1", { reset: true, state: state(1, { launch: "launch-2" }), rows: [] });
  assert.deepEqual([known(), chats.isAnswered("t1", "launch-2", "q1")], [[], false]);
  release();
});

test("an answer that is not certain says what was asked and what was chosen", async () => {
  const { chats, answered, tell, replies } = host();
  const release = chats.observe("t1");
  await settle();
  const asks = (id: string, more: object) => state(2, { state: "asking", question: { id, kind: "permission", title: "Bash", text: "", options: [], ...more } });
  await tell("t1", { reset: true, state: asks("q0", {}), rows: [] });
  // Answers that were taken leave nothing behind, however many there are, and none is given twice.
  for (let index = 0; index < 500; index++) await chats.answer("t1", asks(`q${index}`, { text: "$ ls" }), "allow");
  assert.equal(chats.answered("t1").length, 0);
  await chats.answer("t1", asks("q0", { text: "$ ls" }), "allow");
  await chats.answer("t1", asks("q499", { text: "$ ls" }), "allow");
  assert.equal(answered.length, 500, "the one that is asked now, and the last ones");
  const kept = Array.from({ length: 500 }, (_, index) => `q${index}`).filter(id => chats.isAnswered("t1", "launch-1", id));
  assert.deepEqual([kept.length, kept[0], kept[1]], [maximumGiven, "q0", "q245"]);
  replies(async () => ({ status: "uncertain", reason: "not_confirmed" }));
  await chats.answer("t1", asks("a", { text: "$ rm -r a" }), "allow");
  await chats.answer("t1", asks("b", { text: "$ rm -r b" }), "deny");
  await chats.answer("t1", asks("c", { kind: "choice", title: "Color", text: "x".repeat(300), options: [{ id: "o0", label: "Red", description: "" }, { id: "o1", label: "Blue", description: "" }] }), "o1");
  assert.deepEqual(chats.answered("t1").map(given => [given.title, given.asked, given.chosen]), [["Bash", "$ rm -r a", "allow"], ["Bash", "$ rm -r b", "deny"], ["Color", "x".repeat(300), "Blue"]]);
  release();
});

test("an answer nobody told of is remembered however many follow it", async () => {
  const { chats, answered, tell, replies } = host();
  const release = chats.observe("t1");
  await settle();
  const asks = (id: string) => state(2, { state: "asking", question: { id, kind: "permission", title: "Bash", text: "$ ls", options: [] } });
  await tell("t1", { reset: true, state: asks("now"), rows: [] });
  let finish = (_reply: { status: string; reason: string | null }) => {};
  replies(() => new Promise(resolve => { finish = resolve; }));
  const waiting = chats.answer("t1", asks("open"), "allow");
  replies(async () => ({ status: "answered", reason: null }));
  const late = finish;
  for (let index = 0; index < maximumGiven * 2; index++) await chats.answer("t1", asks(`q${index}`), "allow");
  assert.equal(chats.isAnswered("t1", "launch-1", "open"), true);
  await chats.answer("t1", asks("open"), "deny");
  assert.equal(answered.length, maximumGiven * 2 + 1);
  late({ status: "answered", reason: null });
  await waiting;
  release();
});

test("what an earlier start of the agent asked changes nothing of this one", async () => {
  const { chats, answered, tell, replies } = host();
  const release = chats.observe("t1");
  await settle();
  const asks = (launch: string) => state(2, { launch, state: "asking", question: { id: "q1", kind: "permission", title: "Bash", text: "$ ls", options: [] } });
  await tell("t1", { reset: true, state: asks("launch-1"), rows: [] });
  const finish: ((reply: { status: string; reason: string | null }) => void)[] = [];
  replies(() => new Promise(resolve => { finish.push(resolve); }));
  const before = chats.answer("t1", asks("launch-1"), "deny");
  await tell("t1", { reset: true, state: asks("launch-2"), rows: [] });
  const after = chats.answer("t1", asks("launch-2"), "allow");
  // The host tells of the new one first.
  finish[1]({ status: "uncertain", reason: "not_confirmed" });
  await after;
  finish[0]({ status: "refused", reason: null });
  await before;
  await chats.answer("t1", asks("launch-1"), "allow");
  chats.readAnswer("t1", "launch-1", "q1");
  const known = () => chats.answered("t1").map(given => [given.launch, given.question, given.status]);
  assert.deepEqual(known(), [["launch-2", "q1", "uncertain"]]);
  await chats.answer("t1", asks("launch-2"), "deny");
  assert.deepEqual([answered, chats.isAnswered("t1", "launch-2", "q1")], [["launch-1:2:q1:deny", "launch-2:2:q1:allow"], true]);
  chats.readAnswer("t1", "launch-2", "q1");
  assert.deepEqual(known(), []);
  // A start that follows forgets it without another answer.
  await tell("t1", { reset: true, state: asks("launch-3"), rows: [] });
  assert.equal(chats.isAnswered("t1", "launch-2", "q1"), false);
  release();
});

test("the commands are asked of the running agent for the conversation it is in", async () => {
  const { chats, asked, tell } = host();
  assert.equal(await chats.commands("t1", "ze"), null, "no conversation, no list");
  chats.observe("t1");
  await settle();
  await tell("t1", { reset: true, state: state(3), rows: [] });
  assert.deepEqual(await chats.commands("t1", "ze"), [{ insert: "/skill:zebra", label: "skill:zebra", description: "" }]);
  assert.deepEqual(asked, ["3:ze"]);
});

test("the page learns once which terminals run an agent", async () => {
  const { chats } = host();
  assert.equal(chats.connected(), true);
  chats.connect(null);
  assert.equal(chats.connected(), false);
  chats.learn(["t1"]);
  await settle();
  assert.equal(chats.kind("t1"), null, "without a host nothing is known, and nothing is remembered as asked");
  chats.connect("epoch");
  assert.equal(chats.kind("t1"), null);
  chats.learn(["t1", "t2"]);
  await settle();
  assert.deepEqual(chats.kind("t1"), { agent: "pi", name: "Pi" });
  assert.equal(chats.kind("t2"), null);
  assert.equal(chats.view("t1"), "console", "an agent starts in its Console");
});
