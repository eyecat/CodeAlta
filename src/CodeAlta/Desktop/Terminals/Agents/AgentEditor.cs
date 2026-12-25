using System.Text;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>
/// The place of a terminal agent that takes a message, read from its screen: the rows between two rules, the first
/// one starting with the mark of its prompt, with the cursor in them. A screen that shows anything else (a question,
/// a menu, another mode whose mark differs, such as one that runs what is typed in a shell) has none.
/// </summary>
/// <param name="Text">What the rows hold, one line for each, without the mark. An empty editor can show a hint here.</param>
/// <param name="AtStart">Whether the cursor is where an empty editor has it.</param>
internal sealed record AgentEditor(string Text, bool AtStart)
{
    /// <summary>The columns the mark of the prompt takes, which the rows after the first one leave empty.</summary>
    private const int Margin = 2;

    /// <summary>Reads the editor of a screen.</summary>
    /// <param name="screen">The screen.</param>
    /// <param name="mark">The mark of the prompt that takes a message for the model.</param>
    /// <param name="pasted">
    /// Whether the editor was seen right before, and only a message was pasted since. A terminal of a few rows then
    /// shows the menu of commands over the rule above the prompt, so the mark in front of the cursor is enough.
    /// </param>
    /// <returns>The editor, or null when the cursor is in none.</returns>
    internal static AgentEditor? Read(TerminalScreenText screen, char mark, bool pasted)
    {
        ArgumentNullException.ThrowIfNull(screen);
        var (rows, cursor) = (screen.Rows, screen.CursorRow);
        if (cursor <= 0 || cursor >= rows.Count || IsRule(rows[cursor])) return null;
        var top = cursor - 1;
        if (!pasted || !IsMarked(rows[cursor], mark)) while (top >= 0 && !IsRule(rows[top])) top--;
        var end = cursor + 1;
        while (end < rows.Count && !IsRule(rows[end])) end++;
        // A terminal of a few rows cuts what is below the prompt: the rule at its end can be missing, the one above it cannot.
        if (top < 0) return null;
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
        return new AgentEditor(text.ToString(), cursor == top + 1 && screen.CursorColumn == Margin);
    }

    /// <summary>
    /// Whether the editor holds a message and nothing else, as after it was pasted in an empty one. Rows are cut
    /// where the screen ends, so blanks are not compared. A long paste is shown as a mark instead of its text, and
    /// an editor that is too small shows the end of it only.
    /// </summary>
    /// <param name="message">What was pasted.</param>
    /// <param name="before">What the editor showed before.</param>
    internal bool Holds(string message, AgentEditor before)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(before);
        var (shown, expected) = (Solid(Text), Solid(message));
        if (shown.Length == 0 || shown == Solid(before.Text)) return false;
        if (shown == expected || IsPasteMark(shown)) return true;
        // Only an editor that showed nothing at all is known to have been empty: a hint looks like a text.
        return before.Text.Trim().Length == 0 && expected.EndsWith(shown, StringComparison.Ordinal);
    }

    private static bool IsPasteMark(string shown)
        => shown.StartsWith("[Pasted", StringComparison.Ordinal) && shown.IndexOf(']', StringComparison.Ordinal) == shown.Length - 1;

    private static bool IsMarked(string row, char mark) => row.Length > 0 && row[0] == mark && (row.Length == 1 || char.IsWhiteSpace(row[1]));

    private static bool IsRule(string row) => row.StartsWith("────────", StringComparison.Ordinal);

    private static string Solid(string text) => string.Concat(text.Where(static letter => !char.IsWhiteSpace(letter) && !char.IsControl(letter)));
}

/// <summary>What came of the paste of a message, or of the key after it.</summary>
internal enum AgentTyping
{
    /// <summary>Nothing was written.</summary>
    NotWritten,
    /// <summary>It was written, and what follows is still to be seen.</summary>
    Written,
    /// <summary>Somebody typed in the terminal since the paste.</summary>
    Interfered,
}

/// <summary>A message of Chat on its way through the terminal of an agent. A link has one at a time.</summary>
/// <param name="command">The command of the host that sends it.</param>
/// <param name="text">The message.</param>
/// <param name="enter">Whether Enter follows: a command of the interface is only put in its editor.</param>
/// <param name="busy">Whether the agent worked when it was sent.</param>
/// <param name="at">When it was sent, in milliseconds.</param>
internal sealed class TypedMessage(string command, string text, bool enter, bool busy, long at)
{
    /// <summary>How long, in milliseconds, an agent is given to say it took a message after Enter.</summary>
    internal const int Patience = 8_000;

    /// <summary>The command of the host that sends it.</summary>
    public string Command { get; } = command;
    /// <summary>The message, as the user wrote it.</summary>
    public string Text { get; } = text;
    /// <summary>Whether Enter follows the paste.</summary>
    public bool Enter { get; } = enter;
    /// <summary>Whether the agent worked when it was sent.</summary>
    public bool Busy { get; } = busy;
    /// <summary>When it was sent, then when Enter was pressed.</summary>
    public long At { get; private set; } = at;
    /// <summary>Whether it was written in the terminal: from then on, "not sent" is no longer certain.</summary>
    public bool Pasted { get; set; }
    /// <summary>Whether Enter was pressed after it.</summary>
    public bool Entered { get; private set; }

    /// <summary>What is written in the terminal: nothing of the text ends the paste or is a key.</summary>
    public string Paste { get; } = "\u001b[200~" + text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r').Replace("\u001b", string.Empty, StringComparison.Ordinal) + "\u001b[201~";

    /// <summary>Enter was pressed.</summary>
    public void Press(long now) => (Pasted, Entered, At) = (true, true, now);

    /// <summary>Whether the agent said nothing for too long after Enter.</summary>
    public bool IsLate(long now) => Entered && now - At > Patience;

    /// <summary>
    /// Pastes a message in the terminal of an agent and presses Enter, as the user would. Each write is made only
    /// while the message is still the one that is sent and the screen shows the editor it is for: before the paste an
    /// empty one, before Enter one that holds the message and nothing else.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="mark">The mark of its prompt.</param>
    /// <param name="holding">Runs a step while the conversation cannot change; false when the message is no longer sent: it was answered already.</param>
    /// <param name="ended">Told what came of a message that is not left to the agent to confirm: a status and why.</param>
    /// <param name="entered">Told, in the step that did it, that Enter was pressed.</param>
    /// <param name="taken">Told that the editor let go of the message after Enter.</param>
    /// <param name="cancellationToken">Ends it, without an answer.</param>
    internal static async Task TypeAsync(TypedMessage message, TerminalAgent agent, char mark, Func<Action, bool> holding, Action<string, string?> ended, Action entered, Action taken, CancellationToken cancellationToken)
    {
        AgentEditor? before = null;
        string? refused = "not_at_prompt";
        long typed = 0;
        // A screen that is being drawn shows no editor for a moment.
        for (var attempt = 0; attempt < 5 && refused == "not_at_prompt"; attempt++)
        {
            if (attempt > 0) await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (!holding(() =>
            {
                refused = agent.Paste(message.Paste, mark, out before, out typed);
                message.Pasted = refused is null;
                // Nothing is pressed after a command of the interface: the user goes on in Console, and sees it there.
                if (message.Pasted && !message.Enter) ended("console", null);
            })) return;
        }
        if (refused is not null) { holding(() => ended("refused", refused)); return; }
        if (!message.Enter) return;
        var outcome = AgentTyping.NotWritten;
        for (var waited = TimeSpan.Zero; waited < EchoPatience && outcome == AgentTyping.NotWritten; waited += Pace)
        {
            await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (!holding(() =>
            {
                outcome = agent.Press("\r", mark, message.Text, before!, typed);
                if (outcome == AgentTyping.Written) entered();
            })) return;
        }
        // The text was written and Enter was not pressed: it is in the editor, or went where nobody can tell.
        if (outcome != AgentTyping.Written) { holding(() => ended("uncertain", "pasted_not_submitted")); return; }
        for (var waited = TimeSpan.Zero; waited < EchoPatience; waited += Pace)
        {
            await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (agent.Editor(mark) is not { AtStart: true } editor || editor.Holds(message.Text, before!)) continue;
            holding(taken);
            return;
        }
    }

    /// <summary>How long the terminal is given to show what was written, and how often it is looked at.</summary>
    internal static readonly TimeSpan EchoPatience = TimeSpan.FromSeconds(3), Pace = TimeSpan.FromMilliseconds(100);
}
