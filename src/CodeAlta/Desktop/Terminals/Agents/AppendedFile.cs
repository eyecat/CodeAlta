using System.Text;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What looking at a file that a program appends to found.</summary>
internal enum AppendedState
{
    /// <summary>The lines are those asked for.</summary>
    Read,
    /// <summary>There is no such file.</summary>
    Missing,
    /// <summary>What was read before is no longer in the file: it was replaced, cut or deleted.</summary>
    Rewritten,
    /// <summary>The file cannot be read now.</summary>
    Unreadable,
}

/// <summary>Whole lines of a file.</summary>
/// <param name="State">What was found.</param>
/// <param name="Lines">The lines, the oldest first.</param>
/// <param name="Cut">Whether the file has lines before them that were not read.</param>
internal sealed record AppendedLines(AppendedState State, IReadOnlyList<string> Lines, bool Cut = false);

/// <summary>
/// A file a program appends whole lines to, read as it grows: first its end, as the record, then what follows
/// exactly from there. One reader uses it at a time. Only a regular file is opened, which never waits for a writer.
/// </summary>
/// <param name="path">The file.</param>
/// <param name="maximum">The most bytes read at once.</param>
internal sealed class AppendedFile(string path, int maximum)
{
    private long _offset;
    // The bytes before the offset: a file that no longer has them there is not the one that was read.
    private byte[] _last = [];
    private bool _found;

    /// <summary>Reads the last lines of the file. What <see cref="Fresh"/> gives next follows them.</summary>
    public AppendedLines Record()
    {
        (_offset, _last, _found) = (0, [], false);
        try
        {
            if (Length(path) is not { } length) return new(AppendedState.Missing, []);
            _found = true;
            if (length == 0) return new(AppendedState.Read, []);
            using var stream = Open();
            var cut = stream.Length > maximum;
            var from = cut ? stream.Length - maximum : 0;
            var bytes = Bytes(stream, from);
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            Remember(from, bytes, end + 1);
            // What starts in the middle of a line is not a line, and the last one may still be written.
            var start = cut ? Array.IndexOf(bytes, (byte)'\n') + 1 : 0;
            return new(AppendedState.Read, end < start ? [] : Encoding.UTF8.GetString(bytes, start, end - start).Split('\n'), cut);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new(AppendedState.Unreadable, []); }
    }

    /// <summary>Reads the whole lines appended since the last look.</summary>
    public AppendedLines Fresh()
    {
        try
        {
            if (Length(path) is not { } length) return new(_found ? AppendedState.Rewritten : AppendedState.Missing, []);
            _found = true;
            if (length < _offset) return new(AppendedState.Rewritten, []);
            if (length == 0) return new(AppendedState.Read, []);
            using var stream = Open();
            var bytes = Bytes(stream, _offset - _last.Length);
            if (!bytes.AsSpan().StartsWith(_last)) return new(AppendedState.Rewritten, []);
            var end = Array.LastIndexOf(bytes, (byte)'\n');
            if (end < _last.Length)
            {
                // A line longer than what is read at once is passed over.
                if (bytes.Length == maximum) Remember(_offset - _last.Length, bytes, bytes.Length);
                return new(AppendedState.Read, []);
            }
            var lines = Encoding.UTF8.GetString(bytes, _last.Length, end - _last.Length).Split('\n');
            Remember(_offset - _last.Length, bytes, end + 1);
            return new(AppendedState.Read, lines);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new(AppendedState.Unreadable, []); }
    }

    private FileStream Open() => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private byte[] Bytes(FileStream stream, long from)
    {
        stream.Position = from;
        var bytes = new byte[(int)Math.Clamp(stream.Length - from, 0, maximum)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private void Remember(long from, byte[] bytes, int count)
        => (_offset, _last) = (from + count, bytes[Math.Max(0, count - 64)..count]);

    /// <summary>
    /// The length of a file, a link followed; null when there is none. What is no regular file (a pipe, a device) has
    /// the length 0, and is so never opened.
    /// </summary>
    internal static long? Length(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null)
        {
            if (file.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo target) return null;
            file = target;
        }
        return file.Exists ? file.Length : null;
    }
}
