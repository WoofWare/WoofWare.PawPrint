namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ConsoleTerminalShim.cs`.
[<ImpureGuests>]
module ConsoleTerminalShim =

    /// `ConsoleTerminalShim.cs` under `platform`: what the shim says of a terminal where
    /// there is none. On Darwin an empty file `darwin` tells the guest so. Compared against
    /// the real runtime on a host of the same flavour.
    let private consoleTerminalShimCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "ConsoleTerminalShim.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
        }

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.runs (consoleTerminalShimCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (consoleTerminalShimCase SimulatedUnixPlatform.macOsArm64)
        ]
