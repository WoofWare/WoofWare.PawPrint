namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PosixFAdviseWiringDarwinSeeded.cs` and `PosixFAdviseWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module PosixFAdviseWiringSeeded =

    /// The seed both `posix_fadvise`-wiring guests read: one ordinary file, the
    /// hint saying nothing about what is in it.
    let private fadviseSeed : Map<DirectoryEntryName, SeedEntry> =
        Map.ofList
            [
                DirectoryEntryName.parseOrFail "test seed" "f",
                SeedEntry.file (
                    Text.Encoding.UTF8.GetBytes "hello"
                    |> System.Collections.Immutable.ImmutableArray.CreateRange
                )
            ]

    let registrations () : ImpureRegistration list =
        [
            // `posix_fadvise`'s one flavour-dependent fact: whether the
            // platform has the call at all. A handler that hardcoded either
            // answer instead of reading
            // `SimulatedUnixPlatform.providesPosixFadvise` would satisfy
            // `TestPosixFadvise` (it passes the platform in by hand),
            // `TestFileAdvicePal` (it covers the advice screen alone) *and*
            // one of these two.
            ImpureRegistration.runs
                { ImpureCase.make "PosixFAdviseWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            // The default already, stated explicitly because this
                            // case's whole subject is which flavour is configured.
                            UnixPlatform = SimulatedUnixPlatform.linuxX64
                            FileSystem = fadviseSeed
                        }
                }
            ImpureRegistration.runs
                { ImpureCase.make "PosixFAdviseWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem = fadviseSeed
                        }
                }
        ]
