namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostSendFile =

    [<Test>]
    let ``a guest that sends a file is compared exactly where the host is fit for it`` () : unit =
        for fileName in HostSendFile.affectedGuests do
            HostSendFile.runOracleWith (fun () -> HostSendFileState.Usable) fileName (fun () -> 3)
            |> shouldEqual (Ok 3)

            for state in [ HostSendFileState.Denied ; HostSendFileState.TakesWholeFile ] do
                let notRun () : int = failwith "the oracle ran"

                match HostSendFile.runOracleWith (fun () -> state) fileName notRun with
                | Ok answer -> failwith $"%s{fileName} was compared: %d{answer}"
                | Error reason -> reason |> shouldContainText fileName

    [<Test>]
    let ``any other guest is compared without asking the host`` () : unit =
        HostSendFile.runOracleWith (fun () -> failwith "the host was asked") "SocketSendReceive.cs" (fun () -> 3)
        |> shouldEqual (Ok 3)

    /// Asking must answer, rather than throw, on whatever host this runs on.
    [<Test>]
    let ``the host says whether it can be compared with`` () : unit =
        HostSendFile.state () |> ignore<HostSendFileState>
