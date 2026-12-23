namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Moving a pointer to one local variable by the `Unsafe.ByteOffset` between it and another. Real .NET
/// gives a pointer to the other. PawPrint keeps each local in storage of its own, so to it the result
/// would be a place outside the first one, and it refuses.
///
/// What a guest may do with such an offset is in `sourcesPure/UnsafeByteOffsetStackSlots.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestStackSlotOffsetRefusal =

    /// `Main` returns 0 if `moved`, an expression, is the value of `b`.
    let private source (moved : string) : string =
        $$"""
using System.Runtime.CompilerServices;

public static unsafe class Program
{
    public static int Main()
    {
        long a = 1;
        long b = 2;
        nint offset = Unsafe.ByteOffset(ref a, ref b);
        return {{moved}} == b ? 0 : 1;
    }
}
"""

    [<TestCase("Unsafe.AddByteOffset(ref a, offset)", "-8")>]
    [<TestCase("Unsafe.SubtractByteOffset(ref a, -offset)", "8")>]
    [<TestCase("Unsafe.As<byte, long>(ref Unsafe.Add(ref Unsafe.As<long, byte>(ref a), offset))", "-8")>]
    [<TestCase("*(long*)((byte*)&a + offset)", "-8")>]
    [<TestCase("*(long*)((long)&a + (long)offset)", "-8")>]
    let ``moving a pointer by the offset between two locals is refused`` (moved : string, distance : string) : unit =
        let name = "StackSlotOffsetMovesPointer.cs"
        let image = Roslyn.compile [ source moved ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory
        use peImage = new MemoryStream (image)

        let host =
            HostConfig.Default (
                FrameworkUnderTest.assembliesFor
                    (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                    GuestApplication.InMemory
            )

        let exc =
            Assert.Throws<GuestFailureException> (fun () ->
                BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        exc.Message
        |> shouldContainText $"<byte offset of %s{distance} between two stack slots>"
