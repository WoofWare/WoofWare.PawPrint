namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `FileSystemTypeNfs.cs`.
[<ImpureGuests>]
module FileSystemTypeNfs =

    let registrations () : ImpureRegistration list =
        [
            // The one filesystem whose *behaviour* differs: CoreCLR will not
            // take a shared lock under write access on NFS. Pairs with
            // `FlockContentionSeeded.cs` check 10, which is the same two
            // opens under the default filesystem, where they do contend.
            ImpureRegistration.runs
                { ImpureCase.make "FileSystemTypeNfs.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            Mount = Some EmulatedMount.Nfs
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
