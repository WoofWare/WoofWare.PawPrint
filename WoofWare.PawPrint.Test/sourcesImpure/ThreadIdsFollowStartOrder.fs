namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ThreadIdsFollowStartOrder.cs`.
[<ImpureGuests>]
module ThreadIdsFollowStartOrder =

    let registrations () : ImpureRegistration list =
        [
            // A thread's id is minted when it is started: the never-started
            // thread takes none, and the two workers, started in the reverse
            // of their construction order, take the ids after the pid in
            // start order.
            //
            // Real .NET's own runtime threads take ids too; the order alone
            // is measured by `thread-start-order.cs`.
            ImpureRegistration.runs
                { ImpureCase.make "ThreadIdsFollowStartOrder.cs" OraclePolicy.Never with
                    AssertTerminalState =
                        Some (fun state ->
                            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                            |> Seq.toArray
                            |> shouldEqual (
                                let pid = ProcessId.toInt32 UnixSystem.defaultProcessId

                                [| pid ; pid + 1 ; pid + 2 |]
                                |> Array.collect (fun value ->
                                    [|
                                        byte (value &&& 0xFF)
                                        byte ((value >>> 8) &&& 0xFF)
                                        byte ((value >>> 16) &&& 0xFF)
                                        byte ((value >>> 24) &&& 0xFF)
                                    |]
                                )
                            )

                            // The never-started thread has no task, and the workers'
                            // exits took theirs.
                            EmulatedKernel.checkTaskInvariants
                                (state.ThreadState |> Map.map (fun _ ts -> ts.Status))
                                state.Kernel
                            |> shouldEqual []
                        )
                }
        ]
