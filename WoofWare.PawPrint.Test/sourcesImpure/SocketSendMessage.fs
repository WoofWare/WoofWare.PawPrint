namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketSendMessage.cs`.
[<ImpureGuests>]
module SocketSendMessage =

    /// `SocketSendMessage.cs` under `platform`: `SystemNative_SendMessage` from
    /// CoreLib's `Socket.Send` of a list of buffers and `Socket.SendTo`, and from
    /// hand-rolled P/Invokes, including a blocking gather-send that sleeps until
    /// a reader drains it. The TCP buffers are as small as the flavour admits, so
    /// that the guest's bytes outgrow them. Compared against the
    /// real runtime on a host of the same flavour, whose buffers are the
    /// defaults: it asserts counts, bytes and PAL errors, which no buffer size
    /// changes.
    let private socketSendMessageCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let config =
            match SimulatedUnixPlatform.flavour platform with
            | SimulatedUnixFlavour.Linux ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpaceMax = Some 30000
                    TcpReceiveSpace = Some 10000
                }
            | SimulatedUnixFlavour.Darwin ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpace = Some UnixMachineState.darwinLoopbackSendPipe
                    TcpReceiveSpace = Some UnixMachineState.darwinLoopbackReceivePipe
                }

        {
            FileName = "SocketSendMessage.cs"
            ExpectedReturnCode = 0
            KernelConfig = config
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            // The blocking gather-send has returned: no transfer is left asleep.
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
            ImpureRegistration.runs (socketSendMessageCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketSendMessageCase SimulatedUnixPlatform.macOsArm64)
        ]
