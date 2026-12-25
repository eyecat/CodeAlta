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
/// <param name="Rows">What the rows hold, without the mark and the margin. An empty editor can show a hint here.</param>
/// <param name="Row">Which of them the cursor is in.</param>
/// <param name="Column">The column of the cursor on the screen.</param>
/// <param name="Columns">The width of the screen.</param>
internal sealed record AgentEditor(IReadOnlyList<string> Rows, int Row, int Column, int Columns)
{
    /// <summary>The columns the mark of the prompt takes, which the rows after the first one leave empty.</summary>
    private const int Margin = 2;
    // How many columns at the end of a row the agents can leave free where they break a line.
    private const int Spare = 4;

    /// <summary>Whether the cursor is where an empty editor has it.</summary>
    internal bool AtStart => Row == 0 && Column == Margin;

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
        var shown = new List<string>();
        for (var index = top + 1; index < end; index++)
        {
            var row = rows[index];
            if (index == top + 1 ? !IsMarked(row, mark) : row.Length > 0 && !string.IsNullOrWhiteSpace(row[..Math.Min(Margin, row.Length)])) return null;
            shown.Add(row.Length > Margin ? row[Margin..] : string.Empty);
        }
        return new AgentEditor(shown, cursor - top - 1, screen.CursorColumn, screen.Columns);
    }

    /// <summary>Whether nothing is typed: the cursor is at the start, before nothing or before a hint of the agent.</summary>
    internal bool IsEmpty(AgentPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        var text = string.Join('\n', Rows).Trim();
        return AtStart && (text.Length == 0 || prompt.IsHint(text));
    }

    /// <summary>
    /// Whether the editor shows exactly a message and nothing else: each of its lines in rows of its own, and the
    /// cursor after its last letter. A line goes on in the next row only where the row has no room for what follows;
    /// one blank is then not shown. What a screen does not show (a tab, blanks before the end of a line) is never
    /// taken to be there, so a message with such a thing is not held.
    /// </summary>
    internal bool Holds(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Length == 0 || IsPasteMark) return false;
        var lines = message.Split('\n');
        var row = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].AsSpan();
            while (true)
            {
                if (row == Rows.Count) return false;
                var shown = Rows[row++].AsSpan();
                if (line.TrimEnd(' ').SequenceEqual(shown))
                {
                    // Blanks at the end draw nothing. After the last line, the cursor says how many there are.
                    if (index == lines.Length - 1) return row == Rows.Count && Row == row - 1 && Column == Margin + Width(line);
                    if (line.Length != shown.Length) return false;
                    break;
                }
                if (shown.IsEmpty || !line.StartsWith(shown, StringComparison.Ordinal)) return false;
                line = line[shown.Length..];
                var blank = line[0] == ' ';
                if (blank) line = line[1..];
                if (line.IsEmpty || char.IsWhiteSpace(line[0])) return false;
                // The word after a blank did not fit, or the next letter of a word that is longer than a row.
                var word = 0;
                while (word < line.Length && !char.IsWhiteSpace(line[word])) word++;
                var next = blank ? 1 + Width(line[..word]) : Width(line[..(char.IsHighSurrogate(line[0]) && word > 1 ? 2 : 1)]);
                if (Margin + Width(shown) + next <= Columns - Spare) return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether the editor shows nothing but the mark both agents put in place of a long paste, with the cursor after
    /// it. The paste is known to be there, and what Enter would send cannot be read.
    /// </summary>
    internal bool IsPasteMark => Rows is [var shown] && !AtStart && shown.StartsWith("[Pasted text #", StringComparison.Ordinal) && shown.IndexOf(']', StringComparison.Ordinal) == shown.Length - 1;

    /// <summary>
    /// Whether a screen without room for the editor shows that a command is typed in it: the menu of commands covers
    /// all of it, with the command chosen, and the cursor is where the command ends. The menu is not the editor: it
    /// says where to look, not that the command can be let go of.
    /// </summary>
    internal static bool Offers(TerminalScreenText screen, char mark, string command)
    {
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentException.ThrowIfNullOrEmpty(command);
        return command[0] == '/' && screen.CursorColumn == Margin + command.Length && !screen.Rows.Any(row => IsRule(row) || IsMarked(row, mark))
            && screen.Rows.Any(row => row.TrimStart().StartsWith(mark + " " + command + "  ", StringComparison.Ordinal));
    }

    private static int Width(ReadOnlySpan<char> text)
    {
        var width = 0;
        foreach (var rune in text.EnumerateRunes()) width += TerminalWidth.Of(rune.Value);
        return width;
    }

    private static bool IsMarked(string row, char mark) => row.Length > 0 && row[0] == mark && (row.Length == 1 || char.IsWhiteSpace(row[1]));

    private static bool IsRule(string row) => row.StartsWith("────────", StringComparison.Ordinal);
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

/// <summary>
/// A message of Chat on its way through the terminal of an agent. A link has one at a time. What writes it and what
/// ends it (a question, another conversation) do not wait for each other: whichever comes first is what happened.
/// </summary>
internal sealed class TypedMessage
{
    /// <summary>How long, in milliseconds, an agent is given to say it took a message after Enter.</summary>
    internal const int Patience = 8_000;
    private const int Waiting = 0, InTerminal = 1, Sent = 2, Over = 3;

    private readonly Func<long> _milliseconds;
    private int _stage;
    private long _at;

    /// <summary>Creates the message.</summary>
    /// <param name="command">The command of the host that sends it.</param>
    /// <param name="text">The message, as <see cref="Plain"/> gives it.</param>
    /// <param name="enter">Whether Enter follows: a command of the interface is only put in its editor.</param>
    /// <param name="busy">Whether the agent worked when it was sent.</param>
    /// <param name="milliseconds">The clock, in milliseconds.</param>
    internal TypedMessage(string command, string text, bool enter, bool busy, Func<long> milliseconds)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(milliseconds);
        (Command, Text, Enter, Busy, _milliseconds) = (command, text, enter, busy, milliseconds);
        Paste = "\u001b[200~" + text.Replace('\n', '\r') + "\u001b[201~";
    }

    /// <summary>
    /// A message with its line ends in one form, or null when it holds what is a key to a terminal, or ends a paste.
    /// It is not sent without them: what is left could be another message, or a command.
    /// </summary>
    internal static string? Plain(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var plain = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return plain.Any(static letter => char.IsControl(letter) && letter is not ('\n' or '\t')) ? null : plain;
    }

    /// <summary>The command of the host that sends it.</summary>
    public string Command { get; }
    /// <summary>The message.</summary>
    public string Text { get; }
    /// <summary>Whether Enter follows the paste.</summary>
    public bool Enter { get; }
    /// <summary>Whether the agent worked when it was sent.</summary>
    public bool Busy { get; }
    /// <summary>What is written in the terminal.</summary>
    public string Paste { get; }
    /// <summary>When Enter was pressed.</summary>
    public long At => Volatile.Read(ref _at);
    /// <summary>Whether Enter was pressed after it, and the agent is still waited for.</summary>
    public bool Entered => Volatile.Read(ref _stage) == Sent;
    /// <summary>Whether something was answered for it: nothing of it is written any more.</summary>
    public bool IsOver => Volatile.Read(ref _stage) == Over;

    /// <summary>The paste is about to be written: from here on, "not sent" is no longer certain.</summary>
    /// <returns>False when it is not to be written any more.</returns>
    public bool ClaimPaste() => Interlocked.CompareExchange(ref _stage, InTerminal, Waiting) == Waiting;

    /// <summary>Enter is about to be written.</summary>
    /// <returns>False when it is not to be written any more.</returns>
    public bool ClaimEnter()
    {
        Volatile.Write(ref _at, _milliseconds());
        return Interlocked.CompareExchange(ref _stage, Sent, InTerminal) == InTerminal;
    }

    /// <summary>Ends it, unless Enter was pressed already.</summary>
    /// <param name="pasted">Whether its text was written in the terminal.</param>
    public bool Withdraw(out bool pasted)
    {
        pasted = Interlocked.CompareExchange(ref _stage, Over, Waiting) != Waiting;
        return !pasted || Interlocked.CompareExchange(ref _stage, Over, InTerminal) == InTerminal;
    }

    /// <summary>Ends it, whatever became of it.</summary>
    /// <returns>Whether its text was written in the terminal.</returns>
    public bool Finish() => Interlocked.Exchange(ref _stage, Over) is InTerminal or Sent;

    /// <summary>Whether the agent said nothing for too long after Enter.</summary>
    public bool IsLate(long now) => Entered && now - At > Patience;

    /// <summary>
    /// Pastes a message in the terminal of an agent and presses Enter, as the user would. Each write is made only
    /// while the message is not over and the screen shows the editor it is for: before the paste an empty one, before
    /// Enter one that shows exactly the message. Both are asked by what writes, right before it does, and nothing is
    /// held up meanwhile: what ends the message ends it also while it waits to be written. A message whose editor
    /// shows less than all of it is left there for the user, who sees what Enter would send.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="prompt">How its prompt looks.</param>
    /// <param name="ended">Told what came of a message that is not left to the agent to confirm: a status and why.</param>
    /// <param name="queue">Counts the messages like this one that a screen shows as kept for later, for an agent that says so nowhere else; or null.</param>
    /// <param name="queued">Told that the agent shows one more of them after Enter.</param>
    /// <param name="cancellationToken">Ends it, without an answer.</param>
    internal static async Task TypeAsync(TypedMessage message, TerminalAgent agent, AgentPrompt prompt, Action<string, string?> ended,
        Func<TerminalScreenText, string, int>? queue, Action queued, CancellationToken cancellationToken)
    {
        string? refused = "not_at_prompt";
        long typed = 0;
        // A screen that is being drawn shows no editor for a moment.
        for (var attempt = 0; attempt < 5 && refused == "not_at_prompt"; attempt++)
        {
            if (attempt > 0) await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (message.IsOver) return;
            refused = agent.Paste(message, prompt, out typed);
        }
        if (refused is not null) { ended("refused", refused); return; }
        bool Shows(Func<TerminalScreenText, bool> ready) => agent.Press(string.Empty, ready, typed) == AgentTyping.Written;
        var (outcome, before) = (AgentTyping.NotWritten, 0);
        for (var waited = TimeSpan.Zero; waited < EchoPatience && outcome == AgentTyping.NotWritten; waited += Pace)
        {
            await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
            if (message.IsOver) return;
            if (message.Enter)
            {
                before = queue?.Invoke(agent.Screen(), message.Text) ?? 0;
                outcome = agent.Press("\r", screen => AgentEditor.Read(screen, prompt.Mark)?.Holds(message.Text) == true, typed, message.ClaimEnter);
            }
            // Nothing is pressed after a command of the interface: the user goes on in Console, and sees it there.
            else if (Shows(screen => AgentEditor.Read(screen, prompt.Mark, covered: true)?.Holds(message.Text) == true)) { ended("console", null); return; }
            else if (Shows(screen => AgentEditor.Offers(screen, prompt.Mark, message.Text))) { ended("console", "menu"); return; }
            // The mark of a long paste does not become the text by waiting.
            if (outcome == AgentTyping.NotWritten && Shows(screen => AgentEditor.Read(screen, prompt.Mark, covered: true) is { IsPasteMark: true })) { ended("console", "not_whole"); return; }
        }
        // Enter was not pressed. The text is in the editor, or it went where nobody can tell.
        if (outcome != AgentTyping.Written) { ended("uncertain", "pasted_not_submitted"); return; }
        // Whoever holds the message lets go of it once the agent says it took it, or after a while.
        while (queue is not null && !message.IsOver)
        {
            if (queue(agent.Screen(), message.Text) > before) queued();
            await Task.Delay(Pace, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How long the terminal is given to show what was written, and how often it is looked at.</summary>
    internal static readonly TimeSpan EchoPatience = TimeSpan.FromSeconds(3), Pace = TimeSpan.FromMilliseconds(100);
}
