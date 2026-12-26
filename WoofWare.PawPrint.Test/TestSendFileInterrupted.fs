namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestSendFileInterrupted =

    [<Test>]
    let ``a sendfile that a signal interrupts on macOS is refused, for .NET's bug there`` () : unit =
        let refusal =
            Assert.Throws<GuestFailureException> (fun () ->
                ImpureCase.run ImpureGuests.SocketSendFile.interruptedOnDarwin
            )

        refusal.Message |> shouldContainText "SystemNative_SendFile: from fd "
        refusal.Message |> shouldContainText "a signal interrupted the call"

        refusal.Message
        |> shouldContainText "https://github.com/dotnet/runtime/issues/139898"
