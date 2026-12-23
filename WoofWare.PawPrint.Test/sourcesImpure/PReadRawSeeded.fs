namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PReadRawSeeded.cs`.
[<ImpureGuests>]
module PReadRawSeeded =

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_PRead`'s contract at the syscall boundary,
            // including the *order* its checks run in. Impure because that
            // order is Linux's — on a two-fault input such as a negative
            // offset with a bad fd, Linux answers EINVAL and Darwin EBADF —
            // and because several arms are about PawPrint's own simulated
            // fd table and address space. The single-fault rows all agree
            // across platforms; `ReadAllBytesSeeded.cs` is the differential
            // half.
            ImpureRegistration.runs
                { ImpureCase.make "PReadRawSeeded.cs" OraclePolicy.Never with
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
                                        name "d", SeedEntry.directory Map.empty
                                    ]
                        }
                }
        ]
