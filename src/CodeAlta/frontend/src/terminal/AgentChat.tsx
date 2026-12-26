import { memo, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { Button } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { TimelineMessage } from "../TimelineMessage";
import { buildTimelineItems, type HistoryEntry } from "../timeline";
import { useShellLanguage } from "../shellLanguage";
import { capabilityOf, draftIsCurrent, slashQuery, type AgentAnswer, type AgentChats, type AgentCommandItem, type AgentRowView } from "./agentChats";

// A row of an agent as an entry of the timeline: the conversation is drawn by what draws every session.
function entryOf(row: AgentRowView): HistoryEntry {
  const base: HistoryEntry = { offset: row.key, sessionId: "", providerId: "", runId: null, activityId: null, contentId: row.key, parentActivityId: null,
    interactionId: null, sourceSessionId: null, prompt: null, eventType: "contentCompleted", kind: null, name: null, phase: null, text: null,
    timestamp: row.timestamp ?? "", details: null, textTruncated: row.truncated, detailsTruncated: false, bodyOmitted: false, files: null, tool: null, images: null };
  if (row.role === "tool") return { ...base, eventType: "activity", contentId: null, activityId: row.key, kind: "ToolCall", name: row.toolName ?? "",
    phase: row.running ? "started" : row.isError ? "failed" : "completed", details: row.text || null };
  return { ...base, kind: row.role === "user" ? "user" : "assistant", text: row.text };
}

const AgentRow = memo(function AgentRow({ row }: { row: AgentRowView }) {
  const { t } = useShellLanguage();
  const item = useMemo(() => buildTimelineItems([entryOf(row)])[0], [row]);
  if (!item || row.role === "assistant" && !row.text && row.tools.length === 0) return null;
  return <div className="agent-chat-row" data-role={row.role} data-provisional={row.provisional}>
    <TimelineMessage item={item} toolTile={row.role === "tool"} />
    {row.provisional && row.role === "assistant" && <span className="agent-chat-writing"><ActivitySpinner size={11} />{t("Being written")}</span>}
  </div>;
});

/**
 * The Chat view of the agent of a terminal: its conversation as the agent reports it, and a composer that sends
 * to the same running agent. It is drawn over the terminal, which stays as it is underneath.
 */
export function AgentChat({ chats, id, name, active, onConsole }: {
  chats: AgentChats; id: string; name: string;
  /** Whether the view is the one shown, and takes the keyboard. */
  active: boolean;
  /** Shows the Console of the same agent. */
  onConsole: () => void;
}) {
  const { t } = useShellLanguage();
  const conversation = useSyncExternalStore(chats.subscribe, () => chats.conversation(id));
  const draft = useSyncExternalStore(chats.subscribe, () => chats.draft(id));
  const { state, rows } = conversation;
  const scroller = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLTextAreaElement>(null);
  const list = useRef<HTMLUListElement>(null);
  const listId = useId();
  const [following, setFollowing] = useState(true);
  const [commands, setCommands] = useState<readonly AgentCommandItem[] | null>(null);
  const [chosen, setChosen] = useState(0);
  const [dismissed, setDismissed] = useState<string | null>(null);
  const [room, setRoom] = useState(true);
  const composing = useRef(false);

  useEffect(() => chats.observe(id), [chats, id]);
  useEffect(() => { if (active) input.current?.focus(); }, [active]);

  // The end is followed only while the reader is at the end: someone who reads older messages stays where they are.
  useLayoutEffect(() => {
    const element = scroller.current;
    if (element && following) element.scrollTop = element.scrollHeight;
  }, [rows, following]);

  const submit = capabilityOf(state, "submit");
  const current = draftIsCurrent(draft, state);
  const canSend = submit.state === "supported" && current && !draft.sending && !!draft.text.trim();
  const query = commands !== undefined && capabilityOf(state, "commands").state === "supported" && current && !draft.sending ? slashQuery(draft.text) : null;
  const picking = query !== null && dismissed !== draft.text;

  // The list is the one of the running agent, asked again for each text typed after the slash and when the agent says it changed.
  useEffect(() => {
    if (!picking || query === null) { setCommands(null); return; }
    let stale = false;
    void chats.commands(id, query).then(found => { if (!stale) { setCommands(found); setChosen(0); } });
    return () => { stale = true; };
  }, [chats, id, picking, query, state?.launch, state?.generation, state?.commandsRevision]);

  // A list that has no room for one row is not open: the keys go to the draft.
  useLayoutEffect(() => {
    const element = list.current;
    // The list opens upward and ends where the view starts: what does not fit is scrolled, never cut.
    const view = element?.closest<HTMLElement>(".agent-chat");
    // The room is what the view has above the input, whatever the rows are: a list of one row takes the keys as one of thirty does.
    const above = element && view && element.parentElement ? element.parentElement.getBoundingClientRect().top - view.getBoundingClientRect().top - 8 : null;
    if (element && above !== null) element.style.maxHeight = `${Math.max(0, Math.min(320, above))}px`;
    setRoom(above === null || above >= 40);
    element?.querySelector<HTMLElement>("[aria-selected=true]")?.scrollIntoView({ block: "nearest" });
  }, [commands, chosen]);
  const open = picking && !!commands && commands.length > 0;
  const usable = open && room;

  function choose(command: AgentCommandItem) {
    // The command is written in the draft, for the user to complete and send: nothing is sent here.
    chats.edit(id, command.insert + " ");
    setDismissed(command.insert + " ");
    input.current?.focus();
  }

  // A question is answered once: its buttons come back only when the host says the answer was not given. It leaves
  // when the host says the agent no longer asks it, which can be before the host says what came of the answer.
  const answered = useSyncExternalStore(chats.subscribe, () => chats.answered(id));
  const question = state?.state === "asking" ? state.question ?? null : null;
  const answering = !!state && !!question && chats.isAnswered(id, state.launch, question.id);
  const doubtOf = (given: AgentAnswer) => given.reason === "not_reported" ? t("Console no longer asks, but {agent} has not said yet whose answer it took. See Console.", { agent: name })
    : given.status !== "refused" ? t("It is not known whether the answer arrived. See Console.")
    : given.reason === "answered_in_console" ? t("The question was answered in Console, not with the answer given here.")
    : t("The answer was not given.");
  const doubts = answered.filter(given => given.status !== "sending");
  function answer(value: string) {
    if (state && question && !answering) void chats.answer(id, state, value);
  }

  // A command that runs in the interface of the terminal is shown where it runs.
  function send() { void chats.send(id).then(status => { if (status === "console" && chats.draft(id).notice?.reason !== "not_whole") onConsole(); }); }

  const agent = { agent: name };
  const status = !state || state.state === "starting" ? t("{agent} is starting. Until it reports, it is in Console.", agent)
    : state.state === "ended" ? t("{agent} has ended.", agent)
    : state.state === "unknown" ? t("{agent} no longer reports. It may still run: see Console.", agent)
    : state.state === "asking" ? question ? t("{agent} asks. Answer here or in Console.", agent) : t("{agent} waits for an answer in Console.", agent)
    : state.state === "changing" ? t("The conversation is changing.") : null;
  const notice = draft.notice;
  const noticeText = !notice ? null : notice.status === "queued" ? state?.state === "working" ? t("Sent. The agent takes it after what it does now.") : null
    : notice.status === "delivered" ? null
    : notice.status === "console" && notice.reason === "not_whole" ? t("Not sent: {agent} does not show the whole message in Console. It is in the editor there: check it and press Enter.", agent)
    // Only the list of commands was seen there: what the editor under it holds was not.
    : notice.reason === "menu" ? t("The message was typed in Console and may still be there, not sent.")
    : notice.status === "console" ? t("That command runs in Console. It is in the editor of {agent}, not sent.", agent)
    : notice.reason === "pasted_not_submitted" ? t("The message was typed in Console and may still be there, not sent.")
    : notice.status === "uncertain" ? t("It is not known whether the message arrived.")
    : notice.reason === "changing" ? t("Not sent: {reason}", { reason: t("The conversation is changing.") })
    : notice.reason === "control_characters" ? t("Not sent: the message holds control characters, which a terminal reads as keys. Remove them first.")
    : notice.reason === "console_command" ? t("Commands of {agent} run in Console. Type it there.", agent)
    : notice.reason === "not_at_prompt" ? t("Not sent: {agent} shows something else in Console. Answer it there first.", agent)
    : notice.reason === "editor_in_use" ? t("Not sent: something is already typed in Console. Send it or clear it there first.")
    : t("Not sent: {reason}", { reason: notice.reason ?? notice.status });

  return <div className="agent-chat" data-state={state?.state ?? "starting"}>
    <div className="agent-chat-scroll timeline-scroll" ref={scroller} tabIndex={-1}
      onScroll={event => { const element = event.currentTarget; setFollowing(element.scrollHeight - element.scrollTop - element.clientHeight < 40); }}>
      <div className="messages agent-chat-messages">{rows.map(row => <AgentRow key={row.key} row={row} />)}</div>
    </div>
    {!following && <button type="button" className="timeline-bottom-button agent-chat-latest" onClick={() => setFollowing(true)}>{t("Jump to latest")}</button>}
    <div className="agent-chat-composer">
      {status && <div className="agent-chat-status" role="status">
        <span>{status}</span>
        <Button size="small" variant="minimal" onClick={onConsole}>{t("Console")}</Button>
      </div>}
      {/* Another question is another card: a click that began on the one before does not land on it. */}
      {question && <div key={`${state?.launch}:${question.id}`} className="agent-chat-question" role="group" aria-label={question.title || t("Question")}>
        {question.title && <strong>{question.title}</strong>}
        {question.text && <pre tabIndex={0}>{question.text}</pre>}
        <div className="agent-chat-answers" data-kind={question.kind}>
          {question.kind === "choice"
            ? question.options.map(option => <Button key={option.id} size="small" disabled={answering} onClick={() => answer(option.id)}>
              <span className="agent-chat-option"><span>{option.label}</span>{option.description && <small>{option.description}</small>}</span>
            </Button>)
            : <>
              <Button size="small" intent="primary" disabled={answering} onClick={() => answer("allow")}>{t("Allow")}</Button>
              <Button size="small" disabled={answering} onClick={() => answer("deny")}>{t("Deny")}</Button>
            </>}
        </div>
      </div>}
      {/* Said beside the card, not in it: the card leaves with its question, and another one can take its place. */}
      {doubts.length > 0 && <div className="agent-chat-doubts">{doubts.map(given => <div key={`${given.launch}:${given.question}`} className="agent-chat-status" data-kind="warning" role="alert">
        <span>
          {/* Two requests can start alike: all of what was asked is there once it is opened. */}
          <details className="agent-chat-about"><summary><strong>{[given.title, given.asked].filter(Boolean).join(": ")}</strong></summary></details>
          <span className="agent-chat-chosen">{t("Your answer: {answer}", { answer: given.kind === "choice" ? given.chosen : given.chosen === "allow" ? t("Allow") : t("Deny") })}</span>
          {doubtOf(given)}
        </span>
        <Button size="small" variant="minimal" onClick={onConsole}>{t("Console")}</Button>
        <Button size="small" variant="minimal" onClick={() => chats.readAnswer(id, given.launch, given.question)}>{t("Dismiss")}</Button>
      </div>)}</div>}
      {state?.state === "working" && <div className="agent-chat-status" role="status"><ActivitySpinner size={12} /><span>{t("Working")}</span></div>}
      {draft.text && !current && !draft.sending && <div className="agent-chat-status" data-kind="warning" role="alert">
        <span>{notice?.status === "uncertain" ? t("Send it again only if Console shows it did not arrive.") : t("This draft was written for another conversation.")}</span>
        <Button size="small" variant="minimal" disabled={!state?.consistent} onClick={() => chats.retarget(id)}>{notice?.status === "uncertain" ? t("Send again") : t("Send it here")}</Button>
        <Button size="small" variant="minimal" onClick={() => chats.discard(id)}>{t("Discard")}</Button>
      </div>}
      {noticeText && <div className="agent-chat-status" data-kind={notice?.status === "queued" || notice?.status === "console" ? "info" : "warning"} role="status"><span>{noticeText}</span></div>}
      <div className="agent-chat-input">
        {open && <ul ref={list} id={listId} className="agent-chat-commands" role="listbox" aria-label={t("Agent commands")}>
          {commands.map((command, index) => <li key={command.insert} id={`${listId}-${index}`} role="option" aria-selected={index === chosen}
            onPointerDown={event => { event.preventDefault(); choose(command); }} onPointerMove={() => setChosen(index)}>
            <code>{command.insert}</code><span>{command.description}</span>
          </li>)}
        </ul>}
        <textarea ref={input} rows={Math.min(8, Math.max(1, draft.text.split("\n").length))} value={draft.text} readOnly={draft.sending}
          placeholder={t("Message {agent}", agent)} aria-label={t("Message {agent}", agent)}
          role="combobox" aria-expanded={usable} aria-controls={open ? listId : undefined} aria-autocomplete="list"
          aria-activedescendant={usable ? `${listId}-${chosen}` : undefined}
          onCompositionStart={() => { composing.current = true; }} onCompositionEnd={() => { composing.current = false; }}
          onChange={event => { setDismissed(null); chats.edit(id, event.currentTarget.value); }}
          onKeyDown={event => {
            // Keys of a text being composed belong to the input method.
            if (composing.current || event.nativeEvent.isComposing) return;
            if (usable && commands) {
              if (event.key === "ArrowDown" || event.key === "ArrowUp") { event.preventDefault(); setChosen((chosen + (event.key === "ArrowDown" ? 1 : commands.length - 1)) % commands.length); return; }
              if (event.key === "Enter" && !event.shiftKey || event.key === "Tab") { event.preventDefault(); choose(commands[chosen]); return; }
              if (event.key === "Escape") { event.preventDefault(); event.stopPropagation(); setDismissed(draft.text); return; }
            }
            if (event.key === "Enter" && !event.shiftKey && !event.altKey && !event.ctrlKey && !event.metaKey) { event.preventDefault(); if (canSend) send(); }
          }} />
        <Button className="agent-chat-send" intent="primary" size="small" disabled={!canSend} loading={draft.sending} icon={<AppIcon name="arrowUp" size={15} />}
          aria-label={t("Send")} title={t("Send")} onClick={() => send()} />
      </div>
    </div>
  </div>;
}
