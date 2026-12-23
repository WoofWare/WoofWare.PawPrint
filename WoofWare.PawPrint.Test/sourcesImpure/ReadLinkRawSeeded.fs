namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `ReadLinkRawSeeded.cs`.
[<ImpureGuests>]
module ReadLinkRawSeeded =

    let registrations () : ImpureRegistration list =
        [
            // The three parts of `SystemNative_ReadLink`'s contract the
            // differential oracle cannot be asked about; the guest's own
            // header says why each one is here rather than in the pure
            // sibling `SystemNativeReadLink.cs`.
            ImpureRegistration.runs
                { ImpureCase.make "ReadLinkRawSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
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
                                        name "lf", SeedEntry.Symlink (target "f", None)
                                        // U+00DF then 'x': three UTF-8 bytes,
                                        // C3 9F 78, so that a one- or two-byte
                                        // truncation lands *inside* the first
                                        // character. A handler measuring .NET
                                        // characters rather than bytes agrees with
                                        // a correct one on every ASCII target, and
                                        // ASCII is all the oracle's seed validator
                                        // permits.
                                        name "mb", SeedEntry.Symlink (target "ßx", None)
                                    ]
                        }
                }
        ]
