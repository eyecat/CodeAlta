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
    private static TerminalScreenText Screen(int row, int column, params string[] rows) => new(["", " Agent v1", .. rows, "", ""], row + 2, column, false);

    private static readonly AgentPrompt Prompt = AntigravityLink.Prompt;

    [TestMethod]
    [DataRow('❯', "❯ ", DisplayName = "Claude Code")]
    [DataRow('>', ">", DisplayName = "Antigravity")]
    public void AnEmptyEditorIsFoundByItsMarkBetweenItsRules(char mark, string prompt)
    {
        var editor = AgentEditor.Read(Screen(1, 2, Rule, prompt, Rule, "  ? for shortcuts"), mark);
        Assert.IsTrue(editor!.IsEmpty(Prompt));
        // A terminal of a few rows ends right after the prompt.
        Assert.IsTrue(AgentEditor.Read(new([" Agent v1", Rule, prompt], 2, 2, true), mark)!.IsEmpty(Prompt));
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", Rule, prompt, ""], 2, 2, true), mark), "with room below it, its rule is there");
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", Rule, "! "], 2, 2, true), mark));
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", prompt], 1, 2, true), mark), "a mark without its rule is a text like any other");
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
        AgentEditor Shown(params string[] rows) => AgentEditor.Read(Screen(rows.Length, 5, [Rule, .. rows, Rule]), '>')!;

        Assert.IsTrue(Shown("> hello there").Holds("hello there"));
        Assert.IsTrue(Shown("> a long line that the screen", "  cuts").Holds("a long line that the screen cuts"));
        Assert.IsTrue(Shown("> abcdef", "  ghi").Holds("abcdefghi"), "a word that is longer than a row");
        Assert.IsTrue(Shown("> first", "", "  last").Holds("first\n\nlast"));
        Assert.IsTrue(Shown("> wide 漢字 and 😀 end").Holds("wide 漢字 and 😀 end"));

        Assert.IsFalse(Shown("> a b").Holds("ab"), "a blank is a part of a text");
        Assert.IsFalse(Shown("> a b").Holds("a  b"));
        Assert.IsFalse(Shown("> rm -r a b").Holds("rm -r ab"));
        Assert.IsFalse(Shown("> first last").Holds("first\nlast"));
        Assert.IsFalse(Shown("> typed hello").Holds("hello"), "something was typed before it");
        Assert.IsFalse(Shown("> hello typed").Holds("hello"), "something was typed after it");
        Assert.IsFalse(Shown(">").Holds("hello"));
        // Less than all of it: it is there, and what Enter would send cannot be read.
        foreach (var part in new[] { "> [Pasted text #1 +20 lines]", "> last line" })
        {
            Assert.IsFalse(Shown(part).Holds("first line\nlast line"));
            Assert.IsTrue(Shown(part).HoldsPartOf("first line\nlast line"));
        }
        Assert.IsFalse(Shown("> [Pasted text #2 +20 lines]typed").HoldsPartOf("first line\nlast line"));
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
            var entered = false;
            var message = new TypedMessage("c1", text, enter, false, 0);
            var typing = TypedMessage.TypeAsync(message, Agent, Prompt, static step => { step(); return true; }, (status, reason) => ended = (status, reason), () => entered = true, null, static () => { }, CancellationToken.None);
            await WaitFor(() => typing.IsCompleted || Program.Typed.Length > 0);
            if (!typing.IsCompleted) await echo();
            await typing.WithinAsync(TestTime.Seconds(30));
            Assert.AreEqual(entered, Program.Typed.EndsWith('\r'), "Enter is told when it is written, and only then");
            return (ended?.Item1 ?? "", ended?.Item2, entered);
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

    [TestMethod]
    [DataRow("hello there", "> hello there", 13, "", null, true, DisplayName = "The message and nothing else")]
    [DataRow("a long line that is cut", "> a long line\n  that is cut", 13, "", null, true, DisplayName = "A message on two rows")]
    [DataRow("wide 漢字 end", "> wide 漢字 end", 15, "", null, true, DisplayName = "Wide letters")]
    [DataRow("ab", "> a b", 5, "console", "not_whole", false, DisplayName = "A blank that is not of the message")]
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
            Assert.AreEqual(("console", enter ? "not_whole" : null, false), came);
        }
        // Or all of the editor: the command chosen in it and the cursor say what is typed.
        foreach (var (menu, column, enter, status) in new[] { ("  > /model  Switch model", 8, false, "console"), ("  > /model  Switch model", 8, true, "uncertain"), ("  > /model  Switch model", 6, false, "uncertain"), ("  > /models  List them", 8, false, "uncertain") })
        {
            await using var typing = new Typing();
            typing.Terminal.Resize(80, 3);
            await typing.ShowAsync(Rule + "\n>\n" + Rule, 1, 2);
            var came = await typing.SendAsync("/model", enter, () => typing.ShowAsync("\n" + menu + "\n    /effort  Set the effort", 2, column));
            Assert.AreEqual((status, status == "console" ? null : "pasted_not_submitted", false), came, menu + column + enter);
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
        Assert.IsTrue(typing.Terminal.WriteWhen("a", typed, static _ => true, out typed));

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
