namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `GetFileSystemTypeDarwin.cs` and `GetFileSystemTypeLinux.cs`.
[<ImpureGuests>]
module GetFileSystemType =

    /// The seed both `GetFileSystemType` flavour guests read: one file and one
    /// directory, which is all the mount has to hold for descriptors of both
    /// kinds to exist.
    let private getFileSystemTypeSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "d", SeedEntry.directory Map.empty
            ]

    let registrations () : ImpureRegistration list =
        [
            // `SystemNative_GetFileSystemType` for every kind of descriptor
            // the table holds, under each flavour in turn. Not differential:
            // the number a *file* reports is a property of whichever mount
            // the oracle's scratch directory is on, where PawPrint's is
            // `KernelConfig.Mount`. The portable half — that the
            // reported filesystem is one CoreCLR will lock, so
            // `File.WriteAllBytes` works — is in `WriteSeeded.cs` and
            // `FlockContentionSeeded.cs`.
            ImpureRegistration.runs
                { ImpureCase.make "GetFileSystemTypeLinux.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            FileSystem = getFileSystemTypeSeed
                        }
                }
            // The same checks in the same order under the Darwin flavour,
            // where `fstatfs(2)` refuses every object that is not on a
            // filesystem. This case is what pins the Darwin column even when
            // CI runs on Linux: the flavour is the kernel's configuration
            // rather than the host's.
            ImpureRegistration.runs
                { ImpureCase.make "GetFileSystemTypeDarwin.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                            FileSystem = getFileSystemTypeSeed
                        }
                }
        ]
