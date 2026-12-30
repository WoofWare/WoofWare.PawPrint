namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ConsoleOutputShim.cs`.
[<ImpureGuests>]
module ConsoleOutputShim =

    /// `ConsoleOutputShim.cs` under `platform`: what the shim's logging writes, and what its
    /// `printf` functions format. On Darwin an empty file `darwin` tells the guest so.
    /// Compared against the real runtime on a host of the same flavour.
    let private consoleOutputShimCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "ConsoleOutputShim.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
            ImpureRegistration.runs (consoleOutputShimCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (consoleOutputShimCase SimulatedUnixPlatform.macOsArm64)
        ]
