namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `WriteDarwinSeeded.cs`.
[<ImpureGuests>]
module WriteDarwinSeeded =

    let registrations () : ImpureRegistration list =
        [
            // The write path's Darwin arms, which `PWriteRawSeeded.cs` cannot
            // reach because it runs on the default Linux flavour: which of
            // unwritability and unseekability wins for a pipe, and whether the
            // access mode is settled before a negative offset (it is for
            // `pread` on Darwin and not for `pwrite`, where Linux checks the
            // offset first for both).
            //
            // Configured as macOS for the same reason `SpliceLengthSeeded.cs`
            // is: on the default kernel these rows have different answers, so
            // there is no flavour that exercises both files.
            ImpureRegistration.runs
                { ImpureCase.make "WriteDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem =
                                Map.ofList
                                    [
                                        DirectoryEntryName.parseOrFail "test seed" "f",
                                        SeedEntry.file (
                                            Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange
                                        )
                                    ]
                        }
                }
        ]
