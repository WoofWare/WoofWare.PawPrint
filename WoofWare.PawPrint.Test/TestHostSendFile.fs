namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostSendFile =

    [<Test>]
    let ``a guest that sends a file is not compared exactly where it says its host cannot run it`` () : unit =
        for fileName in HostSendFile.affectedGuests do
            match HostSendFile.skipReason fileName (RealRuntimeResult.NormalExit HostSendFile.incomparable) with
            | Some reason -> reason |> shouldContainText fileName
            | None -> failwith $"%s{fileName} would be compared"

            for real in
                [
                    RealRuntimeResult.NormalExit 0
                    RealRuntimeResult.NormalExit 100
                    RealRuntimeResult.UnhandledException "report"
                ] do
                HostSendFile.skipReason fileName real |> shouldEqual None

    [<Test>]
    let ``any other guest is compared whatever it exits with`` () : unit =
        HostSendFile.skipReason "SocketSendReceive.cs" (RealRuntimeResult.NormalExit HostSendFile.incomparable)
        |> shouldEqual None
