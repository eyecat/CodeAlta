using System.Text;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>How the prompt of an agent looks.</summary>
/// <param name="Mark">The mark in front of what is typed for the model. Another mode of the agent has another mark.</param>
/// <param name="IsHint">
/// Whether a text is one the agent shows in an empty editor. A text with the cursor before it looks the same, so only
/// what the agent is known to show counts.
/// </param>
internal sealed record AgentPrompt(char Mark, Func<string, bool> IsHint);

/// <summary>
/// The place of a terminal agent that takes a message, read from its screen: the rows between two rules, the first
/// one starting with the mark of its prompt, with the cursor in them. A screen that shows anything else (a question,
/// a menu, another mode whose mark differs, such as one that runs what is typed in a shell) has none.
/// </summary>
/// <param name="Text">What the rows hold, one line for each, without the mark. An empty editor can show a hint here.</param>
/// <param name="AtStart">Whether the cursor is where an empty editor has it.</param>
/// <param name="AtEnd">Whether the cursor is in the last row and not at its start, as after something was typed.</param>
internal sealed record AgentEditor(string Text, bool AtStart, bool AtEnd)
{
    /// <summary>The columns the mark of the prompt takes, which the rows after the first one leave empty.</summary>
    private const int Margin = 2;

    /// <summary>Reads the editor of a screen.</summary>
    /// <param name="screen">The screen.</param>
    /// <param name="mark">The mark of the prompt that takes a message for the model.</param>
    /// <param name="covered">
    /// Whether the rule above the prompt can be missing: in a terminal of a few rows the menu of commands is drawn over
    /// it. What is read then is good to say what the editor holds, and never to press a key.
    /// </param>
    /// <returns>The editor, or null when the cursor is in none.</returns>
    internal static AgentEditor? Read(TerminalScreenText screen, char mark, bool covered = false)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var (rows, cursor) = (screen.Rows, screen.CursorRow);
        if (cursor <= 0 || cursor >= rows.Count || screen.CursorColumn < Margin || IsRule(rows[cursor])) return null;
        var top = cursor - 1;
        if (!covered || !IsMarked(rows[cursor], mark)) while (top >= 0 && !IsRule(rows[top])) top--;
        if (top < 0) return null;
        var end = cursor + 1;
        while (end < rows.Count && !IsRule(rows[end])) end++;
        // A terminal of a few rows ends right after the prompt. Anywhere else the rule below it is there.
        if (end == rows.Count && cursor != rows.Count - 1) return null;
        var text = new StringBuilder();
        for (var index = top + 1; index < end; index++)
        {
            var row = rows[index];
            if (index == top + 1)
            {
                if (!IsMarked(row, mark)) return null;
            }
            else
            {
                if (row.Length > 0 && !string.IsNullOrWhiteSpace(row[..Math.Min(Margin, row.Length)])) return null;
                text.Append('\n');
            }
            if (row.Length > Margin) text.Append(row, Margin, row.Length - Margin);
        }
        var start = cursor == top + 1 && screen.CursorColumn == Margin;
        return new AgentEditor(text.ToString(), start, !start && cursor == end - 1);
    }

    /// <summary>Whether nothing is typed: the cursor is at the start, before nothing or before a hint of the agent.</summary>
    internal bool IsEmpty(AgentPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return AtStart && (string.IsNullOrWhiteSpace(Text) || prompt.IsHint(Text.Trim()));
    }

    /// <summary>
    /// Whether the editor shows exactly a message and nothing else. The agent breaks a long line where a row ends, with
    /// or without the blank that was there; everywhere else a blank is a blank.
    /// </summary>
    internal bool Holds(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!AtEnd) return false;
        var shown = Text.AsSpan().TrimEnd();
        var asked = message.AsSpan().TrimEnd();
        if (asked.IsEmpty) return false;
        while (true)
        {
            var blank = Blanks(ref shown);
            var wanted = Blanks(ref asked);
            if (shown.IsEmpty || asked.IsEmpty) return shown.IsEmpty && asked.IsEmpty;
            var (rows, lines) = (blank.Count('\n'), wanted.Count('\n'));
            if (rows < lines || (rows == 0 && blank.Length != wanted.Length && !wanted.Contains('\t'))) return false;
            var length = 0;
            while (length < shown.Length && length < asked.Length && !char.IsWhiteSpace(asked[length]) && shown[length] == asked[length]) length++;
            if (length == 0) return false;
            shown = shown[length..];
            asked = asked[length..];
            // Where what is shown goes on in its row, so does the message.
            if (!shown.IsEmpty && !asked.IsEmpty && !char.IsWhiteSpace(shown[0])) return false;
        }
    }

    /// <summary>
    /// Whether what the editor shows can only be a part of a message that was pasted in it: a mark in place of a long
    /// paste, or the end of a text that has no room. It is known to be there, and not to be all that is there.
    /// </summary>
    internal bool HoldsPartOf(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var shown = Solid(Text);
        return AtEnd && shown.Length > 0 && (IsPasteMark || Solid(message).EndsWith(shown, StringComparison.Ordinal));
    }

    /// <summary>Whether the editor shows nothing but the mark both agents put in place of a long paste.</summary>
    internal bool IsPasteMark => Text.Trim() is var shown && shown.StartsWith("[Pasted text #", StringComparison.Ordinal) && shown.IndexOf(']', StringComparison.Ordinal) == shown.Length - 1;

    /// <summary>
    /// Whether a screen without room for the editor shows that a command is typed in it: the menu of commands covers
    /// all of it, with the command chosen, and the cursor is where the command ends.
    /// </summary>
    internal static bool Offers(TerminalScreenText screen, char mark, string command)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentException.ThrowIfNullOrEmpty(command);
        return command[0] == '/' && screen.CursorColumn == Margin + command.Length && !screen.Rows.Any(IsRule)
            && screen.Rows.Any(row => row.TrimStart().StartsWith(mark + " " + command + "  ", StringComparison.Ordinal));
    }

    private static ReadOnlySpan<char> Blanks(ref ReadOnlySpan<char> text)
    {
        var length = 0;
        while (length < text.Length && char.IsWhiteSpace(text[length])) length++;
        var blanks = text[..length];
        text = text[length..];
        return blanks;
    }

    private static bool IsMarked(string row, char mark) => row.Length > 0 && row[0] == mark && (row.Length == 1 || char.IsWhiteSpace(row[1]));

    private static bool IsRule(string row) => row.StartsWith("────────", StringComparison.Ordinal);

    private static string Solid(string text) => string.Concat(text.Where(static letter => !char.IsWhiteSpace(letter)));
}

/// <summary>What came of writing in the terminal of an agent.</summary>
internal enum AgentTyping
{
    /// <summary>Nothing was written: the screen does not show what is needed for it.</summary>
    NotWritten,
    /// <summary>It was written.</summary>
    Written,
    /// <summary>Somebody typed in the terminal since the paste, or its program is another one.</summary>
    Interfered,
}

/// <summary>A message of Chat on its way through the terminal of an agent. A link has one at a time.</summary>
internal sealed class TypedMessage
{
    /// <summary>How long, in milliseconds, an agent is given to say it took a message after Enter.</summary>
    internal const int Patience = 8_000;

    /// <summary>Creates the message.</summary>
    /// <param name="command">The command of the host that sends it.</param>
    /// <param name="text">The message.</param>
    /// <param name="enter">Whether Enter follows: a command of the interface is only put in its editor.</param>
    /// <param name="busy">Whether the agent worked when it was sent.</param>
    /// <param name="at">When it was sent, in milliseconds.</param>
    internal TypedMessage(string command, string text, bool enter, bool busy, long at)
    {
        ArgumentNullException.ThrowIfNull(text);
        // Nothing of the text ends the paste or is a key: of the controls, only a tab and the end of a line are text.
        var clean = string.Concat(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Where(static letter => letter is '\n' or '\t' || !char.IsControl(letter)));
        (Command, Text, Enter, Busy, At) = (command, clean, enter, busy, at);
        Paste = "\u001b[200~" + clean.Replace('\n', '\r') + "\u001b[201~";
    }

    /// <summary>The command of the host that sends it.</summary>
    public string Command { get; }
    /// <summary>The message, as the user wrote it but for the controls no terminal takes as text.</summary>
    public string Text { get; }
    /// <summary>Whether Enter follows the paste.</summary>
    public bool Enter { get; }
    /// <summary>Whether the agent worked when it was sent.</summary>
    public bool Busy { get; }
    /// <summary>When it was sent, then when Enter was pressed.</summary>
    public long At { get; private set; }
    /// <summary>Whether it was written in the terminal: from then on, "not sent" is no longer certain.</summary>
    public bool Pasted { get; set; }
    /// <summary>Whether Enter was pressed after it.</summary>
    public bool Entered { get; private set; }
    /// <summary>What is written in the terminal.</summary>
    public string Paste { get; }

    /// <summary>Enter was pressed.</summary>
    public void Press(long now) => (Pasted, Entered, At) = (true, true, now);

    /// <summary>Whether the agent said nothing for too long after Enter.</summary>
    public bool IsLate(long now) => Entered && now - At > Patience;

    /// <summary>
    /// Pastes a message in the terminal of an agent and presses Enter, as the user would. Each write is made only
    /// while the message is still the one that is sent and the screen shows the editor it is for: before the paste an
    /// empty one, before Enter one that shows exactly the message. A message whose editor shows less than all of it is
    /// left there for the user, who sees what Enter would send.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="prompt">How its prompt looks.</param>
    /// <param name="holding">Runs a step while the conversation cannot change; false when the message is no longer sent: it was answered already.</param>
    /// <param name="ended">Told what came of a message that is not left to the agent to confirm: a status and why.</param>
    /// <param name="entered">Told, in the step that did it, that Enter was pressed.</param>
    /// <param name="queue">Counts the messages like this one that a screen shows as kept for later, for an agent that says so nowhere else; or null.</param>
    /// <param name="queued">Told that the agent shows one more of them after Enter.</param>
    /// <param name="cancellationToken">Ends it, without an answer.</param>
    internal static async Task TypeAsync(TypedMessage message, TerminalAgent agent, AgentPrompt prompt, Func<Action, bool> holding, Action<string, string?> ended, Action entered,
        Func<TerminalScreenText, string, int>? queue, Action queued, CancellationToken cancellationToken)
    {
        string? refused = "not_at_prompt";
        long typed = 0;
        // A screen that is being drawn shows no editor for a moment.
        for (var attempt = 0; attempt < 5 && refused == "not_at_prompt"; attempt++)
        {
            if (attempt > 0) await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (!holding(() =>
            {
                refused = agent.Paste(message.Paste, prompt, out typed);
                message.Pasted = refused is null;
            })) return;
        }
        if (refused is not null) { holding(() => ended("refused", refused)); return; }
        var (outcome, partly, before) = (AgentTyping.NotWritten, false, 0);
        for (var waited = TimeSpan.Zero; waited < EchoPatience && outcome == AgentTyping.NotWritten; waited += Pace)
        {
            await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (!holding(() =>
            {
                before = queue?.Invoke(agent.Screen(), message.Text) ?? 0;
                outcome = agent.Press(message.Enter ? "\r" : string.Empty, screen => AgentEditor.Read(screen, prompt.Mark, covered: !message.Enter)?.Holds(message.Text) == true
                    || (!message.Enter && AgentEditor.Offers(screen, prompt.Mark, message.Text)), typed);
                if (outcome != AgentTyping.Written) return;
                // Nothing is pressed after a command of the interface: the user goes on in Console, and sees it there.
                if (message.Enter) entered();
                else ended("console", null);
            })) return;
            // The mark of a long paste does not become the text by waiting.
            if (outcome == AgentTyping.NotWritten && agent.Press(string.Empty, screen => AgentEditor.Read(screen, prompt.Mark, covered: true) is { IsPasteMark: true }, typed) == AgentTyping.Written) break;
        }
        if (outcome != AgentTyping.Written)
        {
            // Enter was not pressed. The text is in the editor, as far as it can be seen, or it went where nobody can tell.
            holding(() =>
            {
                partly = agent.Press(string.Empty, screen => AgentEditor.Read(screen, prompt.Mark, covered: true)?.HoldsPartOf(message.Text) == true, typed) == AgentTyping.Written;
                ended(partly ? "console" : "uncertain", partly ? "not_whole" : "pasted_not_submitted");
            });
            return;
        }
        // Whoever holds the message lets go of it once the agent says it took it, or after a while.
        while (message.Enter && queue is not null)
        {
            await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (!holding(() => { if (queue(agent.Screen(), message.Text) > before) queued(); })) return;
        }
    }

    /// <summary>How long the terminal is given to show what was written, and how often it is looked at.</summary>
    internal static readonly TimeSpan EchoPatience = TimeSpan.FromSeconds(3), Pace = TimeSpan.FromMilliseconds(100);
}
