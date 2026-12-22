namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The kinds of request to `libSystem.Native`'s allocator that PawPrint refuses, because glibc and
/// Darwin need not answer them alike: a reallocation to nothing, and an aligned size that is not a
/// multiple of the alignment. CoreLib makes neither, so the guests here call the shim themselves.
/// The requests PawPrint answers are in `sourcesPure/NativeMemoryRealloc.cs` and its neighbours.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNativeHeapRefusals =

    let private source (call : string) : string =
        $$"""
using System.Runtime.InteropServices;

public unsafe class Program
{
    [DllImport("libSystem.Native")] static extern void* SystemNative_Realloc(void* ptr, nuint newSize);
    [DllImport("libSystem.Native")] static extern void* SystemNative_AlignedAlloc(nuint alignment, nuint size);
    [DllImport("libSystem.Native")] static extern void* SystemNative_AlignedRealloc(void* ptr, nuint alignment, nuint newSize);

    public static int Main(string[] args)
    {
        void* p = NativeMemory.AlignedAlloc(64, 64);
        return {{call}} == null ? 1 : 0;
    }
}
"""

    [<TestCase("SystemNative_Realloc(p, 0)", "SystemNative_Realloc: a size of 0 is not modelled")>]
    [<TestCase("SystemNative_AlignedAlloc(64, 65)",
               "SystemNative_AlignedAlloc: size 65 is not a multiple of the alignment 64")>]
    [<TestCase("SystemNative_AlignedAlloc(8, 9)",
               "SystemNative_AlignedAlloc: size 9 is not a multiple of the alignment 8")>]
    [<TestCase("SystemNative_AlignedRealloc(p, 64, 65)",
               "SystemNative_AlignedRealloc: size 65 is not a multiple of the alignment 64")>]
    [<TestCase("SystemNative_AlignedRealloc(p, 64, nuint.MaxValue)",
               "SystemNative_AlignedRealloc: size 18446744073709551615 is not a multiple of the alignment 64")>]
    let ``a request the C libraries need not agree about is refused`` (call : string) (expected : string) : unit =
        let name = "NativeHeapRefusal.cs"
        let image = Roslyn.compile [ source call ]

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

        let refusal =
            Assert.Throws<GuestFailureException> (fun () ->
                BoundedRun.runWith loggerFactory BoundedRun.defaultMaxSteps name (Some name) peImage host
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        refusal.Message |> shouldContainText expected
