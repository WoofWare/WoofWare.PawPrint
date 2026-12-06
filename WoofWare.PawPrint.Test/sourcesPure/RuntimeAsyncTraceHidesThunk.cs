using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// The stack trace of an exception thrown inside a runtime-async method names each method once. On
// .NET 11 the exception below crosses the async variants of `StreamReader.ReadBufferAsync` and
// `StreamReader.ReadToEndAsyncInternal`, and is caught by each one's task-returning thunk, an IL stub
// sharing the method's name, which the runtime leaves out of stack traces as it leaves out every IL
// stub (`MethodDesc::IsDiagnosticsHidden`). So does a stack captured live inside the same methods.
//
// The trace is read as `Exception.StackTrace`, which CoreLib formats with source information
// (`new StackTrace (this, fNeedFileInfo: true)`).
//
// .NET 10's state machines give the same text for the exception: the trace formatter names a state
// machine's `MoveNext` by its method, and draws no line where an await raised the exception again.
// A live capture on .NET 10 names `ReadBufferAsync` twice, once for the method that starts its state
// machine and once for the `MoveNext` that machine is running, so the guest exits 7 there.
public class Program
{
    private sealed class ThrowingStream : Stream
    {
        // When set, `ReadAsync` captures the live stack instead of throwing, and reads end of stream.
        public string Captured;
        public bool Capture;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException ();

        public override long Position
        {
            get => throw new NotSupportedException ();
            set => throw new NotSupportedException ();
        }

        public override void Flush ()
        {
        }

        public override int Read (byte[] buffer, int offset, int count) => throw new NotSupportedException ();
        public override long Seek (long offset, SeekOrigin origin) => throw new NotSupportedException ();
        public override void SetLength (long value) => throw new NotSupportedException ();
        public override void Write (byte[] buffer, int offset, int count) => throw new NotSupportedException ();

        public override ValueTask<int> ReadAsync (Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!Capture) throw new InvalidOperationException ("from ReadAsync");
            Captured = new System.Diagnostics.StackTrace (false).ToString ();
            return new ValueTask<int> (0);
        }
    }

    private static int Occurrences (string text, string of)
    {
        int count = 0;
        for (int at = text.IndexOf (of, StringComparison.Ordinal); at >= 0; at = text.IndexOf (of, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    public static int Main (string[] args)
    {
        Task<string> faulted = new StreamReader (new ThrowingStream ()).ReadToEndAsync ();
        if (!faulted.IsFaulted) return 1;

        string[] lines = faulted.Exception.InnerException.StackTrace.TrimEnd ().Split (Environment.NewLine);

        // Each line is checked by its prefix: where the framework ships symbols, a frame ends in
        // " in <file>:line <n>".
        if (!lines[0].StartsWith ("   at Program.ThrowingStream.ReadAsync(", StringComparison.Ordinal)) return 2;
        if (lines.Length != 3) return 3;
        if (!lines[1].StartsWith ("   at System.IO.StreamReader.ReadBufferAsync(CancellationToken cancellationToken)", StringComparison.Ordinal)) return 4;
        if (!lines[2].StartsWith ("   at System.IO.StreamReader.ReadToEndAsyncInternal(CancellationToken cancellationToken)", StringComparison.Ordinal)) return 4;

        // A stack captured live inside the same methods leaves the thunks out too.
        var capturing = new ThrowingStream { Capture = true };
        if (new StreamReader (capturing).ReadToEndAsync ().Result != "") return 5;
        if (Occurrences (capturing.Captured, "at Program.ThrowingStream.ReadAsync(") != 1) return 6;
        if (Occurrences (capturing.Captured, "at System.IO.StreamReader.ReadBufferAsync(") != 1) return 7;
        if (Occurrences (capturing.Captured, "at System.IO.StreamReader.ReadToEndAsyncInternal(") != 1) return 8;

        return 0;
    }
}
