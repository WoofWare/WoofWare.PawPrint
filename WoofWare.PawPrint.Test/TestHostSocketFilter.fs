namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.Pawprint.Test

/// When a guest's real-.NET answer is discarded because the host was filtering sockets.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostSocketFilter =

    /// Runs the oracle with a filter attached before it, after it, or both, as given.
    let private answerWhen (before : bool) (after : bool) (fileName : string) : string option =
        let finished = ref false

        HostSocketFilter.runOracleWith
            (fun () -> if finished.Value then after else before)
            fileName
            (fun () ->
                finished.Value <- true
                "answer"
            )

    [<Test>]
    let ``an affected guest is answered for only if no filter was seen on either side`` () : unit =
        for fileName in HostSocketFilter.affectedGuests do
            answerWhen false false fileName |> shouldEqual (Some "answer")
            answerWhen true false fileName |> shouldEqual None
            answerWhen false true fileName |> shouldEqual None
            answerWhen true true fileName |> shouldEqual None

    [<Test>]
    let ``any other guest is answered for whatever the host is filtering`` () : unit =
        for before in [ false ; true ] do
            for after in [ false ; true ] do
                answerWhen before after "SocketConnectManaged.cs" |> shouldEqual (Some "answer")

    [<Test>]
    let ``each affected guest is one that is compared`` () : unit =
        // A renamed guest would otherwise leave its old name exempting nothing.
        for runtime in EmulatedRuntime.supported do
            let impure =
                (TestImpureCases.onRuntime runtime).Run
                |> List.filter (fun case -> case.Oracle <> OraclePolicy.Never)
                |> List.map (fun case -> case.FileName)

            let compared =
                Set.union (Set.ofList impure) (TestPureCases.runSetsOn runtime).Simple

            Set.difference HostSocketFilter.affectedGuests compared |> shouldEqual Set.empty

    [<Test>]
    let ``this host can be asked`` () : unit =
        HostSocketFilter.isAttached () |> ignore<bool>
