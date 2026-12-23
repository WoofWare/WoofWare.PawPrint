namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `TransferPositionDarwinSeeded.cs` and `TransferPositionLinuxSeeded.cs`.
[<ImpureGuests>]
module TransferPositionSeeded =

    let registrations () : ImpureRegistration list =
        [
            // Linux's EINVAL for a transfer that would carry the file
            // position past INT64_MAX, through all four entry points, and
            // where it sits against the range screen and EISDIR. Configured
            // as arm64 rather than the default x86-64, so that a handler
            // which read the platform from anywhere but the kernel it was
            // given would be caught. Not differential: the Darwin half
            // answers these reads 0.
            ImpureRegistration.runs
                { ImpureCase.make "TransferPositionLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.linuxArm64
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                Map.ofList
                                    [
                                        name "f",
                                        SeedEntry.file (
                                            Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange
                                        )
                                        name "d", SeedEntry.directory Map.empty
                                    ]
                        }
                }
            // The same reads under Darwin, which has no such check, and its
            // answers at INT64_MAX itself.
            ImpureRegistration.runs
                { ImpureCase.make "TransferPositionDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                Map.ofList
                                    [
                                        name "f",
                                        SeedEntry.file (
                                            Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange
                                        )
                                        name "d", SeedEntry.directory Map.empty
                                    ]
                        }
                }
        ]
