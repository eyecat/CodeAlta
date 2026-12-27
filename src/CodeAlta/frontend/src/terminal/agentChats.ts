// The Chat view of the agents that run in terminals: what the host says of each conversation, and the drafts.
// Nothing here knows an agent by its name: what an agent gives is in its capabilities.
import type { TerminalAgentEvent, TerminalAgentRow, TerminalAgentStateItem, terminalAgents } from "#neoastra";

export type AgentChatApi = Pick<typeof terminalAgents, "available" | "start" | "kinds" | "watch" | "send" | "commands" | "answer">;
export type AgentRowView = Readonly<Omit<TerminalAgentRow, "textFrom">>;
/** The conversation a draft was written for; null when none was known. */
export type DraftTarget = Readonly<{ launch: string; generation: number }> | null;
export type AgentDraft = Readonly<{ text: string; target: DraftTarget; sending: boolean; notice: AgentNotice | null }>;
/** What came of the last message: its status and the reason the host gave. */
export type AgentNotice = Readonly<{ status: string; reason: string | null }>;
/**
 * What came of an answer the user gave to a question of an agent, until the user has read it: it is known for longer than
 * the question is shown. It says what was asked and what was chosen, since many questions have the same title.
 */
export type AgentAnswer = Readonly<{ launch: string; question: string; kind: string; title: string; asked: string; chosen: string; status: string; reason: string | null }>;
export type AgentConversation = Readonly<{ state: TerminalAgentStateItem | null; rows: readonly AgentRowView[] }>;
export type AgentKind = Readonly<{ agent: string; name: string }>;
export type AgentCommandItem = Readonly<{ insert: string; label: string; description: string }>;

const emptyConversation: AgentConversation = { state: null, rows: [] };
const noAnswers: readonly AgentAnswer[] = [];
/** The most answered questions that are remembered for one agent. The host answers none twice, whatever is forgotten here. */
export const maximumGiven = 256;
const emptyDraft: AgentDraft = { text: "", target: null, sending: false, notice: null };
/** How long the page waits before it listens again to a conversation the host stopped telling. */
export const agentReconnectMilliseconds = 1500;

/** Applies what the host said changed to the rows the page has. A row keeps its place and its key when it is recorded. */
export function applyAgentEvent(rows: readonly AgentRowView[], event: Pick<TerminalAgentEvent, "reset" | "rows">): readonly AgentRowView[] {
  const next = event.reset ? [] : [...rows];
  const places = new Map(next.map((row, index) => [row.key, index]));
  for (const { textFrom, ...row } of event.rows) {
    const place = places.get(row.key);
    if (place === undefined) { places.set(row.key, next.length); next.push({ ...row, text: row.text }); continue; }
    // The text that follows what the page has; a row the page does not have that far is given whole by the host.
    next[place] = { ...row, text: next[place].text.slice(0, textFrom) + row.text };
  }
  return next;
}

/** Whether a draft was written for the conversation the agent is in now. A draft without a target is for none. */
export function draftIsCurrent(draft: AgentDraft, state: TerminalAgentStateItem | null): boolean {
  return !!state && !!draft.target && draft.target.launch === state.launch && draft.target.generation === state.generation;
}

/** What follows the slash of a draft that is one command name being typed: null for anything else (prose, a path, several lines). */
export function slashQuery(text: string): string | null {
  return /^\/[^\s/]*$/u.test(text) ? text.slice(1) : null;
}

export function capabilityOf(state: TerminalAgentStateItem | null, id: string) {
  return state?.capabilities.find(capability => capability.id === id) ?? { id, state: "unknown", reason: null };
}

export type AgentChats = ReturnType<typeof createAgentChats>;

/**
 * Owns the conversations and the drafts of the page, outside the panels: a panel that is drawn again, hidden or moved
 * finds its draft as it was, with the conversation it was written for.
 */
export function createAgentChats(api: AgentChatApi, timers = { set: (run: () => void, ms: number) => setTimeout(run, ms) as unknown, clear: (timer: unknown) => clearTimeout(timer as number) }) {
  let epoch: string | null = null;
  const kinds = new Map<string, AgentKind | null>();
  const conversations = new Map<string, AgentConversation>();
  const drafts = new Map<string, AgentDraft>();
  const answers = new Map<string, readonly AgentAnswer[]>();
  // The questions that were answered in one start of the agent, and not said to be refused: none is answered twice. Each
  // with whether the host said what came of it.
  const given = new Map<string, { launch: string; questions: Map<string, boolean> }>();
  const views = new Map<string, "console" | "chat">();
  const watches = new Map<string, { users: number; abort: AbortController; timer: unknown }>();
  const listeners = new Set<() => void>();
  const isAnswered = (id: string, launch: string, question: string) => given.get(id)?.launch === launch && given.get(id)!.questions.has(question);
  // The host names no question twice in one start, so one it no longer asks and whose answer it told of is not needed.
  function forget(id: string, questions: Map<string, boolean>) {
    const asked = conversations.get(id)?.state?.question?.id;
    for (const [question, told] of questions) {
      if (questions.size <= maximumGiven) return;
      if (told && question !== asked) questions.delete(question);
    }
  }
  const notify = () => { for (const listener of [...listeners]) listener(); };

  function watch(id: string, entry: { abort: AbortController; timer: unknown }) {
    const host = epoch;
    if (!host) return;
    void (async () => {
      try {
        for await (const event of await api.watch({ expectedEpoch: host, terminal: id }, { signal: entry.abort.signal })) {
          if (entry.abort.signal.aborted) return;
          const had = conversations.get(id) ?? emptyConversation;
          conversations.set(id, { state: event.state, rows: applyAgentEvent(had.rows, event) });
          // Another start of the program knows nothing of what the one before was answered.
          const told = answers.get(id);
          if (given.has(id) && given.get(id)!.launch !== event.state.launch) given.delete(id);
          if (told?.some(answer => answer.launch !== event.state.launch)) answers.set(id, told.filter(answer => answer.launch === event.state.launch));
          notify();
        }
      } catch { /* The watch ended: it starts again below. */ }
      if (entry.abort.signal.aborted) return;
      // What the page has is told again from the start by the next watch.
      entry.timer = timers.set(() => watch(id, entry), agentReconnectMilliseconds);
    })();
  }

  return {
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
    /** The host of an epoch; null when the page has none. */
    connect(hostEpoch: string | null) {
      if (epoch === hostEpoch) return;
      epoch = hostEpoch;
      kinds.clear();
      notify();
    },
    /** Whether the page has a host to ask. What was asked before it had one is asked again when this changes. */
    connected: () => epoch !== null,
    /** The agents that can be started on this machine. */
    async available() {
      if (!epoch) return [];
      const reply = await api.available({ expectedEpoch: epoch }).catch(() => null);
      return reply?.status === "ok" ? reply.agents : [];
    },
    /** Starts an agent in a new terminal; resolves with the identifier of the terminal, or the status that says why not. */
    async start(agent: string, projectId: string | null) {
      if (!epoch) return { status: "unavailable", terminal: null };
      const reply = await api.start({ expectedEpoch: epoch, agent, projectId, columns: null, rows: null }).catch(() => null);
      if (reply?.status === "ok" && reply.terminal) views.set(reply.terminal, "console");
      return reply ?? { status: "failed", terminal: null };
    },
    /** Asks the host which of these terminals run an agent, for those it was not asked about yet. */
    learn(ids: readonly string[]) {
      const unknown = ids.filter(id => !kinds.has(id)), host = epoch;
      if (!host || unknown.length === 0) return;
      for (const id of unknown) kinds.set(id, null);
      void api.kinds({ expectedEpoch: host, terminals: unknown }).then(reply => {
        if (reply.status !== "ok" || host !== epoch) { for (const id of unknown) kinds.delete(id); return; }
        for (const kind of reply.agents) kinds.set(kind.terminal, { agent: kind.agent, name: kind.name });
        if (reply.agents.length > 0) notify();
      }, () => { for (const id of unknown) kinds.delete(id); });
    },
    /** The agent a terminal runs, or null. */
    kind: (id: string) => kinds.get(id) ?? null,
    view: (id: string) => views.get(id) ?? "console",
    /** Which view a tab shows. It is a preference of the page: the host and the agent are told nothing. */
    setView(id: string, view: "console" | "chat") { views.set(id, view); notify(); },
    conversation: (id: string) => conversations.get(id) ?? emptyConversation,
    draft: (id: string) => drafts.get(id) ?? emptyDraft,

    /** A panel shows the Chat of a terminal; the returned function is called when it no longer does. */
    observe(id: string) {
      let entry = watches.get(id);
      if (!entry) {
        entry = { users: 0, abort: new AbortController(), timer: null };
        watches.set(id, entry);
        watch(id, entry);
      }
      entry.users++;
      const owned = entry;
      return () => {
        if (--owned.users > 0 || watches.get(id) !== owned) return;
        watches.delete(id);
        owned.abort.abort();
        timers.clear(owned.timer);
      };
    },

    /** The user changed the draft. A draft that starts takes the conversation the agent is in; one that has a target keeps it. */
    edit(id: string, text: string) {
      const had = drafts.get(id) ?? emptyDraft;
      if (had.sending) return;
      const state = conversations.get(id)?.state ?? null;
      // An empty draft is for nothing: the next character starts one for the conversation of that moment.
      const target = text === "" ? null : had.text === "" ? state?.consistent ? { launch: state.launch, generation: state.generation } : null : had.target;
      // One that may have arrived stays so while it is changed.
      const kept = text === had.text || (text !== "" && had.notice?.status === "uncertain");
      drafts.set(id, { text, target, sending: false, notice: kept ? had.notice : null });
      notify();
    },
    /** The user chose to send here a draft written for another conversation, or for none. */
    retarget(id: string) {
      const had = drafts.get(id), state = conversations.get(id)?.state;
      if (!had || had.sending || !state?.consistent) return;
      drafts.set(id, { ...had, target: { launch: state.launch, generation: state.generation }, notice: null });
      notify();
    },
    discard(id: string) {
      if (drafts.get(id)?.sending) return;
      drafts.delete(id);
      notify();
    },
    /** Sends the draft to the conversation it was written for. Whatever comes of it, nothing is sent again by itself. */
    async send(id: string) {
      const draft = drafts.get(id), host = epoch;
      if (!draft || draft.sending || !draft.text.trim() || !draft.target || !host) return null;
      const target = draft.target, text = draft.text;
      // The draft does not change while nobody knows what came of it.
      drafts.set(id, { ...draft, sending: true, notice: null });
      notify();
      let notice: AgentNotice;
      try {
        const reply = await api.send({ expectedEpoch: host, terminal: id, launch: target.launch, generation: target.generation, text });
        notice = { status: reply.status, reason: reply.reason ?? null };
      } catch {
        // The answer was lost: the message may have arrived.
        notice = { status: "uncertain", reason: "no_answer" };
      }
      // "console": the agent put the text in the editor of its terminal, where the command runs. It left the draft, unless
      // only the menu of commands was seen there.
      const taken = notice.status === "delivered" || notice.status === "queued" || notice.status === "console" && notice.reason !== "menu";
      // A message that may have arrived is for no conversation any more: it goes again only if the user says so.
      drafts.set(id, taken ? { ...emptyDraft, notice } : { text, target: notice.status === "uncertain" ? null : target, sending: false, notice });
      notify();
      return notice.status;
    },
    /**
     * Answers a question of the agent. The state is the one the question was shown with, not the one of this moment: what
     * the user read is what is answered, and the host refuses it when the agent asks something else by now.
     */
    async answer(id: string, shown: TerminalAgentStateItem, answer: string) {
      const host = epoch;
      const question = shown.question;
      // What an earlier start of the agent asked is asked by nobody any more, and its answer changes nothing of this one.
      const now = conversations.get(id)?.state;
      if (now && now.launch !== shown.launch) return;
      // One answer for a question: another one only when the host said that the first was not given.
      if (!question || !host || isAnswered(id, shown.launch, question.id)) return;
      if (given.get(id)?.launch !== shown.launch) given.set(id, { launch: shown.launch, questions: new Map() });
      const once = given.get(id)!.questions.set(question.id, false);
      const sent: AgentAnswer = { launch: shown.launch, question: question.id, kind: question.kind, title: question.title, asked: question.text,
        chosen: question.options.find(option => option.id === answer)?.label ?? answer, status: "sending", reason: null };
      // What is not known of the answers before stays to be told.
      answers.set(id, [...(answers.get(id) ?? noAnswers).filter(answer => answer.question !== question.id), sent]);
      notify();
      // Without a reply the answer may have been given: it is not said to be refused.
      const reply = await api.answer({ expectedEpoch: host, terminal: id, launch: shown.launch, generation: shown.generation, question: question.id, answer }).catch(() => null);
      const came = { ...sent, status: reply?.status ?? "uncertain", reason: reply?.reason ?? null };
      if (came.status === "refused") once.delete(question.id);
      else forget(id, once.set(question.id, true));
      // An answer that was taken leaves nothing to tell.
      answers.set(id, (answers.get(id) ?? noAnswers).flatMap(answer => answer !== sent ? [answer] : came.status === "answered" ? [] : [came]));
      notify();
    },
    /** Whether a question was answered here, and the host did not say that the answer was not given. */
    isAnswered,
    /** The answers of this start of the agent that are on their way or that the user has to be told of, the oldest first. */
    answered: (id: string) => answers.get(id) ?? noAnswers,
    /** The user has read what came of an answer: it is not told again. */
    readAnswer(id: string, launch: string, question: string) {
      answers.set(id, (answers.get(id) ?? noAnswers).filter(answer => answer.launch !== launch || answer.question !== question || answer.status === "sending"));
      notify();
    },
    /** The commands the running agent lists for what follows a slash; null when it gives no list. */
    async commands(id: string, query: string): Promise<readonly AgentCommandItem[] | null> {
      const state = conversations.get(id)?.state, host = epoch;
      if (!state || !host) return null;
      const reply = await api.commands({ expectedEpoch: host, terminal: id, launch: state.launch, generation: state.generation, query }).catch(() => null);
      return reply?.status === "ok" ? reply.commands : null;
    },
  };
}
