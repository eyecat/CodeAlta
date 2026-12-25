using System.Security.Cryptography;
using System.Text;

namespace CodeAlta.Desktop.Terminals.Agents;

/// <summary>What looking at a file that a program appends to found.</summary>
internal enum AppendedState
{
    /// <summary>The lines are those asked for.</summary>
    Read,
    /// <summary>There is no such file.</summary>
    Missing,
    /// <summary>What was read before is no longer in the file: it was replaced, written again, cut or deleted.</summary>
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
/// <para>
/// A file that changed is read again as far back as <see cref="Kept"/>, to tell one that grew from one that was
/// written anew with the same length or more.
/// </para>
/// </summary>
/// <param name="path">The file.</param>
/// <param name="maximum">The most bytes read at once. A line that is longer is passed over.</param>
internal sealed class AppendedFile(string path, int maximum)
{
    /// <summary>How many of the last bytes that were read are compared at least, when there are as many.</summary>
    internal const int Kept = 4 * 1024 * 1024;
    // A file written again within the time its system tells apart looks unchanged: it is compared until it is older.
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(2);

    private long _offset, _from;
    // What was read from _from to _offset.
    private IncrementalHash _read = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private (long Length, DateTime Written) _seen;
    private bool _found, _skipping;

    /// <summary>Reads the last lines of the file. What <see cref="Fresh"/> gives next follows them.</summary>
    public AppendedLines Record()
    {
        (_offset, _from, _found, _skipping, _seen) = (0, 0, false, false, default);
        _read.GetHashAndReset();
        try
        {
            if (Length(path) is not { } length) return new(AppendedState.Missing, []);
            _found = true;
            if (length == 0) return new(AppendedState.Read, []);
            using var stream = Open();
            var cut = stream.Length > maximum;
            _offset = _from = cut ? stream.Length - maximum : 0;
            // What starts in the middle of a line is not a line, and the last one may still be written.
            _skipping = cut;
            return new(AppendedState.Read, Lines(stream), cut);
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
            var seen = (stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle));
            if (seen == _seen) return new(AppendedState.Read, []);
            if (!IsTheSame(stream)) return new(AppendedState.Rewritten, []);
            var lines = Lines(stream);
            // All of it was read, and what is written from now on has another time.
            if (stream.Length - _offset < maximum && DateTime.UtcNow - seen.Item2 > Settled) _seen = seen;
            return new(AppendedState.Read, lines);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new(AppendedState.Unreadable, []); }
    }

    private FileStream Open() => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // The whole lines from the offset on.
    private string[] Lines(FileStream stream)
    {
        stream.Position = _offset;
        var bytes = new byte[(int)Math.Clamp(stream.Length - _offset, 0, maximum)];
        stream.ReadExactly(bytes);
        var start = 0;
        if (_skipping)
        {
            start = Array.IndexOf(bytes, (byte)'\n') + 1;
            _skipping = start == 0;
        }
        var end = Array.LastIndexOf(bytes, (byte)'\n');
        // No line ends in as much as is read at once: this one is passed over, to its end.
        if (end < 0 && bytes.Length == maximum) _skipping = true;
        var count = _skipping ? bytes.Length : Math.Max(start, end + 1);
        _read.AppendData(bytes, 0, count);
        _offset += count;
        return end < start || _skipping ? [] : Encoding.UTF8.GetString(bytes, start, end - start).Split('\n');
    }

    // Whether the file still has, before the offset, what was read there.
    private bool IsTheSame(FileStream stream)
    {
        var from = _offset - _from > 2L * Kept ? _offset - Kept : _from;
        var kept = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var again = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = new byte[(int)Math.Min(256 * 1024, _offset - _from)];
        stream.Position = _from;
        for (var at = _from; at < _offset;)
        {
            var count = stream.Read(bytes, 0, (int)Math.Min(bytes.Length, _offset - at));
            if (count == 0) break;
            again.AppendData(bytes, 0, count);
            var before = (int)Math.Clamp(from - at, 0, count);
            kept.AppendData(bytes, before, count - before);
            at += count;
        }
        if (!again.GetHashAndReset().AsSpan().SequenceEqual(_read.GetCurrentHash()))
        {
            kept.Dispose();
            return false;
        }
        _read.Dispose();
        (_read, _from) = (kept, from);
        return true;
    }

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
