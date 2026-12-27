using CodeAlta.Desktop.Terminals;
using CodeAlta.Desktop.Terminals.Agents;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The place of an agent that takes a message, read from its screen, and the file it appends to. The screens are
/// those Claude Code 2.1.358 and Antigravity CLI 1.6.4 draw.
/// </summary>
[TestClass]
public sealed class AgentEditorTests
{
    private const string Rule = "────────────────────────────────────────";

    // A screen with the cursor at a place of its rows.
    private static TerminalScreenText Screen(int row, int column, params string[] rows) => new(["", " Agent v1", .. rows, "", ""], row + 2, column, false, 40);

    private static readonly AgentPrompt Prompt = AntigravityLink.Prompt;

    [TestMethod]
    [DataRow('❯', "❯ ", DisplayName = "Claude Code")]
    [DataRow('>', ">", DisplayName = "Antigravity")]
    public void AnEmptyEditorIsFoundByItsMarkBetweenItsRules(char mark, string prompt)
    {
        var editor = AgentEditor.Read(Screen(1, 2, Rule, prompt, Rule, "  ? for shortcuts"), mark);
        Assert.IsTrue(editor!.IsEmpty(Prompt));
        // A terminal of a few rows ends right after the prompt.
        Assert.IsTrue(AgentEditor.Read(new([" Agent v1", Rule, prompt], 2, 2, true, 40), mark)!.IsEmpty(Prompt));
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", Rule, prompt, ""], 2, 2, true, 40), mark), "with room below it, its rule is there");
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", Rule, "! "], 2, 2, true, 40), mark));
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", prompt], 1, 2, true, 40), mark), "a mark without its rule is a text like any other");
        // The shell mode has the same place with another mark: what is typed there is run.
        Assert.IsNull(AgentEditor.Read(Screen(1, 2, Rule, "! ", Rule, "  ! for shell mode"), mark));
        Assert.IsNull(AgentEditor.Read(Screen(1, 9, Rule, "! echo hi", Rule), mark));
    }

    [TestMethod]
    public void AScreenThatAsksSomethingHasNoEditor()
    {
        // The permission of Claude Code: a rule above it, none below, and a cursor on the first answer.
        Assert.IsNull(AgentEditor.Read(Screen(5, 1, Rule, " Bash command", " touch zz1", "", " Do you want to proceed?", " ❯ 1. Yes", "   2. No", "", " tab to amend"), '❯'));
        Assert.IsNull(AgentEditor.Read(Screen(3, 2, Rule, "  Ask · Color", "  Which color?", "  ❯ 1. Red", "    2. Blue"), '❯'));
        // The question of Antigravity has the mark of its prompt on the chosen answer.
        Assert.IsNull(AgentEditor.Read(Screen(2, 0, Rule, "Question 1/1: Pick one?", "> 1. red", "  2. blue", "  3. Write-in...", "esc to cancel"), '>'));
        Assert.IsNull(AgentEditor.Read(Screen(1, 0, Rule, "> 1. red", "  2. blue", Rule), '>'), "the cursor of an editor is after its mark");
        // What an agent wrote before is not its editor, whatever it looks like.
        Assert.IsNull(AgentEditor.Read(Screen(5, 0, Rule, "> hello", Rule, "", "Generating", "", ""), '>'));
    }

    [TestMethod]
    public void AnEditorIsEmptyOnlyWithNothingOrAHintItsAgentIsKnownToShow()
    {
        AgentEditor Start(char mark, string text) => AgentEditor.Read(Screen(1, 2, Rule, mark + " " + text, Rule), mark)!;
        Assert.IsTrue(Start('>', "Accept-edits mode: file edits auto-approved (shift+tab to cycle)").IsEmpty(AntigravityLink.Prompt));
        Assert.IsTrue(Start('❯', "Press up to edit queued messages").IsEmpty(ClaudeLink.Prompt));
        // A text with the cursor before it looks the same as a hint of another agent.
        Assert.IsFalse(Start('>', "tail]").IsEmpty(AntigravityLink.Prompt));
        Assert.IsFalse(Start('>', "Press up to edit queued messages").IsEmpty(AntigravityLink.Prompt));
        Assert.IsFalse(Start('❯', "unfinished").IsEmpty(ClaudeLink.Prompt));
    }

    [TestMethod]
    public void AMessageIsHeldOnlyWhenItIsExactlyWhatTheEditorShows()
    {
        // The cursor is after the last letter, as it is after a paste, or where the test says.
        static AgentEditor At(int column, params string[] rows) => AgentEditor.Read(Screen(rows.Length, column, [Rule, .. rows, Rule]), '>')!;
        static AgentEditor Shown(params string[] rows) => At(Math.Max(2, rows[^1].Length), rows);

        Assert.IsTrue(Shown("> hello there").Holds("hello there", Prompt));
        Assert.IsTrue(Shown("> first", "", "  last").Holds("first\n\nlast", Prompt));
        Assert.IsTrue(Shown("> if x:", "      run()").Holds("if x:\n    run()", Prompt));
        Assert.IsTrue(At(24, "> wide 漢字 and 😀 end").Holds("wide 漢字 and 😀 end", Prompt) is false, "the cursor is not where the text ends");
        Assert.IsTrue(At(22, "> wide 漢字 and 😀 end").Holds("wide 漢字 and 😀 end", Prompt));
        // What a row of 40 columns has no room for is in the next one, without the blank between.
        const string words = "word word word word word word word";
        Assert.IsTrue(Shown("> " + words, "  word end").Holds(words + " word end", Prompt));
        Assert.IsTrue(Shown("> " + new string('x', 37), "  xxx").Holds(new string('x', 40), Prompt), "a word that is longer than a row");
        // Blanks at the end are where the cursor is.
        Assert.IsTrue(At(9, "> hello").Holds("hello  ", Prompt));
        Assert.IsTrue(At(2, "> hello", "").Holds("hello\n", Prompt));

        foreach (var (rows, message) in new (string[], string)[]
        {
            (["> a b"], "ab"), (["> a b"], "a  b"), (["> rm -r a b"], "rm -r ab"), (["> first last"], "first\nlast"), (["> typed hello"], "hello"), (["> hello typed"], "hello"), ([">"], "hello"),
            // A row that ends with room left is another line, whatever goes on after it.
            (["> a", "  b"], "a b"), (["> a", "      b"], "ab"), (["> " + new string('x', 20), "  xxx"], new string('x', 23)),
            (["> a", "      b"], "a\nb"), (["> a", "  b"], "a\n    b"), (["> hello"], "hello\n"), (["> hello"], "hello  "), (["> hello", ""], "hello"),
            (["> a\u00a0b"], "a b"), (["> a b"], "a\u00a0b"), (["> a    b"], "a\tb"), (["> a", "  b"], "a  \nb"),
            (["> " + words, "  word"], words + "  word"),
            // One letter that had room, and a blank or a letter that draws a blank, near the end of a row too.
            (["> " + new string('x', 34), "  y"], new string('x', 34) + "y"), (["> " + new string('x', 34), "  y"], new string('x', 34) + " y"),
            (["> a\u00a0", "  b"], "a\nb"), (["> hello\u00a0\u00a0"], "hello  "),
            // What a mark stands for is not to be read, also when the message looks like one.
            (["> [Pasted text #1 +20 lines]"], "one\ntwo"), (["> [Pasted text #1 +20 lines]"], "[Pasted text #1 +20 lines]"),
        }) Assert.IsFalse(Shown(rows).Holds(message, Prompt), string.Join('|', rows) + " for " + message);
        Assert.IsFalse(At(3, "> hello").Holds("hello", Prompt), "the cursor is in the text");

        Assert.IsTrue(Shown("> [Pasted text #1 +20 lines]").IsPasteMark);
        Assert.IsFalse(At(2, "> [Pasted text #1 +20 lines]").IsPasteMark);
        Assert.IsFalse(Shown("> [Pasted text #2 +20 lines]typed").IsPasteMark);
        Assert.IsFalse(Shown("> [Pasted text #no]").IsPasteMark);
        Assert.IsFalse(At(3, "> [Pasted text #1 +20 lines]").IsPasteMark, "the cursor is in it");
    }

    [TestMethod]
    public void ALineIsBrokenOnlyWhereItsAgentBreaksIt()
    {
        // In 40 columns: Claude Code leaves the last two free and fills a row with the start of a word that is longer
        // than one; Antigravity leaves one free and begins such a word in a row of its own.
        static bool Holds(AgentPrompt prompt, string message, params string[] rows) => AgentEditor.Read(Screen(rows.Length, rows[^1].Length, [Rule, prompt.Mark + " " + rows[0][2..], .. rows[1..], Rule]), prompt.Mark)!.Holds(message, prompt);
        static string X(int count) => new('x', count);
        foreach (var (prompt, room) in new[] { (ClaudeLink.Prompt, 36), (AntigravityLink.Prompt, 37) })
        {
            Assert.IsTrue(Holds(prompt, X(room), "  " + X(room)));
            Assert.IsTrue(Holds(prompt, X(room + 1), "  " + X(room), "  x"));
            Assert.IsTrue(Holds(prompt, X(room * 2 + 3), "  " + X(room), "  " + X(room), "  xxx"));
            Assert.IsFalse(Holds(prompt, X(room + 1), "  " + X(room - 1), "  xx"), "there was room for one more");
            Assert.IsTrue(Holds(prompt, X(room - 2) + " yy", "  " + X(room - 2), "  yy"));
            Assert.IsFalse(Holds(prompt, X(room - 2) + " y", "  " + X(room - 2), "  y"), "the word had room");
        }
        string[] filled = ["  ab " + X(33), "  " + X(7)], begun = ["  ab", "  " + X(37), "  xxx"];
        Assert.IsTrue(Holds(ClaudeLink.Prompt, "ab " + X(40), filled));
        Assert.IsFalse(Holds(AntigravityLink.Prompt, "ab " + X(40), filled));
        Assert.IsTrue(Holds(AntigravityLink.Prompt, "ab " + X(40), begun));
        Assert.IsFalse(Holds(ClaudeLink.Prompt, "ab " + X(40), ["  ab", "  " + X(36), "  xxxx"]));
    }

    [TestMethod]
    public void AMessageThatHoldsAKeyIsNotSentWithoutIt()
    {
        Assert.AreEqual("one\ntwo\n\tthree", TypedMessage.Plain("one\r\ntwo\r\tthree"));
        foreach (var text in new[] { "\u0001/model", "/mo\u0001del", "two\u001b[201~", "\u007f", "\u0085" }) Assert.IsNull(TypedMessage.Plain(text));
        // What is not seen before a slash does not hide that a command follows.
        Assert.AreEqual("model", ClaudeConversation.CommandOf("\ufeff\u200b/model"));
        Assert.AreEqual("model", ClaudeConversation.CommandOf("/mo\u200bdel"));
        foreach (var blank in new[] { "\u00a0", "\u3000", "\t", "\n", " " }) Assert.AreEqual("clear", ClaudeConversation.CommandOf("/clear" + blank + "more\ntext"));
    }

    [TestMethod]
    public void AMessageIsKeptByTheProgramOnlyWhenItsOwnListHasIt()
    {
        static TerminalScreenText Busy(params string[] above) => new([.. above, Rule, ">", Rule, "  Press up to edit queued messages"], above.Length + 1, 2, false, 40);
        const string kept = "▸ a b (alt+m to send immediately)";
        Assert.AreEqual(1, AntigravityLink.Kept(Busy("Generating...", kept), "a b"));
        Assert.AreEqual(2, AntigravityLink.Kept(Busy("Generating...", kept, kept), "a b"));
        Assert.AreEqual(1, AntigravityLink.Kept(Busy("Generating...", kept), "  a b "), "the program leaves out the blanks around it");
        Assert.AreEqual(0, AntigravityLink.Kept(Busy("Generating...", kept), "ab"), "another message");
        Assert.AreEqual(0, AntigravityLink.Kept(Busy(kept, "Generating..."), "a b"), "words of the conversation");
        Assert.AreEqual(0, AntigravityLink.Kept(new([kept, Rule, ">", Rule, "  ? for shortcuts"], 2, 2, false, 40), "a b"), "the program does not say that it keeps any");
    }

    // An agent in a terminal whose program is played by the test, and one message on its way.
    private sealed class Typing : IAsyncDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("codealta-typing-");
        private readonly DesktopTerminals _terminals;

        public Typing()
        {
            var profiles = new TerminalProfiles(static name => name == "SHELL" ? "/shell/sh" : null, static path => path == "/shell/sh", static () => [], static _ => [], windows: false, mac: false);
            _terminals = new DesktopTerminals("1.2.3", profiles, _ => Program, TimeProvider.System);
            Terminal = _terminals.Create(new TerminalRequest("project", null, _folder.FullName, null, null, false)).Terminal!;
            Terminal.Resize(80, 24);
            Agent = new TerminalAgent(Terminal, new AntigravityTerminalAgentAdapter(), "0123456789abcdef", "secret", Program.ProcessId, TimeProvider.System, static _ => 1000);
        }

        public FakeTerminalProgram Program { get; } = new();
        public DesktopTerminal Terminal { get; }
        public TerminalAgent Agent { get; }

        public async Task ShowAsync(string rows, int row, int column)
        {
            Program.Show("\u001b[?2004h\u001b[H\u001b[2J" + rows.Replace("\n", "\r\n", StringComparison.Ordinal) + $"\u001b[{row + 1};{column + 1}H");
            var first = rows.Split('\n')[^1];
            await WaitFor(() => Terminal.ReadScreen() is var screen && screen.CursorRow == row && screen.CursorColumn == column && screen.Rows.Any(shown => shown.TrimEnd() == first.TrimEnd()));
        }

        public async Task<(string Status, string? Reason, bool Entered)> SendAsync(string text, bool enter, Func<Task> echo)
        {
            (string, string?)? ended = null;
            var message = new TypedMessage("c1", text, enter, false, static () => 0);
            var typing = TypedMessage.TypeAsync(message, Agent, Prompt, (status, reason) => ended = (status, reason), null, static () => { }, CancellationToken.None);
            await WaitFor(() => typing.IsCompleted || Program.Typed.Length > 0);
            if (!typing.IsCompleted) await echo();
            await typing.WithinAsync(TestTime.Seconds(30));
            if (message.Entered) await WaitFor(() => Program.Typed.EndsWith('\r'));
            else Assert.IsFalse(Program.Typed.EndsWith('\r'), "Enter is told when it is written, and only then");
            return (ended?.Item1 ?? "", ended?.Item2, message.Entered);
        }

        public async ValueTask DisposeAsync()
        {
            await _terminals.CloseAsync();
            _folder.Delete(recursive: true);
        }
    }

    private static async Task WaitFor(Func<bool> reached)
    {
        var limit = DateTime.UtcNow + TestTime.Seconds(30);
        while (!reached())
        {
            Assert.IsTrue(DateTime.UtcNow < limit, "The state was not reached in time.");
            await Task.Delay(10);
        }
    }

    private const string FullRow = "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";

    [TestMethod]
    [DataRow("hello there", "> hello there", 13, "", null, true, DisplayName = "The message and nothing else")]
    [DataRow(FullRow + " tail end", "> " + FullRow + "\n  tail end", 10, "", null, true, DisplayName = "A message on two rows")]
    [DataRow(FullRow + "y", "> " + FullRow + "\n  y", 3, "uncertain", "pasted_not_submitted", false, DisplayName = "A letter that had room")]
    [DataRow("a\nb", "> a\u00a0\n  b", 3, "uncertain", "pasted_not_submitted", false, DisplayName = "A blank nobody sees")]
    [DataRow("hello  ", "> hello\u00a0\u00a0", 9, "uncertain", "pasted_not_submitted", false, DisplayName = "Other blanks at the end")]
    [DataRow("a long line that is cut", "> a long line\n  that is cut", 13, "uncertain", "pasted_not_submitted", false, DisplayName = "A line that ends where it had room")]
    [DataRow("if x:\n    run()", "> if x:\n  run()", 7, "uncertain", "pasted_not_submitted", false, DisplayName = "An indentation that is lost")]
    [DataRow("wide 漢字 end", "> wide 漢字 end", 15, "", null, true, DisplayName = "Wide letters")]
    [DataRow("ab", "> a b", 5, "uncertain", "pasted_not_submitted", false, DisplayName = "A blank that is not of the message")]
    [DataRow("one\ntwo", "> [Pasted text #1 +2 lines]", 27, "console", "not_whole", false, DisplayName = "A mark in place of a paste")]
    [DataRow("one\ntwo", "> [Pasted text #1 +2 lines]tail", 31, "uncertain", "pasted_not_submitted", false, DisplayName = "A mark with something beside it")]
    [DataRow("Consider 1. red 2. blue", "> 1. red\n  2. blue", 0, "uncertain", "pasted_not_submitted", false, DisplayName = "A question that took the place of the editor")]
    [DataRow("hello", ">", 2, "uncertain", "pasted_not_submitted", false, DisplayName = "No echo")]
    public async Task EnterIsPressedOnlyWhenTheEditorShowsExactlyTheMessage(string text, string echo, int column, string status, string? reason, bool entered)
    {
        await using var typing = new Typing();
        await typing.ShowAsync(Rule + "\n>\n" + Rule, 1, 2);
        var came = await typing.SendAsync(text, enter: true, () => typing.ShowAsync(Rule + "\n" + echo + "\n" + Rule, column == 0 ? 1 : echo.Split('\n').Length, column));
        Assert.AreEqual((status, reason, entered), came);
    }

    [TestMethod]
    public async Task ACommandOfTheInterfaceIsInConsoleOnlyOnceConsoleShowsIt()
    {
        foreach (var (echo, column, status, reason) in new[] { ("> /model", 8, "console", (string?)null), ("> /modeltyped", 13, "uncertain", "pasted_not_submitted"), (">", 2, "uncertain", "pasted_not_submitted") })
        {
            await using var typing = new Typing();
            await typing.ShowAsync(Rule + "\n>\n" + Rule, 1, 2);
            Assert.AreEqual((status, reason, false), await typing.SendAsync("/model", enter: false, () => typing.ShowAsync(Rule + "\n" + echo + "\n" + Rule, 1, column)), echo);
        }
        // In a terminal of a few rows the menu covers the rule: good for a command that is only put there, not for Enter.
        foreach (var enter in new[] { false, true })
        {
            await using var typing = new Typing();
            typing.Terminal.Resize(80, 3);
            await typing.ShowAsync(Rule + "\n>\n" + Rule, 1, 2);
            var came = await typing.SendAsync("/model", enter, () => typing.ShowAsync("  /model  Switch model\n  /effort  Set the effort\n> /model", 2, 8));
            Assert.AreEqual((enter ? "uncertain" : "console", enter ? "pasted_not_submitted" : null, false), came);
        }
        // Or all of the editor: the command chosen in it and the cursor say what is typed.
        foreach (var (menu, column, enter, status) in new[] { ("  > /model  Switch model", 8, false, "console"), ("  > /model  Switch model", 8, true, "uncertain"), ("  > /model  Switch model", 6, false, "uncertain"), ("  > /models  List them", 8, false, "uncertain"), ("  > /model  Switch model\n> /modeltyped", 8, false, "uncertain") })
        {
            await using var typing = new Typing();
            typing.Terminal.Resize(80, 3);
            await typing.ShowAsync(Rule + "\n>\n" + Rule, 1, 2);
            var came = await typing.SendAsync("/model", enter, () => typing.ShowAsync((menu.Contains('\n') ? "" : "\n") + menu + "\n    /effort  Set the effort", 2, column));
            Assert.AreEqual((status, status == "console" ? "menu" : "pasted_not_submitted", false), came, menu + column + enter);
        }
    }

    [TestMethod]
    public async Task NothingIsPastedBesideATextWithTheCursorBeforeIt()
    {
        await using var typing = new Typing();
        await typing.ShowAsync(Rule + "\n> tail]\n" + Rule, 1, 2);
        Assert.AreEqual(("refused", "editor_in_use", false), await typing.SendAsync("[Pasted ", enter: true, static () => Task.CompletedTask));
        Assert.AreEqual(string.Empty, typing.Program.Typed);
    }

    [TestMethod]
    public async Task WhatDependsOnTheScreenIsAskedAgainWhenItIsWritten()
    {
        await using var typing = new Typing();
        await typing.ShowAsync(Rule + "\n>\n" + Rule, 1, 2);
        // The screen, the question or the conversation changes after the key was queued and before it is written.
        var asked = 0;
        Assert.IsFalse(typing.Terminal.WriteWhen("x", null, _ => asked++ == 0, out var typed));
        Assert.AreEqual((2, string.Empty), (asked, typing.Program.Typed));
        // The program writes while its screen is looked at for the last time: what was looked at is not what it shows.
        asked = 0;
        Assert.IsFalse(typing.Terminal.WriteWhen("x", null, _ =>
        {
            if (++asked < 2) return true;
            typing.Program.Show("!");
            Thread.Sleep(TestTime.Milliseconds(300));
            return true;
        }, out typed));
        Assert.AreEqual((2, string.Empty), (asked, typing.Program.Typed));
        await WaitFor(() => typing.Terminal.ReadScreen().Rows.Any(static row => row.Contains('!', StringComparison.Ordinal)));
        // Half of a sequence is on its way to the screen.
        typing.Program.Show("\u001b[");
        await WaitFor(() => !typing.Terminal.WriteWhen(string.Empty, typed, static _ => true, out _));
        typing.Program.Show("m");
        await WaitFor(() => typing.Terminal.WriteWhen(string.Empty, typed, static _ => true, out _));
        // Or a part of a letter, after what is there already.
        foreach (var letter in new[] { "\u00e9"u8.ToArray(), "\u6f22"u8.ToArray(), "\U0001f600"u8.ToArray() })
        {
            for (var cut = 1; cut < letter.Length; cut++)
            {
                typing.Program.Show([.. "\r\u001b[2K>"u8, .. letter[..cut]]);
                await WaitFor(() => typing.Terminal.ReadScreen() is var screen && screen.Rows[screen.CursorRow] == ">" && screen.CursorColumn == 1);
                Assert.IsFalse(typing.Terminal.WriteWhen("x", typed, static _ => true, out _), $"{cut} of {letter.Length}");
                typing.Program.Show(letter[cut..]);
                await WaitFor(() => typing.Terminal.WriteWhen(string.Empty, typed, static _ => true, out _));
            }
        }
        Assert.AreEqual(string.Empty, typing.Program.Typed);
        // Whoever sends it no longer wants it: a question came after it was queued.
        foreach (var pasted in new[] { false, true })
        {
            var message = new TypedMessage("c1", "hello", true, false, static () => 0);
            if (pasted) Assert.IsTrue(message.ClaimPaste());
            asked = 0;
            Assert.IsFalse(typing.Terminal.WriteWhen("x", null, _ =>
            {
                if (++asked == 2) Assert.IsTrue(message.Withdraw(out var written) && written == pasted);
                return true;
            }, out typed, pasted ? message.ClaimEnter : message.ClaimPaste));
            Assert.AreEqual((2, string.Empty, true, false), (asked, typing.Program.Typed, message.IsOver, message.Entered));
        }
        Assert.IsTrue(typing.Terminal.WriteWhen("a", typed, static _ => true, out typed));
        await WaitFor(() => typing.Program.Typed == "a");

        // The terminal answers the program by itself, tells the focus and where the mouse is: none of it is typed.
        typing.Program.Show("\u001b[6n");
        await WaitFor(() => typing.Program.Typed.Contains('R', StringComparison.Ordinal));
        typing.Terminal.Write("\u001b[I");
        typing.Terminal.Write("\u001b[<35;3;2M");
        await WaitFor(() => typing.Terminal.WriteWhen(string.Empty, typed, static _ => true, out _));
        // A button of the mouse can choose something.
        typing.Terminal.Write("\u001b[<0;3;2M");
        await WaitFor(() => typing.Program.Typed.EndsWith("2M", StringComparison.Ordinal) && typing.Program.Typed.Contains("[<0;", StringComparison.Ordinal));
        Assert.IsFalse(typing.Terminal.WriteWhen("\r", typed, static _ => true, out var now));
        Assert.AreNotEqual(typed, now);
        // A program that no longer tells a paste from typing would read each letter as a key.
        typing.Program.Show("\u001b[?2004l");
        await WaitFor(() => !typing.Terminal.TellsPastes());
        Assert.IsFalse(typing.Terminal.WriteWhen("x", null, static _ => true, out _));
        Assert.IsFalse(typing.Program.Typed.Contains('x', StringComparison.Ordinal));
    }

    [TestMethod]
    public void AFileIsReadFromExactlyWhereItsRecordEnded()
    {
        var folder = Directory.CreateTempSubdirectory("codealta-appended-");
        try
        {
            var path = Path.Combine(folder.FullName, "t.jsonl");
            var file = new AppendedFile(path, 1024);
            Assert.AreEqual(AppendedState.Missing, file.Record().State);
            Assert.AreEqual(AppendedState.Missing, file.Fresh().State, "a file that was never there was not lost");

            // The last line is still being written: it is not of the record, and is read whole once it ends.
            File.WriteAllText(path, "one\ntwo\nthr");
            CollectionAssert.AreEqual(new[] { "one", "two" }, file.Record().Lines.ToArray());
            Assert.AreEqual(0, file.Fresh().Lines.Count);
            File.AppendAllText(path, "ee\nfour\n");
            CollectionAssert.AreEqual(new[] { "three", "four" }, file.Fresh().Lines.ToArray());

            // Replaced by something shorter, by something longer, and deleted.
            File.WriteAllText(path, "short\n");
            Assert.AreEqual(AppendedState.Rewritten, file.Fresh().State);
            CollectionAssert.AreEqual(new[] { "short" }, file.Record().Lines.ToArray());
            File.WriteAllText(path, "other\nand more than before\n");
            Assert.AreEqual(AppendedState.Rewritten, file.Fresh().State);
            file.Record();
            File.Delete(path);
            Assert.AreEqual(AppendedState.Rewritten, file.Fresh().State);

            // Only the end of a long file is read, from its first whole line.
            File.WriteAllText(path, string.Concat(Enumerable.Range(1000, 500).Select(static number => number + "\n")));
            var end = file.Record();
            Assert.IsTrue(end.Cut);
            Assert.AreEqual("1499", end.Lines[^1]);
            Assert.IsTrue(end.Lines.All(static line => line.Length == 4));

            // Written again with the same length and the same end, also when more was added at once.
            var tail = new string('t', 200) + "\n";
            File.WriteAllText(path, "original\n" + tail);
            Assert.AreEqual(2, file.Record().Lines.Count);
            Assert.AreEqual(AppendedState.Read, file.Fresh().State);
            File.WriteAllText(path, "replaced\n" + tail);
            Assert.AreEqual(AppendedState.Rewritten, file.Fresh().State);
            file.Record();
            File.WriteAllText(path, "original\n" + tail + "more\n");
            Assert.AreEqual(AppendedState.Rewritten, file.Fresh().State);

            // A line that is longer than what is read at once is passed over to its end: its rest is no line.
            File.WriteAllText(path, "one\n");
            file.Record();
            File.AppendAllText(path, new string('x', 1024 * 2 + 100));
            for (var look = 0; look < 4; look++) Assert.AreEqual(0, file.Fresh().Lines.Count);
            File.AppendAllText(path, "tail\n");
            Assert.AreEqual(0, file.Fresh().Lines.Count);
            File.AppendAllText(path, "whole\n");
            CollectionAssert.AreEqual(new[] { "whole" }, file.Fresh().Lines.ToArray());
            // So is one that a record starts in the middle of.
            File.WriteAllText(path, new string('x', 1024 * 2));
            Assert.AreEqual((true, 0), (file.Record().Cut, file.Fresh().Lines.Count));
            File.AppendAllText(path, "tail\nwhole\n");
            CollectionAssert.AreEqual(new[] { "whole" }, file.Fresh().Lines.ToArray());
        }
        finally { folder.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task APipeInThePlaceOfAFileIsNotWaitedFor()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows has no pipe among its files.");
            return;
        }
        var folder = Directory.CreateTempSubdirectory("codealta-pipe-");
        try
        {
            var commands = Directory.CreateDirectory(Path.Combine(folder.FullName, ".claude", "commands")).FullName;
            Assert.AreEqual(0, MakePipe(Path.Combine(commands, "blocked.md"), 0x180));
            File.WriteAllText(Path.Combine(folder.FullName, "real.md"), "---\ndescription: Linked\n---\n");
            File.CreateSymbolicLink(Path.Combine(commands, "linked.md"), Path.Combine(folder.FullName, "real.md"));
            var read = await Task.Run(() => (ClaudeCommands.Read(folder.FullName, Path.Combine(folder.FullName, "none"), 10), new AppendedFile(Path.Combine(commands, "blocked.md"), 1024).Record())).WithinAsync(TestTime.Seconds(30));
            Assert.AreEqual("Linked", read.Item1.Single(static command => command.Name == "linked").Description);
            Assert.AreEqual(0, read.Item2.Lines.Count);
        }
        finally { folder.Delete(recursive: true); }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "mkfifo", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern int MakePipe(string path, uint mode);
}
