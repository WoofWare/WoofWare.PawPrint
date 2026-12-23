namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PipeRaw.cs`.
[<ImpureGuests>]
module PipeRaw =

    /// Build one registration of `PipeRaw.cs` under `platform`. The guest's own
    /// checks say what the handlers answer of a pipe's ends; the assertion here
    /// is that closing both freed the pipe from the kernel's table.
    let private pipeRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeRaw.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    let system = state.Kernel.System

                    // Only the standard streams' pipes are left, which the
                    // guest was launched with and still holds.
                    UnixSystem.pipes system
                    |> Map.forall (fun _ pipe ->
                        match pipe.Origin with
                        | PipeOrigin.Launched _ -> true
                        | PipeOrigin.Made _ -> false
                    )
                    |> shouldEqual true

                    // The launch made three pipes and the guest two, so the
                    // next one made is the sixth.
                    match
                        UnixPipe.pipe2 (LoneProcess.leader system) 0 (UserBuffer.Mapped KernelAddress.ByValue) system
                    with
                    | Pipe2Answer.Created _, after ->
                        Set.difference
                            (UnixSystem.pipes after |> Map.keys |> Set.ofSeq)
                            (UnixSystem.pipes system |> Map.keys |> Set.ofSeq)
                        |> shouldEqual (Set.singleton (PipeId 5L))
                    | other -> failwith $"making one more pipe: %A{other}"
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (pipeRawCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (pipeRawCase SimulatedUnixPlatform.macOsArm64)
        ]
