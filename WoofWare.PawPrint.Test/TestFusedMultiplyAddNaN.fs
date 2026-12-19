namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `Math.FusedMultiplyAdd` and `MathF.FusedMultiplyAdd` given a NaN operand, which PawPrint refuses. Real .NET returns
/// a NaN there, but its sign depends on whether the JIT folded a negation of an operand into the call, which the
/// operands' values do not show.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFusedMultiplyAddNaN =

    let private source (body : string) : string =
        $$"""
using System;

public static class Program
{
    public static int Main(string[] args)
    {
        {{body}}
    }
}
"""

    let private run (name : string) (body : string) : RunOutcome =
        let image = Roslyn.compile [ source body ]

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

        BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
        |> ExpectRun.ended

    /// A guest that computes `Math.FusedMultiplyAdd` of the doubles with these bits and returns the low bits of the
    /// result's.
    let private fusedMultiplyAdd (x : uint64) (y : uint64) (z : uint64) : string =
        let operand (bits : uint64) : string =
            $"BitConverter.Int64BitsToDouble (unchecked ((long) 0x%016x{bits}UL))"

        $"return (int) BitConverter.DoubleToInt64Bits (Math.FusedMultiplyAdd (%s{operand x}, %s{operand y}, %s{operand z}));"

    /// A guest that computes `MathF.FusedMultiplyAdd` of the float32s with these bits and returns the result's bits.
    let private fusedMultiplyAddSingle (x : uint32) (y : uint32) (z : uint32) : string =
        let operand (bits : uint32) : string =
            $"BitConverter.Int32BitsToSingle (unchecked ((int) 0x%08x{bits}u))"

        $"return BitConverter.SingleToInt32Bits (MathF.FusedMultiplyAdd (%s{operand x}, %s{operand y}, %s{operand z}));"

    // A quiet or a signalling NaN, of either sign, in each position; two NaNs; and a NaN addend to an infinite times a
    // zero, where the product alone would generate a NaN.
    [<TestCase(0x7FF8_0000_0000_0000UL, 0x3FF0_0000_0000_0000UL, 0x3FF0_0000_0000_0000UL)>]
    [<TestCase(0x3FF0_0000_0000_0000UL, 0xFFF0_0000_0000_0123UL, 0x3FF0_0000_0000_0000UL)>]
    [<TestCase(0x3FF0_0000_0000_0000UL, 0x3FF0_0000_0000_0000UL, 0xFFF8_0000_0000_0123UL)>]
    [<TestCase(0x3FF0_0000_0000_0000UL, 0x3FF0_0000_0000_0000UL, 0x7FF0_0000_0000_0001UL)>]
    [<TestCase(0x7FF8_0000_0000_0001UL, 0x3FF0_0000_0000_0000UL, 0x7FF0_0000_0000_0002UL)>]
    [<TestCase(0x0000_0000_0000_0000UL, 0x7FF0_0000_0000_0000UL, 0x7FF8_0000_0000_0000UL)>]
    let ``Math.FusedMultiplyAdd of a NaN operand is refused`` (x : uint64, y : uint64, z : uint64) : unit =
        let name = $"MathFusedMultiplyAddNaN%016x{x}%016x{y}%016x{z}.cs"

        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run name (fusedMultiplyAdd x y z) |> ignore<RunOutcome>)

        exc.Message
        |> shouldContainText
            $"Math.FusedMultiplyAdd refuses a NaN operand, at bits %016x{x}, %016x{y}, %016x{z}: the sign of the NaN real .NET returns depends on whether the JIT folded a negation into the call"

    [<TestCase(0x7FC0_0000u, 0x3F80_0000u, 0x3F80_0000u)>]
    [<TestCase(0x3F80_0000u, 0xFF80_0123u, 0x3F80_0000u)>]
    [<TestCase(0x3F80_0000u, 0x3F80_0000u, 0xFFC0_0123u)>]
    [<TestCase(0x3F80_0000u, 0x3F80_0000u, 0x7F80_0001u)>]
    [<TestCase(0x7FC0_0001u, 0x3F80_0000u, 0x7F80_0002u)>]
    [<TestCase(0x0000_0000u, 0x7F80_0000u, 0x7FC0_0000u)>]
    let ``MathF.FusedMultiplyAdd of a NaN operand is refused`` (x : uint32, y : uint32, z : uint32) : unit =
        let name = $"MathFFusedMultiplyAddNaN%08x{x}%08x{y}%08x{z}.cs"

        let exc =
            Assert.Throws<GuestFailureException> (fun () ->
                run name (fusedMultiplyAddSingle x y z) |> ignore<RunOutcome>
            )

        exc.Message
        |> shouldContainText
            $"MathF.FusedMultiplyAdd refuses a NaN operand, at bits %08x{x}, %08x{y}, %08x{z}: the sign of the NaN real .NET returns depends on whether the JIT folded a negation into the call"
