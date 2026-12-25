import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import type { TerminalAgentEvent, TerminalAgentQuestion, TerminalAgentStateItem } from "#neoastra";
import "./terminal.css";
import { AgentChat } from "./AgentChat";
import { createAgentChats, type AgentChatApi } from "./agentChats";

// The Chat of an agent the test plays: `fixture.ask` puts a question in front of the user, `fixture.finish` says what came of the oldest answer that waits.
let push = (_event: TerminalAgentEvent) => {};
const waiting: ((reply: { status: string; reason: string | null }) => void)[] = [];
const answers: string[] = [];
const api = {
  watch: async () => (async function* () {
    const queue: TerminalAgentEvent[] = [];
    let wake = () => {};
    push = event => { queue.push(event); wake(); };
    while (true) {
      if (queue.length === 0) await new Promise<void>(resolve => { wake = resolve; });
      while (queue.length > 0) yield queue.shift()!;
    }
  })(),
  answer: (request: { question: string; answer: string }) => { answers.push(`${request.question}:${request.answer}`); return new Promise(resolve => { waiting.push(resolve); }); },
} as unknown as AgentChatApi;
const chats = createAgentChats(api);
chats.connect("epoch");

const state = (question: TerminalAgentQuestion | null): TerminalAgentStateItem => ({
  agent: "claude", name: "Claude Code", launch: "launch-1", generation: 1, state: question ? "asking" : "working", linked: true, consistent: true, sessionId: "s", model: null,
  processId: 7, processStarted: "1", more: false, commandsRevision: 1, capabilities: [{ id: "submit", state: "supported", reason: null }], question });
Object.assign(window, { fixture: {
  answers,
  ask: (question: TerminalAgentQuestion | null) => push({ reset: false, state: state(question), rows: [] }),
  finish: (status: string, reason: string | null) => waiting.shift()!({ status, reason }),
} });

document.documentElement.classList.add("bp6-dark");
createRoot(document.getElementById("root")!).render(<StrictMode>
  <main style={{ position: "relative", width: 340, height: 720 }}><AgentChat chats={chats} id="t1" name="Claude Code" active onConsole={() => {}} /></main>
</StrictMode>);
