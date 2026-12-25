// The link between an interactive Pi, or Oh My Pi (`omp`, which keeps Pi's extension interface and changes some of
// its events), and the CodeAlta terminal it runs in. CodeAlta loads this file for one launch (`pi -e <file>`,
// `omp -e <file>`); it is never installed. What differs between the two is in `dialects` below, each line of it
// checked on the real program. It observes the running session and delivers what the user wrote in the
// Chat view of the terminal. It adds nothing to the context of the model: no prompt, no tool, no skill.
//
// Pi runs the same with or without CodeAlta: every request to the host has a short time limit, events wait in a
// bounded queue, and a host that is gone only means the queue is dropped.
//
// Pi binds an extension again for each session it opens in one process (/new, /resume, /fork, /reload): the factory
// below runs again with a new `pi`. What must outlive a session (the connection, the sequence of the events) is kept
// on `globalThis`.

import { readFileSync, unlinkSync } from "node:fs";

const PROTOCOL = 1;
const MAX_QUEUE = 2000;          // events kept while the host does not answer
const MAX_BATCH = 100;           // events of one request
const MAX_BATCH_TEXT = 512 * 1024; // characters of one request, but for a single event that is longer
const MAX_TEXT = 256 * 1024;     // characters of one message sent to the host
const MAX_TOOL_TEXT = 16 * 1024; // characters of the arguments or of the result of one tool call
const UPDATE_PACE = 50;          // milliseconds between two states of the message being written
const POST_LIMIT = 4000;         // milliseconds a request to the host may take
const CLOSE_LIMIT = 1500;        // milliseconds a change of conversation waits for the host to retire the old one
const POLL_LIMIT = 35000;        // milliseconds the host may hold the request that waits for its commands
const REMEMBERED = 64;           // requests of the host whose result is kept, to answer a repeated one

type Json = Record<string, any>;

// What Oh My Pi does differently from Pi, as far as this file is concerned.
interface Dialect {
  /** The name the host knows the agent by. */
  agent: string;
  /** The event after which the agent does nothing more by itself. */
  settled: string;
  /** Whether a message sent through the session runs the skill, the template or the extension command it names. */
  expands: boolean;
}
const dialects: Record<string, Dialect> = {
  pi: { agent: "pi", settled: "agent_settled", expands: true },
  // Checked on omp 19.8.14: `sendUserMessage` gives the model "/skill:name" as it is written, and the run ends
  // with `agent_end` (a message that steers starts its turn before it, without one in between).
  omp: { agent: "omp", settled: "agent_end", expands: false },
};

interface Link {
  dialect: Dialect;
  url: string; launch: string; token: string; secret: string | null;
  seq: number; queue: Json[]; flushing: boolean; timer: any; backoff: number; sending: number;
  epoch: number; open: boolean; polling: boolean; stopped: boolean;
  live: number; results: Map<string, Json>;
  current: Session | null;
}

interface Session {
  pi: any; ctx: any; provider: any;
  message: { live: number; pending: any; sent: number; timer: any } | null;
  users: number[]; lastLeaf: string | null; prompts: number; busy: boolean;
}

function connect(): Link | null {
  const key = Symbol.for("codealta.agentLink");
  const existing = (globalThis as any)[key] as Link | undefined;
  if (existing) return existing;
  const url = process.env.CODEALTA_AGENT_LINK, launch = process.env.CODEALTA_AGENT_LAUNCH, file = process.env.CODEALTA_AGENT_TOKEN_FILE;
  const dialect = dialects[process.env.CODEALTA_AGENT_KIND ?? "pi"];
  delete process.env.CODEALTA_AGENT_KIND;
  // What Pi starts (tools, shells, other agents) finds nothing of this launch in its environment. The credential
  // is not in the environment at all, where it could be read for as long as the process lives: it is in a file only
  // this user reads, taken once and deleted before Pi runs anything.
  delete process.env.CODEALTA_AGENT_LINK;
  delete process.env.CODEALTA_AGENT_LAUNCH;
  delete process.env.CODEALTA_AGENT_TOKEN_FILE;
  let token: string | null = null;
  if (file) {
    try { token = readFileSync(file, "utf8").trim(); } catch { /* no credential: Console only */ }
    try { unlinkSync(file); } catch { /* already gone */ }
  }
  if (!dialect || !url || !launch || !token || !/^http:\/\/(127\.0\.0\.1|\[::1\]):\d+$/.test(url)) return null;
  const link: Link = { dialect, url, launch, token, secret: null, seq: 0, queue: [], flushing: false, timer: null, backoff: 0, sending: 0,
    epoch: 0, open: false, polling: false, stopped: false, live: 0, results: new Map(), current: null };
  (globalThis as any)[key] = link;
  return link;
}

// The answer of the host, null when there is none, or `{ refusedSize: true }` for a request it found too long.
async function post(link: Link, path: string, body: Json, limit = POST_LIMIT): Promise<Json | null> {
  try {
    const response = await fetch(link.url + path, {
      method: "POST",
      headers: { "content-type": "application/json", authorization: "Bearer " + (link.secret ?? link.token), "x-codealta-launch": link.launch },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(limit),
    });
    // Only a secret the host no longer knows is forgotten: any other refusal says nothing of the secret.
    if (response.status === 401) { link.secret = null; return null; }
    if (response.status === 413) return { refusedSize: true };
    if (response.status === 410) { link.stopped = true; return null; } // the terminal is gone
    if (!response.ok) return null;
    return await response.json() as Json;
  } catch { return null; }
}

// The first request of a launch exchanges its token for a secret only this connection has.
async function hello(link: Link): Promise<boolean> {
  if (link.secret) return true;
  if (link.stopped) return false;
  const saved = link.secret;
  const reply = await post(link, "/agent/hello", { protocol: PROTOCOL, launch: link.launch, agent: link.dialect.agent, pid: process.pid });
  if (reply && typeof reply.secret === "string") { link.secret = reply.secret; return true; }
  link.secret = saved;
  return false;
}

function emit(link: Link, type: string, data: Json = {}) {
  if (link.stopped) return;
  if (link.queue.length >= MAX_QUEUE) {
    // The host is far behind: it is told that events are missing, and asks for the state again.
    link.queue.length = 0;
    link.queue.push({ seq: ++link.seq, type: "lost", epoch: link.epoch });
    // What was dropped may have said that the conversation changed: it is opened again, as a new generation.
    if (link.open && link.current && type !== "open") open(link, link.current, "resync");
  }
  if (type === "message_update") {
    // A newer state of the message being written takes the place of one that still waits: a host that is behind
    // is sent the last state, not every one. One that is being sent is left as it is.
    const waiting = link.queue.find(event => event.type === "message_update" && event.live === data.live && event.epoch === link.epoch && event.seq > link.sending);
    if (waiting) { Object.assign(waiting, data); void flush(link); return; }
  }
  link.queue.push({ seq: ++link.seq, type, epoch: link.epoch, ...data });
  void flush(link);
}

async function flush(link: Link): Promise<boolean> {
  if (link.flushing) return false;
  link.flushing = true;
  try {
    while (link.queue.length > 0 && !link.stopped) {
      if (!await hello(link)) break;
      const batch: Json[] = [];
      for (let size = 0; batch.length < Math.min(MAX_BATCH, link.queue.length); ) {
        const event = link.queue[batch.length];
        size += JSON.stringify(event).length;
        if (batch.length > 0 && size > MAX_BATCH_TEXT) break;
        batch.push(event);
      }
      link.sending = batch[batch.length - 1].seq;
      const reply = await post(link, "/agent/events", { launch: link.launch, events: batch });
      if (!reply) break;
      if (reply.refusedSize) {
        // The host takes no request this long. Its events are given up, and the host reads the record again.
        link.queue.splice(0, batch.length, { seq: batch[batch.length - 1].seq, type: "lost", epoch: link.epoch });
        continue;
      }
      // The host says the last event it has: the queue drops what it took, whatever this request held.
      const taken = typeof reply.ack === "number" ? reply.ack : batch[batch.length - 1].seq;
      while (link.queue.length > 0 && link.queue[0].seq <= taken) link.queue.shift();
      link.backoff = 0;
      startPolling(link);
    }
  } finally { link.flushing = false; }
  if (link.queue.length > 0 && !link.stopped) {
    link.backoff = Math.min(10000, link.backoff ? link.backoff * 2 : 250);
    clearTimeout(link.timer);
    link.timer = setTimeout(() => void flush(link), link.backoff);
    link.timer.unref?.();
    return false;
  }
  return true;
}

function clip(text: unknown, limit: number): string {
  const value = typeof text === "string" ? text : text === undefined ? "" : JSON.stringify(text) ?? "";
  return value.length > limit ? value.slice(0, limit) : value;
}

// A message as the host shows it: its text and its tool calls. Thinking blocks and images are left out.
function shape(message: any): Json {
  const blocks = typeof message?.content === "string" ? [{ type: "text", text: message.content }] : Array.isArray(message?.content) ? message.content : [];
  const text = blocks.filter((block: any) => block?.type === "text" && typeof block.text === "string").map((block: any) => block.text).join("");
  const shaped: Json = { role: String(message?.role ?? ""), text: clip(text, MAX_TEXT), truncated: text.length > MAX_TEXT };
  const tools = blocks.filter((block: any) => block?.type === "toolCall").map((block: any) => ({ id: String(block.id), name: String(block.name), args: clip(block.arguments, MAX_TOOL_TEXT) }));
  if (tools.length > 0) shaped.tools = tools;
  if (message?.role === "toolResult") { shaped.toolCallId = String(message.toolCallId ?? ""); shaped.toolName = String(message.toolName ?? ""); shaped.isError = !!message.isError; shaped.text = clip(text, MAX_TOOL_TEXT); }
  if (message?.role === "assistant") { shaped.model = message.model; shaped.stopReason = message.stopReason; if (message.errorMessage) shaped.error = clip(message.errorMessage, 2000); }
  if (typeof message?.timestamp === "number") shaped.timestamp = message.timestamp;
  return shaped;
}

// The message a session entry shows in the conversation, or null. Besides the messages themselves, that is what the
// user ran when the agent records it as its own kind of entry, as Oh My Pi does for a skill: the text the user typed
// when the entry keeps it, not the instructions the model received.
function told(entry: any): any {
  if (entry?.type === "message") return ["user", "assistant", "toolResult"].includes(entry.message?.role) ? entry.message : null;
  if (entry?.type !== "custom_message" || entry.display !== true || entry.attribution !== "user") return null;
  return { role: "user", content: typeof entry.details?.prompt === "string" ? entry.details.prompt : entry.content };
}

function identity(session: Session): Json | null {
  try {
    const manager = session.ctx.sessionManager;
    return { sessionId: manager.getSessionId(), sessionFile: manager.getSessionFile() ?? null, leafId: manager.getLeafId() ?? null, cwd: manager.getCwd() };
  } catch { return null; } // the session was replaced: its objects are stale
}

// The entries of the branch the session is on, as the host records them.
function branch(session: Session, before: string | null, count: number): Json {
  const entries: any[] = session.ctx.sessionManager.getBranch();
  let end = entries.length;
  if (before) {
    const index = entries.findIndex(entry => entry.id === before);
    if (index >= 0) end = index;
  }
  const shown = entries.slice(0, end).filter(entry => told(entry) !== null);
  const page = shown.slice(Math.max(0, shown.length - count));
  return { entries: page.map(entry => ({ id: entry.id, parentId: entry.parentId, timestamp: entry.timestamp, ...shape(told(entry)) })), more: shown.length > page.length };
}

function open(link: Link, session: Session, reason: string) {
  const who = identity(session);
  if (!who) return;
  link.epoch++;
  link.open = true;
  session.lastLeaf = who.leafId;
  session.users = [];
  let model: Json | null = null;
  try { model = session.ctx.model ? { provider: session.ctx.model.provider, id: session.ctx.model.id } : null; } catch { /* no model yet */ }
  emit(link, "open", { reason, ...who, model, busy: session.busy, asking: session.prompts > 0, agentVersion: process.env.PI_VERSION ?? null });
}

// The conversation is about to change. The host retires what it holds for it before the change goes on, so that
// nothing written for the old conversation can still be delivered. A host that does not answer in time does not
// hold Pi back: this side refuses deliveries by itself from now on.
async function closing(link: Link, reason: string) {
  if (!link.open) return;
  link.open = false;
  emit(link, "closing", { reason });
  const epoch = link.epoch;
  const deadline = Date.now() + CLOSE_LIMIT;
  while (Date.now() < deadline && !link.stopped && link.queue.some(event => event.type === "closing" && event.epoch === epoch)) {
    await flush(link);
    if (link.queue.some(event => event.type === "closing" && event.epoch === epoch)) await new Promise(resolve => setTimeout(resolve, 50));
  }
}

function startPolling(link: Link) {
  if (link.polling || link.stopped) return;
  link.polling = true;
  void (async () => {
    let failures = 0;
    while (!link.stopped) {
      if (!link.secret && !await hello(link)) { await new Promise(resolve => setTimeout(resolve, Math.min(10000, 500 * ++failures)).unref?.()); if (failures > 20) break; continue; }
      const reply = await post(link, "/agent/poll", { launch: link.launch }, POLL_LIMIT);
      if (!reply) { await new Promise(resolve => { const timer = setTimeout(resolve, Math.min(10000, 500 * ++failures)); (timer as any).unref?.(); }); continue; }
      failures = 0;
      for (const command of Array.isArray(reply.commands) ? reply.commands : []) {
        const result = await run(link, command);
        await post(link, "/agent/result", { launch: link.launch, id: command.id, result });
      }
    }
    link.polling = false;
  })();
}

async function run(link: Link, command: Json): Promise<Json> {
  const id = String(command?.id ?? "");
  // A request asked twice is answered once: the host repeats one whose answer it lost.
  const known = link.results.get(id);
  if (known) return known;
  let result: Json;
  try { result = await execute(link, command); }
  catch (error: any) { result = { status: "failed", reason: clip(String(error?.message ?? error), 500) }; }
  if (command?.type === "send") {
    link.results.set(id, result);
    if (link.results.size > REMEMBERED) link.results.delete(link.results.keys().next().value as string);
  }
  return result;
}

async function execute(link: Link, command: Json): Promise<Json> {
  const session = link.current;
  if (!session) return { status: "refused", reason: "no_session" };
  const who = identity(session);
  if (!who) return { status: "refused", reason: "no_session" };
  if (command.type === "state") return { status: "ok", open: link.open, epoch: link.epoch, ...who, busy: session.busy, asking: session.prompts > 0 };
  // Everything below is about one conversation: the one the host names must be the one this process is in now.
  if (!link.open || command.epoch !== link.epoch) return { status: "refused", reason: "stale", epoch: link.epoch };
  if (command.type === "branch") return { status: "ok", epoch: link.epoch, leafId: who.leafId, ...branch(session, command.before ?? null, Math.max(1, Math.min(200, command.count ?? 50))) };
  if (command.type === "commands") {
    if (!session.provider) return { status: "unavailable" };
    const line = "/" + clip(command.query ?? "", 200).replace(/\s/g, "");
    // A line of its own, never the editor of the terminal: nothing is typed, nothing is shown.
    const found = await session.provider.getSuggestions([line], 0, line.length, { signal: AbortSignal.timeout(2000), force: false });
    const items = (found?.items ?? []).slice(0, 300).map((item: any) => ({ value: clip(item.value, 200), label: clip(item.label ?? item.value, 200), description: clip(item.description ?? "", 1000) }));
    return { status: "ok", prefix: found?.prefix ?? line, items };
  }
  if (command.type === "send") {
    const text = typeof command.text === "string" ? command.text : "";
    if (!text.trim() || text.length > MAX_TEXT) return { status: "refused", reason: "invalid" };
    if (session.prompts > 0) return { status: "refused", reason: "asking" };
    if (who.leafId !== session.lastLeaf && !session.busy) session.lastLeaf = who.leafId;
    // A command of the terminal interface (a screen, a selector) does not run through the session. Which ones those
    // are is asked of this process: listed by its interface, and not among the commands the session runs itself.
    const name = text.startsWith("/") ? text.slice(1).split(/\s/, 1)[0] : "";
    // An agent whose session expands nothing runs every command it lists in its interface only.
    if (name && session.provider && !(link.dialect.expands && session.pi.getCommands().some((known: any) => known.name === name))) {
      const line = "/" + name;
      const found = await session.provider.getSuggestions([line], 0, line.length, { signal: AbortSignal.timeout(2000), force: false });
      if ((found?.items ?? []).some((item: any) => item.value === name)) {
        if (link.current !== session || command.epoch !== link.epoch || !link.open) return { status: "refused", reason: "stale", epoch: link.epoch };
        // In the editor of the terminal, not sent: the user runs it where its screen opens.
        // What the user is typing in the terminal is theirs: it is not replaced.
        if (session.ctx.ui.getEditorText().trim()) return { status: "refused", reason: "editor_in_use" };
        session.ctx.ui.setEditorText(text);
        return { status: "console" };
      }
    }
    const idle = session.ctx.isIdle();
    // The agent's own rule for a message that arrives during a run: it waits for the answer being written and its tool calls.
    const options: Json = idle ? {} : { deliverAs: "steer" };
    if (link.dialect.expands) options.expandPromptTemplates = true;
    // Oh My Pi answers with a promise that ends with the turn: what it says then is in the events, not here.
    void Promise.resolve(session.pi.sendUserMessage(text, options)).catch(() => {});
    return { status: idle ? "delivered" : "queued" };
  }
  return { status: "refused", reason: "unknown_command" };
}

export default function codeAltaLink(pi: any) {
  const link = connect();
  if (!link) return;
  const session: Session = { pi, ctx: null, provider: null, message: null, users: [], lastLeaf: null, prompts: 0, busy: false };

  // Both agents bind this function again for other sessions of the process: Pi for the one that replaces this one,
  // Oh My Pi for each sub-agent it starts. Only the session the terminal shows is reported.
  const on = (name: string, handler: (event: any, ctx: any) => unknown) =>
    pi.on(name, async (event: any, ctx: any) => { if (name === "session_start" || link.current === session) return handler(event, ctx); });

  const sendUpdate = () => {
    const state = session.message;
    if (!state || !state.pending) return;
    const shaped = shape(state.pending);
    state.pending = null;
    state.sent = Date.now();
    emit(link, "message_update", { live: state.live, ...shaped });
  };

  on("session_start", async (event: any, ctx: any) => {
    // Only the interactive interface has a Console to switch with, and only its own agent is the conversation of the terminal.
    if (ctx.mode !== "tui" || ctx.agent?.kind === "sub") return;
    session.ctx = ctx;
    link.current = session;
    // Pi gives this factory the provider of its own "/" menu and calls it again each time it builds the menu
    // (a reload, a setting): the provider is returned as it is, and kept to be asked what the menu would show.
    ctx.ui.addAutocompleteProvider((current: any) => { session.provider = current; if (link.open) emit(link, "commands_changed"); return current; });
    open(link, session, String(event.reason ?? "startup"));
  });

  on("session_before_switch", async (event: any) => { await closing(link, String(event.reason ?? "switch")); });
  on("session_before_fork", async () => { await closing(link, "fork"); });
  // Oh My Pi goes on with the same binding after a change, where Pi binds a new one: it says when the change is done.
  on("session_switch", async (event: any) => { open(link, session, String(event.reason ?? "switch")); });
  on("session_before_branch", async (event: any) => { await closing(link, String(event.reason ?? "branch")); });
  on("session_branch", async (event: any) => { open(link, session, String(event.reason ?? "branch")); });
  on("session_clear", async () => { await closing(link, "clear"); open(link, session, "clear"); });
  on("session_before_tree", async () => { await closing(link, "tree"); });
  on("session_tree", async () => { if (session.ctx) open(link, session, "tree"); });
  on("session_compact", async () => { if (session.ctx) { await closing(link, "compact"); open(link, session, "compact"); } });
  on("session_shutdown", async (event: any) => {
    await closing(link, String(event.reason ?? "shutdown"));
    if (session.message) clearTimeout(session.message.timer);
    if (link.current === session) link.current = null;
    if (event.reason === "quit") { emit(link, "exit"); await flush(link); }
  });

  // A change that was announced and did not happen (another extension refused it, the user left the tree): the next
  // thing the session does shows it is still there, and it is opened again as a new generation.
  const alive = () => { if (!link.open && session.ctx && link.current === session) open(link, session, "resumed"); };

  on("agent_start", async () => { alive(); session.busy = true; emit(link, "state", { busy: true, asking: session.prompts > 0 }); });
  on(link.dialect.settled, async (event: any) => { session.busy = false; emit(link, "state", { busy: false, asking: session.prompts > 0, aborted: !!event.aborted }); });
  on("ui_prompt_start", async (event: any) => { session.prompts++; emit(link, "state", { busy: session.busy, asking: true, prompt: String(event.kind ?? "") }); });
  on("ui_prompt_end", async () => { session.prompts = Math.max(0, session.prompts - 1); emit(link, "state", { busy: session.busy, asking: session.prompts > 0 }); });
  // Oh My Pi asks for approvals and plan reviews in its terminal, and says so.
  for (const asks of ["tool_approval_requested", "plan_review_requested"]) on(asks, async () => { session.prompts++; emit(link, "state", { busy: session.busy, asking: true, prompt: asks }); });
  for (const answered of ["tool_approval_resolved", "plan_review_resolved"]) on(answered, async () => { session.prompts = Math.max(0, session.prompts - 1); emit(link, "state", { busy: session.busy, asking: session.prompts > 0 }); });
  on("model_select", async (event: any) => { emit(link, "model", { model: event?.model ? { provider: event.model.provider, id: event.model.id } : null }); });

  on("message_start", async (event: any) => {
    alive();
    const role = event.message?.role;
    if (role !== "user" && role !== "assistant") return;
    const live = ++link.live;
    if (role === "user") { session.users.push(live); emit(link, "message_start", { live, ...shape(event.message) }); return; }
    if (session.message) clearTimeout(session.message.timer);
    session.message = { live, pending: null, sent: 0, timer: null };
    emit(link, "message_start", { live, ...shape(event.message) });
  });
  on("message_update", async (event: any) => {
    const state = session.message;
    if (!state || event.message?.role !== "assistant") return;
    // The whole message so far, at most every UPDATE_PACE: a state that is lost is repaired by the next one.
    state.pending = event.message;
    const wait = UPDATE_PACE - (Date.now() - state.sent);
    if (wait <= 0) sendUpdate();
    else if (!state.timer) { state.timer = setTimeout(() => { state.timer = null; sendUpdate(); }, wait); state.timer.unref?.(); }
  });
  on("message_end", async (event: any) => {
    const state = session.message;
    if (!state || event.message?.role !== "assistant") return;
    clearTimeout(state.timer);
    state.pending = null;
    emit(link, "message_end", { live: state.live, ...shape(event.message) });
  });

  on("tool_execution_start", async (event: any) => { emit(link, "tool_start", { toolCallId: String(event.toolCallId), name: String(event.toolName), args: clip(event.args, MAX_TOOL_TEXT) }); });
  on("tool_execution_end", async (event: any) => {
    const content = Array.isArray(event.result?.content) ? event.result.content.filter((block: any) => block?.type === "text").map((block: any) => block.text).join("") : "";
    emit(link, "tool_end", { toolCallId: String(event.toolCallId), name: String(event.toolName), isError: !!event.isError, text: clip(content, MAX_TOOL_TEXT), durationMs: event.durationMs ?? null });
  });

  // The turn is recorded: the entries the session wrote since the last one the host knows, and which of the messages
  // shown while they were written each entry is. The pairing is by identity and by order, never by text.
  on("turn_end", async (event: any) => {
    if (!session.ctx || !link.open) return;
    const state = session.message;
    session.message = null;
    let entries: any[];
    try { entries = session.ctx.sessionManager.getBranch(); } catch { return; }
    const from = session.lastLeaf ? entries.findIndex(entry => entry.id === session.lastLeaf) + 1 : 0;
    const added = entries.slice(from).filter(entry => told(entry) !== null);
    const users = session.users.splice(0);
    // Pi names the entry of the message of the turn. Oh My Pi does not: a turn records one assistant message, the last one added.
    const written = event.messageEntryId ?? added.findLast(entry => entry.message?.role === "assistant")?.id;
    const recorded = added.map(entry => {
      const shaped: Json = { id: entry.id, parentId: entry.parentId, timestamp: entry.timestamp, ...shape(told(entry)) };
      if (entry.id === written && state) shaped.live = state.live;
      else if (entry.message?.role === "user" && users.length > 0) shaped.live = users.shift();
      return shaped;
    });
    const leaf = entries.length > 0 ? entries[entries.length - 1].id : session.lastLeaf;
    session.lastLeaf = leaf;
    emit(link, "recorded", { leafId: leaf, entries: recorded });
  });
}
