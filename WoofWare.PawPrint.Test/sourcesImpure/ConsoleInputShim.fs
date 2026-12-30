namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ConsoleInputShim.cs`.
[<ImpureGuests>]
module ConsoleInputShim =

    /// `ConsoleInputShim.cs` under `platform`: what the shim makes of a standard
    /// input that is not a terminal. On Darwin an empty file `darwin` tells the guest so. Compared against
    /// the real runtime on a host of the same flavour.
    let private consoleInputShimCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        { ImpureCase.make "ConsoleInputShim.cs" OraclePolicy.WhenHostMatchesEmulatedFlavour with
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
            ImpureRegistration.runs (consoleInputShimCase SimulatedUnixPlatform.linuxX64)
            ImpureRegistration.runs (consoleInputShimCase SimulatedUnixPlatform.macOsArm64)
        ]
