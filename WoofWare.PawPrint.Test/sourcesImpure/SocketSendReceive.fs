namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketSendReceive.cs`.
[<ImpureGuests>]
module SocketSendReceive =

    /// `SocketSendReceive.cs` under `platform`: the synchronous Socket API and
    /// hand-rolled P/Invokes of `SystemNative_Receive`, `SystemNative_Send`,
    /// `SystemNative_GetBytesAvailable`, `SystemNative_Read` and
    /// `SystemNative_Write` over a loopback connection, including a blocking
    /// peek and receive on a second thread. Compared against the real runtime
    /// on a host of the same flavour: it asserts counts, bytes and PAL errors,
    /// on which the flavours agree.
    let private socketSendReceiveCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketSendReceive.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            // No transfer is left asleep: the blocking peek and receive the
            // worker thread made have both returned. (The SocketAsyncEngine's
            // thread sleeps in its wait for events, as it always does.)
            AssertTerminalState =
                Some (fun state ->
                    state.Kernel.Tasks
                    |> Map.toList
                    |> List.choose (fun (thread, task) ->
                        match UnixThreadState.park task |> Option.map (fun park -> park.Syscall) with
                        | Some (ParkedSyscall.ConnectionRead _ as parked)
                        | Some (ParkedSyscall.ConnectionWrite _ as parked) -> Some (thread, parked)
                        | Some _
                        | None -> None
                    )
                    |> shouldEqual []
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (socketSendReceiveCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketSendReceiveCase SimulatedUnixPlatform.macOsArm64)
        ]
