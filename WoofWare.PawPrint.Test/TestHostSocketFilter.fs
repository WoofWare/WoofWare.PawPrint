namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.Pawprint.Test

/// When a guest's real-.NET answer is discarded because the host was filtering sockets.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHostSocketFilter =

    let private states : SocketFilterState list =
        [
            SocketFilterState.Detached
            SocketFilterState.Attached
            SocketFilterState.Unreadable
        ]

    /// Runs the oracle on a host in the state `before` until the oracle has run, and `after` then.
    let private answerWhen
        (before : SocketFilterState)
        (after : SocketFilterState)
        (fileName : string)
        : Result<string, string>
        =
        let finished = ref false

        HostSocketFilter.runOracleWith
            (fun () -> if finished.Value then after else before)
            fileName
            (fun () ->
                finished.Value <- true
                "answer"
            )

    [<Test>]
    let ``an affected guest is answered for only if no filter could have been attached on either side`` () : unit =
        for fileName in HostSocketFilter.affectedGuests do
            for before in states do
                for after in states do
                    match answerWhen before after fileName with
                    | Ok answer ->
                        answer |> shouldEqual "answer"

                        (before, after)
                        |> shouldEqual (SocketFilterState.Detached, SocketFilterState.Detached)
                    | Error reason ->
                        let blamed =
                            if before = SocketFilterState.Detached then
                                after
                            else
                                before

                        blamed |> shouldNotEqual SocketFilterState.Detached
                        Some reason |> shouldEqual (HostSocketFilter.skipReason fileName blamed)

    [<Test>]
    let ``a skip says whether the filter was seen or could not be asked about`` () : unit =
        let reason (state : SocketFilterState) : string =
            HostSocketFilter.skipReason "SocketConnect.cs" state |> Option.get

        reason SocketFilterState.Attached |> shouldContainText "macOS firewall"
        reason SocketFilterState.Unreadable |> shouldContainText "EPERM"

    [<Test>]
    let ``any other guest is answered for whatever the host is filtering`` () : unit =
        for before in states do
            for after in states do
                answerWhen before after "SocketConnectManaged.cs" |> shouldEqual (Ok "answer")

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
        HostSocketFilter.state () |> ignore<SocketFilterState>
