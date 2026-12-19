namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `MathF.Truncate` given a signalling NaN, which PawPrint refuses. Real .NET's answer depends on how the call site was
/// compiled: where the JIT expands the call to `frintz`/`roundss`, the NaN comes back quietened, and where it does not
/// (at tier 0 and under MinOpts), the managed body reaches the C library's `modff`, which on macOS hands it back
/// unquietened. Every other argument, quiet NaNs included, has one answer on every route, and PawPrint gives it.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestMathFTruncateSignallingNaN =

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

    /// A guest that truncates the float32 with bits `bits` and returns the result's bits.
    let private truncating (bits : uint32) : string =
        $"return BitConverter.SingleToInt32Bits (MathF.Truncate (BitConverter.Int32BitsToSingle (unchecked ((int) 0x%08x{bits}u))));"

    [<TestCase(0x7F80_0001u)>]
    [<TestCase(0x7F80_0123u)>]
    [<TestCase(0x7FBF_FFFFu)>]
    [<TestCase(0xFF80_0001u)>]
    [<TestCase(0xFFBF_FFFFu)>]
    let ``MathF.Truncate of a signalling NaN is refused`` (bits : uint32) : unit =
        let name = $"MathFTruncateSignallingNaN%08x{bits}.cs"

        let exc =
            Assert.Throws<GuestFailureException> (fun () -> run name (truncating bits) |> ignore<RunOutcome>)

        exc.Message
        |> shouldContainText
            $"MathF.Truncate: refusing the signalling NaN with bits %08x{bits}, whose truncation depends on how CoreCLR compiled the call"

    [<TestCase(0x7FC0_0000u, 0x7FC0_0000u)>]
    [<TestCase(0x7FC0_0123u, 0x7FC0_0123u)>]
    [<TestCase(0xFFFF_FFFFu, 0xFFFF_FFFFu)>]
    [<TestCase(0x7F80_0000u, 0x7F80_0000u)>]
    [<TestCase(0xFF80_0000u, 0xFF80_0000u)>]
    [<TestCase(0xBFC0_0000u, 0xBF80_0000u)>]
    [<TestCase(0x8000_0001u, 0x8000_0000u)>]
    let ``MathF.Truncate of any other argument is answered`` (bits : uint32, expected : uint32) : unit =
        let name = $"MathFTruncateAnswered%08x{bits}.cs"

        match run name (truncating bits) with
        | RunOutcome.NormalExit (state, _, _) -> uint32 state.LatchedExitCode |> shouldEqual expected
        | other -> failwith $"%s{name}: PawPrint did not exit normally: %O{other}"
