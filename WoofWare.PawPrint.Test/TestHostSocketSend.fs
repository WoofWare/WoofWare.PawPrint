namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostSocketSend =

    [<Test>]
    let ``a guest that fills a connection is not compared exactly where it says its host cannot run it`` () : unit =
        for fileName in HostSocketSend.affectedGuests do
            match HostSocketSend.skipReason fileName (RealRuntimeResult.NormalExit HostSocketSend.incomparable) with
            | Some reason -> reason |> shouldContainText fileName
            | None -> failwith $"%s{fileName} would be compared"

            for real in
                [
                    RealRuntimeResult.NormalExit 0
                    RealRuntimeResult.NormalExit 100
                    RealRuntimeResult.UnhandledException "report"
                ] do
                HostSocketSend.skipReason fileName real |> shouldEqual None

    [<Test>]
    let ``any other guest is compared whatever it exits with`` () : unit =
        HostSocketSend.skipReason "SocketSendReceive.cs" (RealRuntimeResult.NormalExit HostSocketSend.incomparable)
        |> shouldEqual None
