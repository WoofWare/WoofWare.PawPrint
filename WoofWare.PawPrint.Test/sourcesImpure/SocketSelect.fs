namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketSelect.cs`.
[<ImpureGuests>]
module SocketSelect =

    /// `SocketSelect.cs` under `platform`: which of several
    /// sockets are ready, from CoreLib and from hand-rolled P/Invokes. On Darwin an empty file `darwin` tells the guest so.
    /// Compared against the real runtime on a host of the same flavour.
    let private socketSelectCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketSelect.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        match SimulatedUnixPlatform.flavour platform with
                        | SimulatedUnixFlavour.Linux -> Map.empty
                        | SimulatedUnixFlavour.Darwin ->
                            Map.ofList
                                [
                                    DirectoryEntryName.parseOrFail "test seed" "darwin",
                                    SeedEntry.file ImmutableArray.Empty
                                ]
                }
            // Every call that slept has returned.
            AssertTerminalState =
                Some (fun state ->
                    state.Kernel.Tasks
                    |> Map.toList
                    |> List.choose (fun (thread, task) ->
                        match UnixThreadState.park task |> Option.map (fun park -> park.Syscall) with
                        | Some (ParkedSyscall.Select _) -> Some thread
                        | Some _
                        | None -> None
                    )
                    |> shouldEqual []
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (socketSelectCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketSelectCase SimulatedUnixPlatform.macOsArm64)
        ]
