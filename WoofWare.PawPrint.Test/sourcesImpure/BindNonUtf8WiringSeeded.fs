namespace WoofWare.PawPrint.Test.ImpureGuests

open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `BindNonUtf8WiringDarwinSeeded.cs` and `BindNonUtf8WiringLinuxSeeded.cs`.
[<ImpureGuests>]
module BindNonUtf8WiringSeeded =

    /// Shared by the two guests that bind names which are not UTF-8, so that the
    /// only thing that differs between them is the configured flavour.
    let private bindNonUtf8WiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "d", SeedEntry.directory (Map.ofList [ name "f", SeedEntry.file ImmutableArray.Empty ])
                name "ro", SeedEntry.Directory (Map.empty, PermissionBits.parseOrFail "test seed" 0o555, None)
            ]

    let registrations () : ImpureRegistration list =
        [
            // Binding a name that is not UTF-8 under a **Darwin** kernel is
            // EILSEQ, in the raw numbering and the PAL's. Paired with the
            // Linux case below, where the same bindings succeed; neither
            // alone catches a handler that ignored the configured flavour.
            // Not uid 0, so that the unwritable-parent row is a real refusal.
            ImpureRegistration.runs
                { ImpureCase.make "BindNonUtf8WiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            UserId = Some 1000u
                            FileSystem = bindNonUtf8WiringSeed
                        }
                }
            ImpureRegistration.runs
                { ImpureCase.make "BindNonUtf8WiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                            UserId = Some 1000u
                            FileSystem = bindNonUtf8WiringSeed
                        }
                }
        ]
