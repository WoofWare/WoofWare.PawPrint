namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The calls to the private `Math.SinCos(double, double*, double*)` and `MathF.SinCos(float, float*, float*)` that
/// PawPrint refuses: those whose two destinations overlap in any byte. What such a call leaves there depends on the
/// order in which the platform C library's `sincos` stores its two results, and on how a partial overlap interleaves
/// them, which PawPrint does not know for every platform. CoreLib passes two distinct locals, so only a guest naming
/// the private method through `[UnsafeAccessor]` can reach this. `sourcesPure/MathSinCosAdjacentDestinations.cs` pins
/// the destinations that merely neighbour each other, which PawPrint answers.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSinCosOverlapRefusals =

    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static unsafe class Program
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SinCos")]
    private static extern void SinCos(
        [UnsafeAccessorType("System.Math, System.Private.CoreLib")] object math, double x, double* sin, double* cos);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SinCos")]
    private static extern void SinCosF(
        [UnsafeAccessorType("System.MathF, System.Private.CoreLib")] object math, float x, float* sin, float* cos);

    public static int Main(string[] args)
    {
        {{body}}
        return 0;
    }
}
"""

    let private runRefused (name : string) (body : string) : GuestFailureException =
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

        Assert.Throws<GuestFailureException> (fun () ->
            BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
            |> ExpectRun.ended
            |> ignore<RunOutcome>
        )

    [<Test>]
    let ``Math.SinCos with one destination for both results is refused`` () : unit =
        let exc =
            runRefused "MathSinCosOneDestination.cs" "double d = 0; SinCos(null, 0.5, &d, &d);"

        exc.Message
        |> shouldContainText "Math.SinCos(double, double*, double*): refusing destinations `sin` and `cos` that overlap"

    [<Test>]
    let ``MathF.SinCos with one destination for both results is refused`` () : unit =
        let exc =
            runRefused "MathFSinCosOneDestination.cs" "float f = 0; SinCosF(null, 0.5f, &f, &f);"

        exc.Message
        |> shouldContainText "MathF.SinCos(float, float*, float*): refusing destinations `sin` and `cos` that overlap"

    [<Test>]
    let ``Math.SinCos with destinations overlapping in half their bytes is refused`` () : unit =
        let exc =
            runRefused
                "MathSinCosPartialOverlap.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); SinCos(null, 0.5, (double*)p, (double*)(p + 4));"

        exc.Message
        |> shouldContainText "Math.SinCos(double, double*, double*): refusing destinations `sin` and `cos` that overlap"

    [<Test>]
    let ``MathF.SinCos with destinations overlapping in one byte is refused`` () : unit =
        // The cosine's destination ends in the sine's first byte.
        let exc =
            runRefused
                "MathFSinCosPartialOverlap.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); SinCosF(null, 0.5f, (float*)(p + 3), (float*)p);"

        exc.Message
        |> shouldContainText "MathF.SinCos(float, float*, float*): refusing destinations `sin` and `cos` that overlap"
