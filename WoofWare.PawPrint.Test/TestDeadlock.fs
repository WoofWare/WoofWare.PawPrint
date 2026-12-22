namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// A guest's deadlock is something its run returns: a host sweeping thread schedules looks for one
/// by matching on the run's end.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestDeadlock =

    /// Writes one byte to standard output, and then two threads take two locks in opposite orders.
    /// Each waits until the other holds its first lock before it asks for its second, so every
    /// schedule deadlocks.
    let private crossedLocks : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Threading;

static class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int SystemNative_Write(IntPtr fd, byte* buffer, int bufferSize);

    static readonly object First = new object();
    static readonly object Second = new object();
    static readonly ManualResetEvent FirstHeld = new ManualResetEvent(false);
    static readonly ManualResetEvent SecondHeld = new ManualResetEvent(false);

    static void FirstThenSecond()
    {
        Monitor.Enter(First);
        FirstHeld.Set();
        SecondHeld.WaitOne();
        Monitor.Enter(Second); // WANTS SECOND
    }

    static void SecondThenFirst()
    {
        Monitor.Enter(Second);
        SecondHeld.Set();
        FirstHeld.WaitOne();
        Monitor.Enter(First); // WANTS FIRST
    }

    static unsafe int Main()
    {
        byte output = 42;
        SystemNative_Write((IntPtr)1, &output, 1);

        Thread one = new Thread(FirstThenSecond);
        Thread two = new Thread(SecondThenFirst);
        one.Start();
        two.Start();
        one.Join(); // JOINS
        two.Join();
        return 7;
    }
}
"""

    let private run (name : string) (source : string) (pctSeed : uint64 option) : RunEnd =
        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (Roslyn.compileWithSymbols [ source ])

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        Program.run
            loggerFactory
            (Some name)
            peImage
            { HostConfig.Default dotnetRuntimes with
                PctSeed = pctSeed
            }

    let private stdoutOf (state : IlMachineState) : byte list =
        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
        |> Seq.toList

    [<Test>]
    let ``Program.run returns when the guest deadlocks, with what the guest wrote`` () : unit =
        let runEnd = run "CrossedLocks.cs" crossedLocks None
        RunEnd.state runEnd |> stdoutOf |> shouldEqual [ 42uy ]
