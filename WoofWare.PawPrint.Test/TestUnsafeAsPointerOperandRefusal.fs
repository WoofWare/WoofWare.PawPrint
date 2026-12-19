namespace WoofWare.PawPrint.Test

open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `Unsafe.As<TFrom, TTo>(ref TFrom)` handed a native int that PawPrint holds as an identity rather
/// than as an address. Real .NET answers with a byref to wherever that is; PawPrint has no byref
/// that could say so, and refuses. The native ints it does answer for are in
/// `sourcesPure/UnsafeAsOverPointerOperand.cs`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestUnsafeAsPointerOperandRefusal =

    let private source : string =
        """
using System;
using System.Runtime.CompilerServices;

public unsafe class Program
{
    private static int Seven() => 7;

    public static int Main(string[] args)
    {
        delegate*<int> code = &Seven;
        ref int view = ref Unsafe.As<byte, int>(ref *(byte*)code);
        return Unsafe.IsNullRef(ref view) ? 1 : 0;
    }
}
"""

    [<Test>]
    let ``a function pointer reinterpreted as a byref is refused`` () : unit =
        let name = "UnsafeAsOverFunctionPointer.cs"
        let image = Roslyn.compile [ source ]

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

        // The type arguments are named, each followed by the number of its handle.
        exc.Message |> shouldContainText "Unsafe.As<System.Byte#"
        exc.Message |> shouldContainText ", System.Int32#"

        exc.Message
        |> shouldContainText
            ">: refusing to reinterpret the native int <pointer to Seven in PawPrintTestAssembly> as a managed pointer; PawPrint holds it neither as an address in storage nor as known bits, so the byref real .NET would return has no representation"
