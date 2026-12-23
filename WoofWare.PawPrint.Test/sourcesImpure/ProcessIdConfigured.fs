namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ProcessIdConfigured.cs`.
[<ImpureGuests>]
module ProcessIdConfigured =

    /// Build one registration of `ProcessIdConfigured.cs`, whose guest echoes the
    /// process ID it observed to stdout as four little-endian bytes. `None` runs
    /// it under `KernelConfig.Default`, pinning `UnixSystem.defaultProcessId` as
    /// part of the replay contract.
    let private processIdCase (pid : int32 option) : EndToEndTestCase =
        let expected =
            pid |> Option.defaultValue (ProcessId.toInt32 UnixSystem.defaultProcessId)

        {
            FileName = "ProcessIdConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                match pid with
                | None -> KernelConfig.Default
                | Some pid ->
                    { KernelConfig.Default with
                        ProcessId = ProcessId.parseOrFail "test" pid
                    }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual
                        [|
                            byte (expected &&& 0xFF)
                            byte ((expected >>> 8) &&& 0xFF)
                            byte ((expected >>> 16) &&& 0xFF)
                            byte ((expected >>> 24) &&& 0xFF)
                        |]
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (processIdCase None)
            // Small enough to fit in a byte, so the case above is not the only
            // one that pins the handler to the configuration.
            ImpureRegistration.runs (processIdCase (Some 3))
            // The largest process ID Linux hands out: one below the largest
            // `pid_max` it accepts. It needs all but the top byte, so a handler
            // truncating to 16 bits is caught here.
            ImpureRegistration.runs (processIdCase (Some 4194303))
        ]
