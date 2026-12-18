namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The block operations through a null endpoint that PawPrint refuses, because real .NET's answer
/// is a NullReferenceException the guest can catch at some lengths and a fatal access violation at
/// others. The cases PawPrint answers are in `sourcesPure/SpanBlockOperationsOverNull.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNullBlockOperationRefusals =

    let private source (body : string) : string =
        $$"""
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public unsafe class Program
{
    public static int Main(string[] args)
    {
        try
        {
            {{body}}
        }
        catch (NullReferenceException)
        {
            return 1;
        }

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
    let ``a copy from an unmodelled address to null is refused`` () : unit =
        // Real .NET reads the source first at this length, and dies.
        let exc =
            runRefused
                "CopyFromUnmodelledAddressToNull.cs"
                "MemoryMarshal.CreateSpan(ref Unsafe.AsRef<byte>((void*)0x100000000UL), 1).CopyTo(new Span<byte>(null, 1));"

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: refusing a copy between a null endpoint and the unmodelled address 0x100000000"

    [<Test>]
    let ``a copy from null to an unmodelled address is refused`` () : unit =
        let exc =
            runRefused
                "CopyFromNullToUnmodelledAddress.cs"
                "new Span<byte>(null, 1).CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.AsRef<byte>((void*)0x100000000UL), 1));"

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: refusing a copy between a null endpoint and the unmodelled address 0x100000000"

    [<Test>]
    let ``a copy between null and a byref outside its storage is refused`` () : unit =
        // Real .NET reads the source first at this length, at an address nothing is mapped at, and dies.
        let exc =
            runRefused
                "CopyFromOutsideStorageToNull.cs"
                "long[] a = new long[1]; MemoryMarshal.CreateSpan(ref Unsafe.Add(ref a[0], int.MaxValue), 1).CopyTo(new Span<long>(null, 1));"

        // The refusal is that of the read of the live endpoint's first byte.
        exc.Message |> shouldContainText "array index 2147483647 >= length 1"
        exc.Message |> shouldContainText "Buffer.Memmove"

    [<Test>]
    let ``a clear of references through null is refused`` () : unit =
        let exc =
            runRefused
                "ClearReferencesThroughNull.cs"
                "MemoryMarshal.CreateSpan(ref Unsafe.NullRef<object>(), 3).Clear();"

        exc.Message
        |> shouldContainText
            "Span`1.Clear: refusing to clear 3 elements, of a type containing references, through a null reference"
