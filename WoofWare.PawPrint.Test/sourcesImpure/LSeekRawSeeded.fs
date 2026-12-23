namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `LSeekRawSeeded.cs`.
[<ImpureGuests>]
module LSeekRawSeeded =

    let registrations () : ImpureRegistration list =
        [
            // The `SystemNative_LSeek` rows on which Linux and Darwin
            // disagree: the order `whence` validity and seekability are
            // checked in, and the errno for an offset that leaves `int64`.
            // PawPrint answers Linux's. Everything portable — which is most
            // of the syscall, and all of `SystemNative_Read` — is in
            // `ReadSeekSeeded.cs`, the differential half.
            ImpureRegistration.runs
                { ImpureCase.make "LSeekRawSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                Map.ofList
                                    [
                                        name "f",
                                        SeedEntry.file (
                                            Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange
                                        )
                                    ]
                        }
                }
        ]
