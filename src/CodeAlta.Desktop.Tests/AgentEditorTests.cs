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

    [TestMethod]
    [DataRow('❯', "❯ ", DisplayName = "Claude Code")]
    [DataRow('>', ">", DisplayName = "Antigravity")]
    public void AnEmptyEditorIsFoundByItsMarkBetweenItsRules(char mark, string prompt)
    {
        var editor = AgentEditor.Read(Screen(1, 2, Rule, prompt, Rule, "  ? for shortcuts"), mark, pasted: false);
        Assert.AreEqual(new AgentEditor(string.Empty, true), editor);
        // A terminal of a few rows ends right after the prompt.
        Assert.AreEqual(new AgentEditor(string.Empty, true), AgentEditor.Read(new([" Agent v1", Rule, prompt], 2, 2, true), mark, pasted: false));
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", Rule, "! "], 2, 2, true), mark, pasted: false));
        Assert.IsNull(AgentEditor.Read(new([" Agent v1", prompt], 1, 2, true), mark, pasted: false), "a mark without its rule is a text like any other");
        // The shell mode has the same place with another mark: what is typed there is run.
        Assert.IsNull(AgentEditor.Read(Screen(1, 2, Rule, "! ", Rule, "  ! for shell mode"), mark, pasted: false));
        Assert.IsNull(AgentEditor.Read(Screen(1, 9, Rule, "! echo hi", Rule), mark, pasted: false));
    }

    [TestMethod]
    public void AScreenThatAsksSomethingHasNoEditor()
    {
        // The permission of Claude Code: a rule above it, none below, and a cursor on the first answer.
        Assert.IsNull(AgentEditor.Read(Screen(5, 1, Rule, " Bash command", " touch zz1", "", " Do you want to proceed?", " ❯ 1. Yes", "   2. No", "", " tab to amend"), '❯', pasted: false));
        Assert.IsNull(AgentEditor.Read(Screen(3, 2, Rule, "  Ask · Color", "  Which color?", "  ❯ 1. Red", "    2. Blue"), '❯', pasted: false));
        // The question of Antigravity has the mark of its prompt on the chosen answer.
        Assert.IsNull(AgentEditor.Read(Screen(2, 0, Rule, "Question 1/1: Pick one?", "> 1. red", "  2. blue", "  3. Write-in...", "esc to cancel"), '>', pasted: false));
        // What an agent wrote before is not its editor, whatever it looks like.
        Assert.IsNull(AgentEditor.Read(Screen(5, 0, Rule, "> hello", Rule, "", "Generating", "", ""), '>', pasted: false));
    }

    [TestMethod]
    public void AMessageIsHeldOnlyWhenItIsAllTheEditorHolds()
    {
        var empty = new AgentEditor(string.Empty, true);
        AgentEditor Shown(params string[] rows) => AgentEditor.Read(Screen(1, 5, [Rule, .. rows, Rule]), '>', pasted: false)!;

        Assert.IsTrue(Shown("> hello there").Holds("hello there", empty));
        Assert.IsTrue(Shown(">", "  hello", "", "  last").Holds("\n\nhello\n\nlast", empty), "blank lines");
        Assert.IsTrue(Shown("> a long line that the screen", "  cuts").Holds("a long line that the screen cuts", empty));
        Assert.IsTrue(Shown("> [Pasted text #1 +20 lines]").Holds("many\nlines", empty));
        Assert.IsTrue(Shown("> last line").Holds("first line\nlast line", empty), "an editor that is too small shows the end");

        Assert.IsFalse(Shown("> typed hello").Holds("hello", empty), "something was typed before it");
        Assert.IsFalse(Shown("> hello typed").Holds("hello", empty), "something was typed after it");
        Assert.IsFalse(Shown("> [Pasted text #2 +20 lines]typed").Holds("many\nlines", empty));
        Assert.IsFalse(Shown(">").Holds("hello", empty));

        // A hint and a text with the cursor before it look the same. What is there after the paste tells them apart.
        var hint = AgentEditor.Read(Screen(1, 2, Rule, "> Press up to edit queued messages", Rule), '>', pasted: false)!;
        Assert.IsTrue(hint.AtStart);
        Assert.IsTrue(Shown("> hello").Holds("hello", hint));
        Assert.IsFalse(Shown("> helloPress up to edit queued messages").Holds("hello", hint));
        Assert.IsFalse(Shown("> messages").Holds("send the messages", hint), "an end alone proves nothing then");
        Assert.IsFalse(hint.Holds("Press up to edit queued messages", hint), "nothing changed");
    }

    [TestMethod]
    public void AMenuOverTheRuleOfASmallTerminalDoesNotHideWhatWasPasted()
    {
        var empty = new AgentEditor(string.Empty, true);
        var menu = new TerminalScreenText(["  ❯ /model      Switch model", "    /effort     Set the effort", "❯ /model"], 2, 8, true);
        Assert.IsNull(AgentEditor.Read(menu, '❯', pasted: false), "nothing says that this is the editor");
        Assert.IsTrue(AgentEditor.Read(menu, '❯', pasted: true)!.Holds("/model", empty));
        Assert.IsFalse(AgentEditor.Read(menu, '❯', pasted: true)!.Holds("/mode", empty));
        // Another mode, a menu in front of the prompt, and an answer that is chosen are still no editor.
        Assert.IsNull(AgentEditor.Read(new(["    /effort", "! /model"], 1, 8, true), '❯', pasted: true));
        Assert.IsNull(AgentEditor.Read(new(["  ❯ /model      Switch model", "    /effort"], 0, 3, true), '❯', pasted: true));
        // The rows above a prompt that has its rule are not of the message.
        Assert.IsTrue(AgentEditor.Read(Screen(1, 5, Rule, "❯ hello", "  there", Rule), '❯', pasted: true)!.Holds("hello there", empty));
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
