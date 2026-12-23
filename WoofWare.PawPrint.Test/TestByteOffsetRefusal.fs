namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// What PawPrint refuses to do with the `Unsafe.ByteOffset` between two storage containers, because it
/// depends on where they are in memory.
///
/// What a guest may do with such an offset is in `sourcesPure/UnsafeByteOffsetStackSlots.cs`, for two
/// local variables or arguments, and `sourcesPure/CrossArrayOffsetEquality.cs`, for two arrays.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestByteOffsetRefusal =

    /// The reason that PawPrint gives for refusing a guest whose `Main` has this body.
    let private refusalOf (body : string) : string =
        let name = "ByteOffsetRefusal.cs"

        let image =
            Roslyn.compile
                [
                    $$"""
using System.Runtime.CompilerServices;

public static unsafe class Program
{
    public static int Main()
    {
        {{body}}
    }
}
"""
                ]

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

    /// Each expression is a way of writing `b` on real .NET. PawPrint keeps each local in storage of its
    /// own, so to it the result would be a place outside `a`.
    [<TestCase("Unsafe.AddByteOffset(ref a, offset)", "-8")>]
    [<TestCase("Unsafe.SubtractByteOffset(ref a, -offset)", "8")>]
    [<TestCase("Unsafe.As<byte, long>(ref Unsafe.Add(ref Unsafe.As<long, byte>(ref a), offset))", "-8")>]
    [<TestCase("*(long*)((byte*)&a + offset)", "-8")>]
    [<TestCase("*(long*)((long)&a + (long)offset)", "-8")>]
    let ``moving a pointer by the offset between two locals is refused`` (moved : string, distance : string) : unit =
        refusalOf
            $"long a = 1; long b = 2; nint offset = Unsafe.ByteOffset(ref a, ref b); return %s{moved} == b ? 0 : 1;"
        |> shouldContainText $"<byte offset of %s{distance} between two stack slots>"

    /// Each cast overflows on real .NET if the offset is negative, so in one of the two directions. In which
    /// is up to the allocator and the JIT.
    [<TestCase("checked((nuint)offset)", "Conv_ovf_u")>]
    [<TestCase("checked((nuint)(long)offset)", "Conv_ovf_u")>]
    [<TestCase("checked((nint)unchecked((nuint)offset))", "Conv_ovf_i_un")>]
    [<TestCase("checked((nint)unchecked((ulong)offset))", "Conv_ovf_i_un")>]
    let ``a cast that overflows if the offset between two arrays is negative is refused``
        (cast : string, opcode : string)
        : unit
        =
        for direction in [ "ref x[0], ref y[0]" ; "ref y[0], ref x[0]" ] do
            refusalOf
                $"int[] x = new int[4]; int[] y = new int[4]; nint offset = Unsafe.ByteOffset(%s{direction}); return %s{cast} == 0 ? 1 : 0;"
            |> shouldContainText $"%s{opcode}: refusing to convert the byte offset"
