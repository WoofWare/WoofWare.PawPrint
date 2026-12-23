namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `PWriteRawSeeded.cs`.
[<ImpureGuests>]
module PWriteRawSeeded =

    let registrations () : ImpureRegistration list =
        [
            // The write path's three unarbitrable parts: the descriptor whose
            // errno the platforms disagree about (fd 0, a pipe's read end,
            // where Linux lets unseekability win and Darwin unwritability);
            // everything that turns on a file's mode, since a privileged
            // process bypasses those rules and the oracle's uid is not this
            // suite's to choose, where PawPrint's is configuration; and the
            // timestamps a write does and does not move, which need
            // PawPrint's deterministic clock to state without racing a real
            // filesystem's granularity.
            // `WriteSeeded.cs` is the differential half.
            ImpureRegistration.runs
                { ImpureCase.make "PWriteRawSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem =
                                let name (s : string) =
                                    DirectoryEntryName.parseOrFail "test seed" s

                                let bytes (s : string) =
                                    Text.Encoding.UTF8.GetBytes s |> ImmutableArray.CreateRange

                                let mode (m : int) =
                                    PermissionBits.parseOrFail "test seed" m

                                Map.ofList
                                    [
                                        name "f", SeedEntry.file (bytes "hello")
                                        name "ro", SeedEntry.File (bytes "hello", mode 0o444, None)
                                        name "wo", SeedEntry.File (bytes "hello", mode 0o200, None)
                                        // Set-user-ID; set-group-ID on a
                                        // group-executable file, which is the shape
                                        // whose bit a write strips; and sticky, which
                                        // it must not.
                                        name "suid", SeedEntry.File (bytes "hello", mode 0o4755, None)
                                        name "sgid", SeedEntry.File (bytes "hello", mode 0o2755, None)
                                        name "sticky", SeedEntry.File (bytes "hello", mode 0o1755, None)
                                    ]
                        }
                }
        ]
