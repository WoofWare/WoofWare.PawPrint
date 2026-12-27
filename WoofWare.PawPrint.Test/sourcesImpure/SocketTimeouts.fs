namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `SocketTimeouts.cs`.
[<ImpureGuests>]
module SocketTimeouts =

    /// `SocketTimeouts.cs` under `platform`: calls on blocking sockets that time
    /// out, from CoreLib, and the shim's screens, from hand-rolled P/Invokes. On
    /// Darwin an empty file `darwin` tells the guest so. Compared against the
    /// real runtime on a host of the same flavour.
    let private socketTimeoutsCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "SocketTimeouts.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
                        | Some (ParkedSyscall.Accept _ as parked)
                        | Some (ParkedSyscall.ConnectionRead _ as parked)
                        | Some (ParkedSyscall.ConnectionWrite _ as parked)
                        | Some (ParkedSyscall.DatagramReceive _ as parked) -> Some (thread, parked)
                        | Some _
                        | None -> None
                    )
                    |> shouldEqual []
                )
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (socketTimeoutsCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (socketTimeoutsCase SimulatedUnixPlatform.macOsArm64)
        ]
