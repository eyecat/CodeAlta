---
status: design
---

# Live Console ↔ Chat switching for terminal agents

Branch `live-console-chat-switching`, from `origin/main` 5e4d965a3.

## Why

A coding agent that runs in a terminal of CodeAlta (Pi, Claude Code, Codex...) can only be read and driven through
its own terminal interface. The user wants a second presentation of the same running agent, a graphical Chat, and to
go from one to the other during a turn. The agent process is never restarted, resumed or doubled: the view is a
preference of the tab, the terminal agent stays the only execution engine.

## What changes for the user

- **New agent terminal.** The terminal list and the header of a terminal offer the agents found on the `PATH`. One
  starts as the program of a new terminal, in the folder of the project.
- **Console / Chat selector** in the header of an agent terminal, per tab. Console is the terminal as today. Chat
  shows the conversation of the same process: recorded messages, the answer being written, tool calls, and a composer.
- **The composer** sends to the running agent. It says what the agent did with the message (sent, queued behind the
  running answer, refused, uncertain) and never sends twice by itself.
- **The `/` picker** of the composer lists what this running agent offers, as the agent reports it. Nothing is listed
  for an agent that cannot report it; `/name` can still be typed.
- **Honest partial support.** What an agent cannot give is said in Chat (no live text, no safe sending, no command
  list), each on its own, and Console always works.

## Invariants

1. A view change calls nothing that reaches the process: no write, no resize, no signal, no attach of a second
   engine. It is page state only.
2. The terminal runtime (`DesktopTerminal`) stays the only owner of the PTY and the process. Nothing new starts,
   stops or replaces the program of a terminal.
3. Chat never starts an agent process, an RPC/ACP/SDK session, a resume or a fork to get data.
4. Automated input is written only to a target the host verified at the moment of the write. Unknown means disabled.
5. No command, skill or template name is written in CodeAlta's source or resources.
6. Nothing is added to the model's context: no prompt, skill or tool. The integration only observes, and delivers
   what the user wrote.

## What exists (5e4d965a3)

| Concern | Where | State |
| --- | --- | --- |
| PTY and process | `CodeAlta.Core/Terminals` (`PseudoTerminal`, Unix `posix_spawn` in a new session, ConPTY) | Reused as is, plus the start time of the process |
| Terminal runtime | `Desktop/Terminals/DesktopTerminals.cs`, `DesktopTerminal.cs` | Reused. Lives without a window; `Create(request, program)` already runs one program in the place of a shell |
| Host-side screen | `TerminalScreen` (modes, alternate screen, OSC 133/633), `TerminalHistory` (2 MB) | Reused: bracketed-paste mode for the PTY input route, screen text for the preview |
| Window clients | `TerminalFeed`, `Desktop/Rpc/TerminalsRpc.cs`, `frontend/src/terminal/terminalHub.ts` | Reused. Detach keeps the program; attach replays |
| Tab | `frontend/src/terminal/TerminalPanel.tsx`, `terminalWorkspace.ts` | Extended with the selector; xterm stays mounted under Chat |
| Timeline rendering | `frontend/src/timeline.ts` (`TimelineItem`), `TimelineMessage`, `ToolCallViews`, `MarkdownContent` | Reused through a mapping from agent messages to `TimelineItem` |
| Prompt editor and picker shell | `PromptEditor.tsx`, `promptPicker`, `SkillPromptPicker.tsx` | Editor reused; a new picker fed by the agent, same shell |
| Session composer | `OwnedSessionPanel.tsx` | Not reused: bound to CodeAlta sessions, journals and permissions |
| Claude Code, ACP, Codex executors | `CodeAlta.Agent.Claude`, `CodeAlta.Plugin.Acp`, `CodeAlta.Plugin.CodexCli` | Untouched and separate: they own their own processes |
| Claude Code transcripts | `ClaudeCodeTranscriptReader`, `ClaudeCodeLiveSessions` | Candidate recorded-history reader of the Claude Code adapter |

Missing today: any notion of an agent in a terminal, the identity of the process beyond its PID, a check of the
target before a write, a channel from the agent to the host, a chat view of a terminal, an agent's command list.

## Design

```
page                        host (alta)                               agent process (PTY child)
TerminalPanel               DesktopTerminal ── PTY ────────────────── pi / claude / codex ...
 ├ Console (xterm) ─ terminals RPC ─┘   │                               │
 └ Chat ─ terminalAgents RPC ─ TerminalAgent ── TerminalAgentLink ──── per-launch extension or hooks
            (snapshot, watch,     ├ adapter (capabilities)   (loopback, token of the launch)
             send, commands)      ├ LiveConversation
                                  └ InputRouter
```

### Launch: the agent is the program of the terminal

`DesktopTerminals.Create(request, program)` starts the agent directly, so the child of the PTY is the agent, not a
shell. Its identity is `(terminal id, launch id, PID, process start time)`, taken by the host when it starts the
process: nothing is self-reported. The launch id is a random value made for each start; a terminal has one launch, so
"the agent was replaced in the same terminal" cannot happen without a new launch id. When the program ends, the agent
is gone and Chat becomes read-only over what it last knew.

An agent typed by hand in a shell terminal is not recognized in this version: it gets Console only. Recognizing it is
a later adapter concern (foreground process of the PTY), kept out so that the first version never guesses a target.

### `ITerminalAgentAdapter` (host, `Desktop/Terminals/Agents`)

One adapter per agent; the page has no agent names in its logic.

- `Detect()`: the executable on the `PATH`, its version (`--version`), whether the version is one the adapter knows.
- `Launch(context)`: the `TerminalProgram` (arguments, environment) with what the adapter loads per launch: an
  extension file or a settings file written under the state root, never the user's configuration.
- `Capabilities`: one state per capability below, which the adapter updates during the session.
- Optional parts, each its own interface: recorded history reader, link event translator, input route, command source.

A new agent is a new adapter class registered in one list.

### Capabilities

`History`, `LiveText`, `ToolEvents`, `Lifecycle`, `Identity`, `Submit`, `BusyInput`, `Commands`, `Skills`,
`Approvals`, `Model`. Each is `supported`, `unavailable`, `temporarily_unavailable`, `denied` or `unknown`, with a
short reason. They travel with every snapshot, so they change during a session (the link drops, an approval opens, the
program ends).

### `TerminalAgentLink`: the channel from the agent to the host

A loopback HTTP endpoint of the host (`127.0.0.1`, port chosen by the system), started with the first agent terminal.

- **Credential.** A random 256-bit token per launch, given to the program in its environment with the URL. A request
  names its launch id and carries the token; the endpoint maps the token to exactly one launch.
- **The token is not proof of the sender.** Tools and subprocesses of the agent inherit the environment. So: the
  extension removes both variables from `process.env` as it loads, before any tool runs. The first `hello` of a
  launch must come within the start window and names the PID, which the host compares with the PID and start time it
  recorded itself; the link then issues a second secret known only to that connection, and every later request needs
  it. A second `hello` for a launch that has one is refused. Where an agent only offers hooks that run as child
  processes (no in-process code), the hook's parent chain is checked against the recorded PID instead.
- **Direction.** Events go from the agent to the host as `POST`. Commands of the host (deliver this message, list the
  commands, give the branch) are answered through one long-poll of the extension, so the agent needs no listener.
- **Bounds.** Body size, event rate and queue length are bounded; an unknown event type, a wrong launch, a bad
  sequence or an oversized body is dropped and counted. The extension never waits for the host beyond a short
  timeout, retries events with backoff from its own bounded queue, and does nothing when the host is gone: the agent
  runs the same without CodeAlta.

### Generation: which conversation the agent is in

The host keeps a `generation` per launch: a counter that only grows. A view switch never changes it. It changes when
the conversation the process is in changes: another session, a fork, another branch (leaf) of the same session, a
reload, a compaction that rewrites what precedes, the end of the program.

- **Close before change, acknowledged.** The extension reports `closing(generation)` from the *before* event of the
  agent (Pi: `session_before_switch`, `session_before_fork`, `session_before_tree`, `session_shutdown`) and waits for
  the host's acknowledgement, with a bound, before it lets the transition go on. The host retires the generation
  first, then answers. If the host does not answer in time the transition goes on, and the extension reports the
  generation closed from then on in every request, so a late delivery is refused by the extension itself.
- **A cancelled transition** is reported as `reopened(same identity)` and gets a new generation; no timer decides it.
- **Open is idempotent and ordered.** `open` carries the sequence number of the connection and the native identity
  (session id, session file, leaf id). An `open` older than the current generation is dropped. A `close` for a launch
  that has no verified `hello` is dropped.
- **A lost first `open`** is repaired: every event carries the native identity, so the host asks for `open` again
  when an event names an identity it does not hold.

### `LiveConversation` (host, per launch)

Holds, for the current generation only: the recorded messages of the branch (a bounded window, older ones paged from
the reader), the provisional assistant message, tool activity, the lifecycle state (`idle`, `working`, `asking`,
`unknown`), model and thinking level when reported.

- Events carry a sequence number per connection. Duplicates and older numbers are dropped. A gap marks the state
  stale and asks the extension for a snapshot, instead of guessing.
- The provisional message has the identity the agent gives it while it streams (Pi: the message object of
  `message_start`, numbered by the extension). Updates are coalesced to at most one every 50 ms and sent as the
  whole text so far up to a bound, as a suffix beyond it.
- When the durable record arrives (Pi: `turn_end.messageEntryId`), the provisional row is replaced by the record with
  the same row key, so the page keeps its DOM node and its scroll. Reconciliation is by that identity only, never by
  text: two identical answers stay two rows.
- `asking` wins over `working` until an explicit end of the prompt; lifecycle events are applied by sequence, so a
  late `working` cannot undo a newer `asking`. A link that dropped leaves the state `unknown`, which disables sending.
- Text is plain Markdown source from the agent's message blocks, never terminal output. The page renders it through
  the Markdown boundary CodeAlta already uses, which removes control characters.

### Recorded history

Read without a second engine, by what the adapter offers, in this order: the running process itself (Pi: the extension
answers `branch` from `ctx.sessionManager.getBranch()`, paged), a supported file format read by a parser of the
adapter (Claude Code: `ClaudeCodeTranscriptReader`), nothing. The composer and the history of a generation are shown
only once both name the same native identity.

### `InputRouter`

Two routes, chosen by the adapter:

1. **In-process** (preferred): the host asks the extension to deliver the text with the generation it was written
   for. The extension checks, in the agent's own process and at the moment of delivery, that the session and leaf are
   still the ones of that generation and that no prompt is open, then calls the agent's API (Pi:
   `pi.sendUserMessage`, with `deliverAs: "followUp"` while a run is active) and answers what happened.
2. **PTY** (when an agent has no API): bracketed paste only when the program asked for it (mode 2004), then Enter as
   a second write. Before each of the two writes, under the lock of the terminal, the router checks: the launch is
   the same, the process runs and has the recorded start time, the generation is the same, the lifecycle is `idle` (or
   `working` for an agent whose queueing was verified), no approval is open. A failure after the paste leaves the
   text in the agent's input line and reports `pasted_not_submitted`; nothing is retried.

Results: `refused` (with why), `delivered`, `queued`, `pasted_not_submitted`, `uncertain`. `uncertain` is what a call
whose answer was lost becomes; the draft is kept and nothing is resent. A request carries an id the extension
remembers, so a repeated request is answered with the first result instead of a second delivery.

What "sent while busy" means is the agent's own rule and is said as such. Pi: a message sent during a run waits for
the current answer and its tool calls, then guides the next answer; it does not interrupt the request in flight.
Interrupt, Escape and approval answers are not offered from Chat in this version: Console is one click away.

### Drafts

The draft store is a module of the page, outside the panel, keyed by terminal id. A draft records the target it was
started for (launch id, generation) or `unknown`. A draft whose target is no longer current is kept and shown as
written for another conversation; the user chooses to send it here or to discard it. A draft started with an unknown
target never takes a target by itself. While a send is in flight the editor is read-only.

### Commands

`ICommandSource.ListAsync(query)` returns rows of `{ insert, label, description, hint, kind }`, where `kind` is a
safe category (`command`, `template`, `skill`, `extension`), never a path. Sources by adapter:

- **Pi: the autocomplete provider of the running interface.** The extension registers a provider factory
  (`ctx.ui.addAutocompleteProvider`) that returns the provider it is given unchanged and keeps a reference. To list,
  it calls `getSuggestions(["/" + query], 0, length)` on that reference: a virtual line, nothing typed in the
  terminal. Checked on Pi 1.11.0: the result has the built-in commands, the prompt templates, the extension commands
  and the skills (`skill:<name>`), with Pi's own filtering (`/zeb` finds `skill:zebra-probe`), and Pi calls the
  factory again each time it rebuilds the list (reload, settings), so the reference follows.
- Other agents: their own registry where one is reachable in-process, else the resource discovery the agent itself
  documents, limited to the scope of the running session, else no list.

The page caches a list per (launch, generation) and asks again when the agent reports a change. An empty or failed
list closes the picker; typing goes on.

### RPC `terminalAgents` (page to host)

Epoch-checked like `terminals`. `agents` (what can be started), `start`, `snapshot(terminal)`, `watch(terminal)`
(invalidation events with a revision, then the page reads the snapshot or the changed rows), `older(terminal, cursor)`,
`send(terminal, launch, generation, requestId, text)`, `commands(terminal, launch, generation, query)`. Message bodies
are returned only to the window that asks for that terminal; the watch carries no bodies for other terminals.

### Page

- `TerminalPanel` gets a segmented `Console | Chat` control when the terminal is an agent's, with icons alone under a
  width where the labels would be cut. The choice is kept per tab in the page.
- Chat is a sibling of `.terminal-host`, not a replacement: the host element stays mounted with `visibility: hidden`
  and `inert`, so xterm keeps its size, sends no resize and takes no focus or pointer. `hub.show` stays true while
  the tab is shown, so the host goes on treating the terminal as viewed.
- The Chat surface has an opaque background from an existing theme variable, checked in both themes.
- Back to Console: remove `inert`, focus xterm, `fit()`.
- Scroll: Chat follows the end only while the user is at the end.
- The picker: opens on `/` as the first character of the draft only; listbox semantics; Up/Down, Tab/Enter insert
  into the draft, Escape closes; ignores keys during IME composition; closes when it cannot show one row.

## Pi adapter (reference)

Verified on `@earendil-works/pi-coding-agent` 1.11.0, documented extension API.

| Need | Mechanism |
| --- | --- |
| Load per launch | `pi -e <file>` with a file written under the state root. User extensions, skills and settings load as usual |
| Identity | `ctx.sessionManager.getSessionId()`, `getSessionFile()`, `getLeafId()` |
| Live text | `message_start`, `message_update`, `message_end` |
| Tools | `tool_execution_start`, `tool_execution_update`, `tool_execution_end` |
| Lifecycle | `agent_start`, `agent_settled` (final idle), `ui_prompt_start`, `ui_prompt_end` (waiting for the user) |
| Durable identity of a message | `turn_end.messageEntryId`, `toolResultEntryIds` |
| Conversation changes | `session_before_switch`, `session_before_fork`, `session_before_tree`, `session_tree`, `session_compact`, `session_shutdown`, `session_start` (with its reason) |
| History | `ctx.sessionManager.getBranch()` in the running process |
| Input | `pi.sendUserMessage(text, { deliverAs, expandPromptTemplates: true })` |
| Commands | The provider observer above |

Known limits to state in Chat: Pi's built-in interactive commands (`/model`, `/tree`, `/settings`...) open screens of
the terminal interface and do not run through `sendUserMessage`; Chat lists them as the agent does and, when one is
sent, says it opens in Console and switches there with the text in Pi's editor, unsent. The project trust question
Pi asks at startup comes before any extension event: until `session_start` arrives, Chat shows that the agent waits
in Console.

## Capability matrix (researched 2026-12-24 and 25)

What each agent can give through a mechanism it supports, for a process started as the program of a terminal. Evidence:
**R** run on the real CLI here, **S** read in its source, **D** its documentation only. Pi, Oh My Pi and Codex are the adapters built: their rows were run end to end
in the developer instance where they say R. Every other row is a plan until its adapter passes the acceptance scenario.

| Agent (version) | History | Live text | Tool events | Lifecycle | Identity | Submit | While busy | Commands | Skills | Approvals |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Pi 1.11.0 | yes, in process (R) | yes (R) | yes (D; no tool ran in the live scenario) | yes (R) | session, file, leaf (R) | in-process API (R) | waits for the answer and its tools (R) | full native list (R) | in the list, expanded when sent (R) | extension prompts only (D) |
| Oh My Pi 19.8.14 | yes, in process (R) | yes (R) | yes (S; no tool ran in the live scenario) | yes (R) | session, file, leaf (R) | in-process API (R) | steers: taken after the current answer (R) | full native list (R) | in the list; run in Console, the API expands none (R) | own events, handled (S; none asked in the live scenario) |
| Codex CLI 0.180.0 | yes, from the app-server (R) | yes (R) | yes, shell commands (R); patches and MCP calls (S) | yes (R) | thread, followed through `/new` and `/resume` (R) | protocol, on the connection of the interface (R) | joins the turn: the request in flight is aborted and restarts with the message (R) | none: the app-server lists none (R) | not offered | yes: Chat waits, the answer is given in Console (R) |
| Grok Build 1.0.116 | yes (S) | leader mode only (S) | leader mode (S) | yes (S) | session; no branch id | leader mode (S) | queues; steer by setting (S) | server commands; pager-local ones not (D) | yes (S) | leader mode (S) |
| Claude Code 2.1.358 | transcript file named by the hooks (R) | by completed lines, `MessageDisplay` (R) | yes, hooks (R) | yes: `SessionStart`, `SessionEnd`, `Stop` (R) | session id, followed through `/clear` (R); `/resume` (D) | terminal paste, acknowledged by `UserPromptSubmit` (R) | queued by Claude Code, taken after the answer (R) | command and skill files of the project and the user (R); built-in and plugin commands are not listed | in that list, expanded when sent (R) | yes, answered from the host by the `PermissionRequest` hook, questions included (R) |
| Antigravity CLI 1.6.4 | internal RPC (R); transcript file (R) | internal RPC (R); none on the documented route | RPC (R); transcript (R) | log and stream, or the `title` command (R) | conversation id, followed through `/clear` and `/resume` (R) | terminal paste, acknowledged by the step (R) | queued by the agent (R) | RPC list of 11 (R); the commands of its interface are listed nowhere | RPC (R) | detected (R); answered by RPC (R) or in Console |
| Factory Droid 1.41.0 | format undocumented | unknown | yes (D) | partial (D) | session and source (D) | terminal only | after the next tool call (D) | none for a live process | none for a live process | yes (D) |
| Amp 0.0.1798142443 | server read (R help) | no | local tools only (D) | yes, with a plugin (D) | thread (D) | with a plugin (D) | steers by default (D) | no API | not for the session | yes, with a plugin (D) |
| ZCode 4.2.0 (CLI 0.18.4) | SQLite, unstable schema (S) | no | hooks in user config only (S) | same | same | terminal only | unverified | not for the session | not for the session | hooks in user config only |

## Other adapters

Ordered by what can be built without leaving the invariants.

- **Oh My Pi (built).** A second adapter, `OmpTerminalAgentAdapter`, on the same link file as Pi (`omp -e`): the
  launch says which agent it is (`CODEALTA_AGENT_KIND`) and the file picks a dialect. What differs, checked on omp
  19.8.14: a session is replaced in place (`session_switch`, `session_branch`, `session_clear`) without a new
  `session_start`; a run ends with `agent_end`; a turn does not name its entry; approvals have their own events
  (`tool_approval_requested`/`_resolved`, `plan_review_requested`/`_resolved`); the extension is bound again to every
  sub-agent, so only `ctx.agent.kind === "main"` reports. `sendUserMessage` steers while the agent works and expands
  no skill or template (the model would get the literal text), so every command of the list is put in the Console
  editor instead of being sent. A skill run in Console is recorded as a `custom_message` attributed to the user:
  Chat shows the text the user typed. The same autocomplete observer gives the native list (104 entries).
- **Claude Code (built: `ClaudeLink`, `ClaudeConversation`, `ClaudeTerminalAgentAdapter`; run on 2.1.358 with a mock model on 2026-12-25).** The shape is Alma's,
  which reads the transcript and types into the terminal, with hooks added where Alma reads the screen. One settings
  file per launch, given with `--settings`, holds the hooks; nothing is installed in the user's configuration.
  - Binding: `SessionStart` gives the session id, the transcript path and the source (`startup`, `resume`, `clear`,
    `compact`, `fork`). It supports command hooks only, so a small sender posts it to the link; every other hook is
    of type `http` with the token in a header taken from an allowed variable. `/clear` gave `SessionEnd` (`clear`)
    then `SessionStart` (`clear`) with a new id and file: a new generation.
  - Recorded history: the transcript, with `ClaudeCodeTranscriptReader`, followed from a byte offset.
  - Live text: `MessageDisplay`, by batches of completed lines (`turn_id`, `message_id`, `index`, `final`, `delta`).
    Its ids are not those of the transcript, so the provisional row is replaced by position in the turn.
  - Tools: `PreToolUse`, `PostToolUse`, `PostToolUseFailure`.
  - Submit: the PTY route (bracketed paste, then Enter). `UserPromptSubmit` carries the prompt and is the
    acknowledgement: `delivered` when it arrives, `pasted_not_submitted` when it does not. A message sent during an
    answer was queued by Claude Code, acknowledged at once and given to the model once, after the answer.
  - Approvals: a `PermissionRequest` hook held by the host. The dialog shows in Console at the same time; an
    `allow` from the hook dismissed it and ran the tool; an answer given in Console first ran the tool and the late
    answer of the hook did nothing; a lost hook connection left the dialog in Console. `AskUserQuestion` was
    answered the same way with `updatedInput.answers`. `ExitPlanMode` is documented to work alike and was not run.
  - Commands: the owner chose the scoped file read. The list after a slash is read from the command and skill
    files of the project's and the user's `.claude` folders (`ClaudeCommands`); built-in commands and those of
    plugins are not listed, and a `/name` that is not in the list is pasted in Console unsent. An `initialize`
    control request to a headless run of the same binary returned 51 commands without a model request, but the
    brief (section 12) forbids starting another agent only to list commands, so it is not used. A pasted `/quokka penguin` was expanded by Claude Code
    (`UserPromptExpansion`); a command that opens a menu (`/model`) is put in Console instead.
  - Interrupt: Escape through the PTY aborted the request in flight. Model changes: `PostModelSwitch` (D).
  - Run live after the second review: a refused send in shell mode and over an unfinished line, a paste of seven
    lines (the program wraps it in `<pasted_content>`, which is taken off again), Allow, Deny and a choice from Chat,
    the same answered or cancelled in Console, `/clear`, `/compact`, `/resume`, `/exit`, in a terminal of 6 rows.
  - Not run: sub-agents, plan mode, Windows, a real provider.
- **Antigravity CLI (built: `AntigravityLink`, `AntigravityConversation`, `AntigravityTerminalAgentAdapter`; run on
  1.6.4 with a mock Gemini endpoint on 2026-12-25).** A native binary with its own language server, not a fork of
  Gemini CLI. The owner chose the internal RPC with the documented surfaces as the fallback.
  - Launch: `ANTIGRAVITY_SERVER_CSRF_TOKEN` in the environment, `--log-file` and `--settings` with a `title`
    command that writes the state the program tells it (version, conversation, transcript path, agent state) in a
    file of the launch. The command prints nothing, so no title is set; it replaces a `title` command of the user's
    own settings for that launch. Nothing is written in the user's configuration.
  - Route: the version the program reports decides. With a version in `AntigravityLink.ServerVersions` (1.6.4) and
    a port line in the log, the server of the interface's own process is used. Any other version, a server that
    does not appear within 15 seconds or one that stops answering is read from the documented surfaces.
  - Server route: the conversation the interface shows is the last `Streaming conversation <id>` line of the log
    (no call tells it); `StreamAgentStateUpdates` gives the steps (first frame is the record, text is cumulative);
    `GetSlashCommands` and `GetAllSkills` give the list after a slash (11 entries in the run; the commands of the
    interface itself are listed nowhere and are put in Console); `HandleCascadeUserInteraction` answers a
    permission or a question with one choice, with a body built only from the step, because a body the server does
    not expect is read as a refusal.
  - Documented route: state and conversation from the state file, the record from the transcript the program
    writes per completed step. No text while it is written, no list after a slash, questions answered in Console.
  - Input on both routes: bracketed paste in the terminal, Enter once the screen shows the paste, delivered when
    the step of the message appears, `queued` while the agent works. `SendUserCascadeMessage` is not used: the
    first message of a conversation fails without a model and it is not verified that the model and mode chosen in
    the interface apply.
  - Run live: switch during an answer, busy send queued once, list after a slash, `/plan` sent, `/model` put in
    Console, Allow, Deny and a choice answered from Chat, `/clear`, `/resume`, `/exit`, same PID throughout.
    The documented route was run with the same binary started without its server (no credential, no log): the
    message appears when done, a busy send is queued, a permission shows as "waits for an answer in Console" and
    was answered there, the list after a slash is empty, `/clear` and `/exit` are followed. A version other than
    1.6.4 was not available to run: that choice is covered by a host test only.
  - Known: the agent gives the commands it runs `ANTIGRAVITY_LS_ADDRESS` and `ANTIGRAVITY_CSRF_TOKEN` by itself, so
    a command the agent runs can call its server. `/compact` and a `/resume` before the first prompt were run after
    the second review. Not run: Windows, a real provider, sub-agents.
- **Factory Droid.** Hooks given per launch with `--settings`; they are commands, so a small sender posts to the link
  and the parent chain of the sender is checked. Lifecycle, tools, identity and approvals. No history (the format is
  not documented), no live text, input through the PTY route, no picker. Chat is then a status and activity view;
  whether that is worth showing is decided when it is built.
- **Codex CLI (built).** The interactive interface is a client of an app-server. `CodexTerminalAgentAdapter` starts
  it on one the host runs for the launch, through a relay of the host (`CodexRelay`): `codex app-server` on its
  standard streams, and the interface with `--remote ws://127.0.0.1:PORT --remote-auth-token-env`. The relay passes
  every message on unchanged and a `CodexConversation` reads them into the events every agent reports with.
  - **Why a relay and not a second client.** The second-client attach was proven first (2026-12-24: a second
    WebSocket client on `--listen unix://PATH` received the turn in progress and every delta). It cannot know which
    thread the Console shows: `/new` is broadcast (`thread/started`), but `/resume` of a thread tells another client
    nothing reliable, so Chat could send to a thread the Console no longer shows. Through the relay the host sees
    the interface ask (`thread/start`, `thread/resume`, `thread/fork`, `thread/unsubscribe`) and the answers.
  - **Checked on the real 0.180.0 binary, in the developer instance.** The interface accepts only `ws://host:port`
    (no path), so each launch has its own loopback port. The threads the interface opens for itself (a title) are
    `ephemeral` and are ignored. A request of the host on the same connection (`turn/start`) is shown by the
    interface with its answer; its response is kept from the interface. `turn/steer` aborts the model request in
    flight and the next one carries both messages; the partial answer is not in the thread, so its row is
    withdrawn (`message_discard`). An approval (`item/commandExecution/requestApproval`) makes Chat wait until the
    interface answers it. The record is read with `thread/turns/list` (`itemsView: full`), which a thread that has
    no turn yet refuses. There is no `thread/queue/add`: a message sent while Codex works can only join the turn.
  - **After the independent review (2026-12-25, 15 findings, all addressed).** The app-server is started through
    `ChildProcess`; one task writes a bounded queue to it, so no lock is held across a pipe and exit cannot hang on
    one; its output is read as bounded lines. A frame of the interface is queued before the state it changes is told.
    A message is sent once: a rejection (`-32600`) is "failed", any other error or an answer that names no turn is
    "uncertain", and a request the app-server did not answer in 30 s is forgotten. `thread/reverted` and
    `thread/compacted` close the conversation and open another one in the same thread, so a draft for the history
    before is held. Request identifiers are compared by value. A resume of the thread shown tells its status and
    model again; `thread/settings/updated` tells the model. The record is read by pages until the rows asked for are
    there (8 pages at most). When the relay cannot follow (unreadable frame, full tables, an identifier of the host
    used by the interface) it stops Chat and keeps passing messages. A relay stays registered until what it ran has
    ended, and an exit waits for it.
  - **Still open from that review.** If the app-server exits by itself, processes it started and detached are not
    ended: its exit is watched and its tree is ended while it lives, but there is no process group or job for it.
    A process of the same user that can read the environment of the interface could connect first with its token.
  - **Limits.** The app-server lists no command of the interface and skills are named with `$`, not `/`: Chat
    offers no list, and refuses a line that is one command name (`/model`) instead of sending it to the model. The
    token of the connection stays in the environment of the interface; it is spent by the first connection. The
    app-server is marked experimental. Reasoning, plans and images are not shown. Windows is untried.
- **Grok Build.** The same shape as Codex through leader mode (`--leader`, a hidden flag; refused with a sandbox
  profile; the leader outlives the interface and has to be stopped). Read in the public source, which is older than
  the binary. Not built until it is proven on the current binary.
- **Amp.** Only a plugin sees the running process, and a plugin loads from `.amp/plugins` of the project or from the
  user's configuration: there is no per-launch flag. Without changing either, Amp gets Console only. A plugin adapter
  (state, messages after a turn, sending, no live text, no command list) needs the user to agree to the plugin file.
- **ZCode.** Nothing can be given per launch and its hooks live in the user's configuration: Console only.

An agent that is detected and has no adapter, or whose version an adapter does not know, starts as a plain agent
terminal with Console only.

## Acceptance

1. One Pi process (same PID and start time, one launch, no kill, no reader exit, no resize) through: Console, a slow
   answer starts, Chat shows it growing, Console shows it growing, Chat shows the final message once.
2. A message sent from Chat during the answer is received by the model after that answer, as Pi does for one typed
   in Console; one sent when idle starts a turn.
3. `/new`, `/fork`, `/tree`, `/reload` in Console each retire the generation before the change; a send for the old
   generation is refused; the draft is kept and marked.
4. The picker shows a skill, a template and an extension command created for the test, and loses them after they are
   removed and Pi reloads, with no change to CodeAlta.
5. Discovery starts no process, sends no provider request and writes nothing to the PTY (checked on the mock provider
   and on the input of the terminal).
6. Two agent terminals side by side never see each other's messages or commands.
7. With the link cut, Console works, Chat says what it lost and sending is disabled; the link coming back restores it.
8. An agent without an adapter capability shows that capability as unavailable and the rest works.

## Steps

- [x] Start time of the process of the program: read by `TerminalAgent.StartTime` through `System.Diagnostics.Process`, at launch and before each hello and send. Not moved into `PseudoTerminal`.
- [x] Host: `TerminalAgentAdapter`, registry and detection (`DesktopTerminalAgents`); `TerminalAgent` beside `DesktopTerminal`; RPC `terminalAgents`.
- [x] Host: the link (endpoint, hello, secret per launch, bounds) in `DesktopTerminalAgents`, with tests of forged, replayed and late requests (`DesktopTerminalAgentsTests`).
- [x] Pi extension (`Resources/pi-link.ts`, an embedded resource Pi loads as it is): events, close-before-change, long-poll commands.
- [x] Host: the conversation of a launch (sequence, reconciliation, generation) in `TerminalAgent`, with tests of duplicate, late and missing events (`TerminalAgentTests`).
- [x] Page: selector, Chat surface over the mounted terminal, timeline mapping (`terminal/AgentChat.tsx`, `agentChats.ts`).
- [x] Host and page: in-process input route (`TerminalAgent.SendAsync`), draft store, send states. A command of Pi's terminal interface is told apart by Pi itself (listed by its interface, not among `pi.getCommands()`), put in its editor and shown in Console.
- [x] Host and page: commands of the running agent (`TerminalAgent.CommandsAsync`), Pi observer, picker.
- [x] Other adapters by verified capability: Oh My Pi, Codex, Claude Code and Antigravity CLI are built, the last two with the PTY input route. Grok Build, Factory Droid and Amp are not built.
- [x] Mock slow provider for Pi; live scenario with process evidence and screenshots.
- [x] User guide (`site/docs/workspace/code.md`), `doc/desktop.md` (the terminal agent boundary).
- [x] Independent review: ownership, stale targets, approvals, the link. Fixed from it: the token moved from the
  environment to a file the program reads once and deletes; a send the agent already took is reported uncertain,
  never refused, when the conversation changes or the wait ends; a conversation opened while another was being read
  is read; a failed read is asked again; what the agent says of a conversation the host was never told of retires
  the one held; the extension sends the last state of a message instead of every one, cuts requests by size and opens
  the conversation again after it dropped events; the host bounds rows, text and tool calls itself; a request of any
  shape only loses itself; agents of closed terminals are let go.
- Open from the review: a first request whose answer is lost leaves that launch without Chat until Pi restarts (the
  token is spent); on Windows `pi` resolves to a script, so the process the terminal starts may not be the one that
  reports (not tried); the process a first request names is what the program says of itself.
- [x] Independent review of the Claude Code and Antigravity adapters (2026-12-25, 19 findings). A second review
  of their fixes found 6 corrected and 13 in part; see the next item. What
  gets typed or approved: `AgentEditor` and `TypedMessage` replace the search for the text on the screen, and the
  paste and Enter are each written only while the editor, the conversation, its questions
  and what the user typed are as expected; a question has a name of its own, is answered once, is over only with its
  own call, and is offered only when it can be shown whole; an outcome nobody knows is uncertain. What is shown: a
  session that was left opens nothing, compaction and a rewritten transcript open a new generation, the record and
  what is appended are read from one place, the server of Antigravity has a pulse, and rows are bounded wherever they
  are put. Secrets: a folder of the launch only the user enters, and `curl` reads its request from a file there
  (`-q`, no proxy). Claude Code's own HTTP hooks were run with a proxy configured and do not use it.
- Open from that review: Windows is untried (the hooks that are `curl` commands, the `title` command, which writes its
  file in place there). The editor is read from the screens of the versions named above: a version that draws it
  differently is refused by Chat with "shows something else in Console", and nothing is typed. An open stream of
  Antigravity that says nothing while its server still answers cannot be told from one with nothing to say. Claude Code confirms no message while it compacts: one
  sent then arrives after it, and Chat says that it is not known whether it arrived.
- [x] Second review, of those fixes (2026-12-25, 21 findings). Decided by the user: Enter is pressed only when the
  prompt shows exactly the message, else it stays in Console unsent and Chat says so. Typing: exact comparison,
  checked again by the writer; "queued" only from the program's own list. Stale targets: a stream, log or state that
  is lost closes the conversation; Codex takes nothing during a thread switch; an old session of Claude Code is
  believed again only when something confirms it. Answers: given once per question across streams, with the outcome
  from the step or the tool, kept on the page after the card is gone. Files: a rewrite is found by a hash of what was
  read, an oversized line is skipped to its end, a blocked file holds up nothing else. Ends: starts in progress,
  hooks and streams are waited for, and the folder of a launch is deleted after its program ended.
- Open from it: a program can change its screen between the last look and the key, which the host cannot exclude; file
  sharing on Windows is untried.
- [x] Third review, of those fixes (2026-12-25): 5 of the 21 corrected, 16 in part, 12 blockers (B1 to B12) and 8
  follow-ups (F1 to F8). What was done for the blockers, which the fourth review found to be fixed in part. Enter: the rows, their indentation, the place where a line wraps and
  the cursor are compared with what the message draws in that width, and what a screen does not show (a tab, blanks
  before the end of a line) leaves the message in Console; a message with control characters is refused; what ends a
  message (a question, another conversation) ends it also while it waits to be written. Answers: Console showing its
  editor again is no proof, and Chat says so; an attempt is remembered for the launch whatever became of it; each
  answer keeps its own outcome on the page. Conversations: the first sign that Console shows another one stops
  sending; an incomplete state is no state; a record that is found late, or is gone, is not an empty one.
  Follow-ups fixed too: F1, F5, F7.
- Found by the live runs after it: Claude Code runs `/clear` also when lines of text follow it, so a message that
  starts with a command is one whatever lines it has.
- Open from it: F2 (a message that is itself a `<pasted_content>` block is shown without it), F3 (a rewrite further
  back than 4 MB, and records that are too large, are not told), F4 (an answer shown later than eight others can have
  a second row until it is read again), F6 (a start that hangs in the file system holds up the exit; a folder that
  stays in use is not deleted later), F8 (a transcript that grows is hashed at each look). A command allowed in Chat
  that runs for more than eight seconds is reported as not known, since Claude Code says whose answer it took only
  with the result.
- [x] Fourth review, of the two code commits of those fixes (2026-12-25): 2 of 16 items corrected, 14 in part, 18
  findings (C1 to C18), fixed as follows. Enter: rows are compared with the width and the breaks measured for each
  agent, other blanks than spaces are seen, and a letter whose bytes are still arriving holds the key back. Hooks: one
  that asks or changes the session ends the message on its way before the transcript is read. Answers: where an answer
  goes is kept apart from how the question is worded; only what the step took after it, of the same kind, question and
  option, is its outcome; a call Chat answered is not matched again. Conversations: a state that names none stops
  sending; an emptied transcript is not a record; a session that ended while it was in doubt does not come back.
  Delivery: a message counts only when it is dated from Enter on, and blanks in front of it are compared where the
  agent keeps them (the live runs showed that Antigravity never does, and Claude Code not in a queued message). Options that
  look the same are left to Console. The page says what was asked and answered, and keeps nothing of answers that were
  taken. Codex and the host count the same deadline.
- Not a defect: C11 held that a file `.claude/commands/clear.md` must not make `/clear` a command of the files. Claude
  Code 2.1.358 runs that file for `/clear`, so Enter is right.
- Open from it: two events in the same second of an Antigravity transcript cannot be told apart.
- [x] Fifth review, of the two code commits of those fixes (2026-12-26): 15 findings (D1 to D15); D2 to D15 are fixed as
  follows. Answers: an answer that did not leave yet is tied to the question the user read, not only to its place;
  Antigravity's outcome has to name the same call, request and address; a question whose call has no name is
  Console's; the calls answered for Claude Code are remembered for the launch, 4,096 at most; no answer is taken
  while a hook that can change the session is read. Conversations: once one was known, a state that names none closes
  it after a few looks and opens nothing; a line counts as a step by one check. Delivery: times are compared as
  precisely as they are written, and one that is malformed or still to come is not believed. Rows that are kept
  while the record is read again stand where the record has them. Codex counts the host's own clock. The page scopes
  answers to the start of the agent, bounds what it remembers, shows all of what was asked, and scrolls when a low
  panel has no room.
- [x] D1, decided by the user (eyecat, 2026-12-26): Chat keeps pressing Enter for a message that wraps, as built.
  The reviewer had asked to withhold it. At a break between rows, one blank, two blanks and sometimes a line end draw the
  same screen, so the screen alone does not prove the message. The host relies on the editor having been empty, the
  text being its own paste and nobody having typed since. The literal rule would have left every message longer than a
  row in Console, unsent.
- Open from the fifth review: some link tests wait for a time instead of a signal. The fixes were not reviewed
  independently.
