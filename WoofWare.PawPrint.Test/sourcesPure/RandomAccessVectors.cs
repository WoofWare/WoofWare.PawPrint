using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32.SafeHandles;

// `RandomAccess.Read` and `RandomAccess.Write` of a list of buffers, which CoreLib makes one
// `preadv` and as many `pwritev`s as it takes.
//
// The exit code is the index of the first check that failed; 0 means all passed.
class Program
{
    static List<Memory<byte>> Buffers(params int[] lengths) =>
        lengths.Select(length => new Memory<byte>(Enumerable.Repeat((byte)'.', length).ToArray())).ToList();

    static string Text(IEnumerable<Memory<byte>> buffers) =>
        string.Join("|", buffers.Select(buffer => Encoding.ASCII.GetString(buffer.Span)));

    static List<ReadOnlyMemory<byte>> Contents(params string[] texts) =>
        texts.Select(text => new ReadOnlyMemory<byte>(Encoding.ASCII.GetBytes(text))).ToList();

    static int Main(string[] args)
    {
        int check = 1;
        using (SafeFileHandle handle = File.OpenHandle("f", FileMode.CreateNew, FileAccess.ReadWrite))
        {
            RandomAccess.Write(handle, Contents("abc", "", "defg", "hij"), 0);
            if (File.ReadAllText("f") != "abcdefghij") return check;

            // Over the middle, and past the end, leaving a hole.
            check = 2;
            RandomAccess.Write(handle, Contents("XY", "Z"), 4);
            if (File.ReadAllText("f") != "abcdXYZhij") return check;
            check = 3;
            RandomAccess.Write(handle, Contents("!", "?"), 12);
            if (File.ReadAllText("f") != "abcdXYZhij\0\0!?") return check;

            // Writes of nothing.
            check = 4;
            RandomAccess.Write(handle, Contents(), 50);
            RandomAccess.Write(handle, Contents("", ""), 50);
            if (RandomAccess.GetLength(handle) != 14) return check;

            // Each buffer is filled before the next, and what the file has no
            // bytes for is left alone.
            check = 5;
            List<Memory<byte>> buffers = Buffers(3, 0, 4, 2);
            if (RandomAccess.Read(handle, buffers, 0) != 9 || Text(buffers) != "abc||dXYZ|hi") return check;
            check = 6;
            buffers = Buffers(2, 5, 3);
            if (RandomAccess.Read(handle, buffers, 10) != 4 || Text(buffers) != "\0\0|!?...|...") return check;
            check = 7;
            buffers = Buffers(2, 2);
            if (RandomAccess.Read(handle, buffers, 14) != 0 || Text(buffers) != "..|..") return check;
            check = 8;
            if (RandomAccess.Read(handle, Buffers(0, 0), 0) != 0) return check;

            // Part of an array.
            check = 9;
            byte[] whole = Encoding.ASCII.GetBytes("----------");
            var parts = new List<Memory<byte>> { whole.AsMemory(6, 3), whole.AsMemory(1, 2) };
            if (RandomAccess.Read(handle, parts, 0) != 5 || Encoding.ASCII.GetString(whole) != "-dX---abc-") return check;
        }

        // More buffers than one call takes: a read stops at 1024, and a write
        // goes on.
        check = 10;
        using (SafeFileHandle handle = File.OpenHandle("many", FileMode.CreateNew, FileAccess.ReadWrite))
        {
            string expected = string.Concat(Enumerable.Range(0, 1030).Select(i => (char)('a' + i % 26)));
            RandomAccess.Write(handle, Contents(expected.Select(c => c.ToString()).ToArray()), 0);
            if (File.ReadAllText("many") != expected) return check;

            check = 11;
            List<Memory<byte>> buffers = Buffers(Enumerable.Repeat(1, 1030).ToArray());
            if (RandomAccess.Read(handle, buffers, 0) != 1024) return check;
            check = 12;
            if (string.Concat(buffers.Select(b => (char)b.Span[0])) != expected.Substring(0, 1024) + "......") return check;
        }

        // A handle that may not be read, or written.
        check = 13;
        using (SafeFileHandle handle = File.OpenHandle("f", FileMode.Open, FileAccess.Write))
        {
            try
            {
                RandomAccess.Read(handle, Buffers(1), 0);
                return check;
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        check = 14;
        using (SafeFileHandle handle = File.OpenHandle("f", FileMode.Open, FileAccess.Read))
        {
            try
            {
                RandomAccess.Write(handle, Contents("a"), 0);
                return check;
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        check = 15;
        using (SafeFileHandle handle = File.OpenHandle("f", FileMode.Open, FileAccess.ReadWrite))
        {
            RandomAccess.WriteAsync(handle, Contents("12", "3"), 1).AsTask().GetAwaiter().GetResult();
            List<Memory<byte>> buffers = Buffers(1, 4);
            long read = RandomAccess.ReadAsync(handle, buffers, 0).AsTask().GetAwaiter().GetResult();
            if (read != 5 || Text(buffers) != "a|123X") return check;
        }

        return 0;
    }
}
