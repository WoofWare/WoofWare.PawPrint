namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `StatFieldsSeeded.cs`.
[<ImpureGuests>]
module StatFieldsSeeded =

    let registrations () : ImpureRegistration list =
        [
            // Reads every field `SystemNative_Stat`/`LStat` write, through a
            // hand-rolled P/Invoke. Impure because most of those fields
            // *cannot* agree with a real filesystem: a real file's owner is
            // whoever ran the suite, and its timestamps are "just now",
            // whereas the emulated kernel's are its boot instant. The
            // cross-runtime half of the story — which paths exist, and what
            // kind of thing lives at each — is `sourcesPure/FileExistsSeeded.cs`.
            ImpureRegistration.runs
                { ImpureCase.make "StatFieldsSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            // Deliberately *not* the defaults. A boot clock of 0
                            // would make "the seed recorded the configured instant"
                            // indistinguishable from "the seed left a zero in
                            // place", and equal uid and gid would let the two be
                            // swapped without any test noticing. The awkward
                            // millisecond count also forces the seconds/nanoseconds
                            // split to be done rather than guessed.
                            WallClockEpochMs = 1_700_000_123L
                            UserId = Some 1000u
                            GroupId = Some 2000u
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

                                Map.ofList
                                    [
                                        name "f",
                                        SeedEntry.file (
                                            Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange
                                        )
                                        name "d", SeedEntry.directory Map.empty
                                        name "lf", SeedEntry.Symlink (target "f", None)
                                        name "dang", SeedEntry.Symlink (target "nx", None)
                                    ]
                        }
                }
        ]
