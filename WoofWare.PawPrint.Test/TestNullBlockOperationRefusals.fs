namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The block operations through a null endpoint that PawPrint refuses, because real .NET's answer
/// is a NullReferenceException the guest can catch at some lengths and a fatal access violation at
/// others, or depends on what lies beyond the storage the other endpoint names. The cases PawPrint
/// answers are in `sourcesPure/SpanBlockOperationsOverNull.cs`.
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

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: refusing a copy of 8 bytes from a source that does not lie within its storage to a null destination"

    [<Test>]
    let ``a copy to null from a source that runs past the end of its storage is refused`` () : unit =
        // Real .NET reads all eight bytes before it writes to null, and seven of them are whatever
        // follows the block.
        let exc =
            runRefused
                "CopyFromStraddlingSourceToNull.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); new Span<long>(p + 15, 1).CopyTo(new Span<long>(null, 1));"

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: refusing a copy of 8 bytes from a source that does not lie within its storage to a null destination"

    [<Test>]
    let ``a copy to null of more bytes than the interpreter can address is refused`` () : unit =
        // Real .NET raises here, having read sixty bytes past the end of the array.
        let exc =
            runRefused
                "CopyOfTwoGigabytesToNull.cs"
                "byte[] live = new byte[4]; fixed (byte* p = live) { NativeMemory.Copy(p, null, 0x80000000u); }"

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: byte count 2147483648 exceeds the interpreter Int32 byte-offset model"

    [<Test>]
    let ``a copy from null to a destination outside its storage is refused`` () : unit =
        // Real .NET reads the destination's first byte before the null source once the copy is long
        // enough to go to native code.
        let exc =
            runRefused
                "CopyFromNullToOutsideStorage.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); NativeMemory.Copy(null, p + 16, 4);"

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: refusing a copy from a null source to a destination whose first byte does not lie within its storage"

    [<Test>]
    let ``a copy to null from a freed native block is refused`` () : unit =
        let exc =
            runRefused
                "CopyFromFreedBlockToNull.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); NativeMemory.Free(p); NativeMemory.Copy(p, null, 4);"

        exc.Message
        |> shouldContainText
            "SpanHelpers.Memmove: refusing a copy of 4 bytes from a source that does not lie within its storage to a null destination"

    [<Test>]
    let ``a clear of references through null is refused`` () : unit =
        let exc =
            runRefused
                "ClearReferencesThroughNull.cs"
                "MemoryMarshal.CreateSpan(ref Unsafe.NullRef<object>(), 3).Clear();"

        exc.Message
        |> shouldContainText
            "Span`1.Clear: refusing to clear 3 elements, of a type containing references, through a null reference"

    [<Test>]
    let ``cpblk from null to an unmodelled address is refused`` () : unit =
        // Real .NET raises at this length, and on linux-x64 dies above 2048 bytes, where the copy
        // goes to native code and the destination is read first.
        let exc =
            runRefused
                "CpblkFromNullToUnmodelledAddress.cs"
                "Unsafe.CopyBlock(ref Unsafe.AsRef<byte>((void*)0x100000000UL), ref Unsafe.NullRef<byte>(), 1);"

        exc.Message
        |> shouldContainText
            "Unsafe.CopyBlock: refusing a copy between a null endpoint and the unmodelled address 0x100000000"

    [<Test>]
    let ``cpblk from an unmodelled address to null is refused`` () : unit =
        let exc =
            runRefused
                "CpblkFromUnmodelledAddressToNull.cs"
                "Unsafe.CopyBlock(ref Unsafe.NullRef<byte>(), ref Unsafe.AsRef<byte>((void*)0x100000000UL), 1);"

        exc.Message
        |> shouldContainText
            "Unsafe.CopyBlock: refusing a copy between a null endpoint and the unmodelled address 0x100000000"

    [<Test>]
    let ``cpblk from null to an unmanaged pointer value is refused`` () : unit =
        let exc =
            runRefused "CpblkFromNullToUnmanagedPointer.cs" "Unsafe.CopyBlock((void*)0x100000000UL, null, 1);"

        exc.Message
        |> shouldContainText "Unsafe.CopyBlock: refusing to dereference unmanaged pointer value 4294967296"

    [<Test>]
    let ``cpblk to null from a source that runs past the end of its storage is refused`` () : unit =
        // Real .NET reads all eight bytes before it writes to null, and seven of them are whatever
        // follows the block.
        let exc =
            runRefused
                "CpblkFromStraddlingSourceToNull.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); Unsafe.CopyBlock(null, p + 15, 8);"

        exc.Message
        |> shouldContainText
            "Unsafe.CopyBlock: refusing a copy of 8 bytes from a source that does not lie within its storage to a null destination"

    [<Test>]
    let ``cpblk to null of more bytes than the interpreter can address is refused`` () : unit =
        // Real .NET raises here, having read sixty bytes past the end of the array.
        let exc =
            runRefused
                "CpblkOfTwoGigabytesToNull.cs"
                "byte[] live = new byte[4]; Unsafe.CopyBlock(ref Unsafe.NullRef<byte>(), ref live[0], 0x80000000u);"

        exc.Message
        |> shouldContainText "Unsafe.CopyBlock: byte count 2147483648 exceeds the interpreter Int32 byte-offset model"

    [<Test>]
    let ``cpblk from null to a destination outside its storage is refused`` () : unit =
        let exc =
            runRefused
                "CpblkFromNullToOutsideStorage.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); Unsafe.CopyBlock(p + 16, null, 4);"

        exc.Message
        |> shouldContainText
            "Unsafe.CopyBlock: refusing a copy from a null source to a destination whose first byte does not lie within its storage"

    [<Test>]
    let ``cpblk to null from a freed native block is refused`` () : unit =
        let exc =
            runRefused
                "CpblkFromFreedBlockToNull.cs"
                "byte* p = (byte*)NativeMemory.AllocZeroed(16); NativeMemory.Free(p); Unsafe.CopyBlock(null, p, 4);"

        exc.Message
        |> shouldContainText
            "Unsafe.CopyBlock: refusing a copy of 4 bytes from a source that does not lie within its storage to a null destination"
