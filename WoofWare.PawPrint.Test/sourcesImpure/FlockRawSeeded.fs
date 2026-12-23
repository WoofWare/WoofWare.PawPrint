namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FlockRawSeeded.cs`.
[<ImpureGuests>]
module FlockRawSeeded =

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_FLock`'s contract on the points where Linux and
            // Darwin disagree — operation validation, `flock` on a
            // pipe, and the raw number of `EWOULDBLOCK`. PawPrint simulates
            // Linux, so a *pure* case would assert whichever machine ran it;
            // the guest's header carries the measured table for both.
            // `FlockContentionSeeded.cs` is the cross-runtime half.
            ImpureRegistration.runs
                { ImpureCase.make "FlockRawSeeded.cs" OraclePolicy.Never with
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
