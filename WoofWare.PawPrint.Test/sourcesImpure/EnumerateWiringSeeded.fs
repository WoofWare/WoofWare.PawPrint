namespace WoofWare.PawPrint.Test.ImpureGuests

open System
open System.Collections.Immutable
open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `EnumerateWiringDarwinSeeded.cs` and `EnumerateWiringLinuxSeeded.cs`.
[<ImpureGuests>]
module EnumerateWiringSeeded =

    /// Shared by the two enumeration wiring guests, so that the only thing that
    /// differs between them is the configured flavour and the rule each expects.
    ///
    /// The two names are chosen so that a *byte* count is the only rule that
    /// fits Darwin's answer: "e" is 1 byte and 1 char, and "\u4e2d\u4e2d" is 6
    /// bytes and 2 chars. One name beyond ASCII, because the kernel refuses a
    /// Darwin directory seeded with two it cannot tell apart.
    let private enumerateWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                name "d", SeedEntry.directory (Map.ofList [ name "e", file "one" ; name "\u4e2d\u4e2d", file "three" ])
            ]

    /// Every directory stream the enumeration guests opened has been closed, and
    /// so has every descriptor and native block behind it.
    ///
    /// Not a fact any guest can read: a process cannot watch its own kernel
    /// tables. Without this, a `CloseDir` that forgot to release the descriptor,
    /// the name buffer or the stream entry would pass every other assertion in
    /// this slice — and the leak would only show up much later, as a native-heap
    /// block nothing frees.
    let private assertEnumerationClosedEverything (state : IlMachineState) : unit =
        let kernel = state.Kernel

        kernel.DirectoryStreamFds |> shouldEqual Map.empty

        // The three inherited standard streams and nothing else.
        FileDescriptorRegistry.fds (UnixSystem.fileDescriptors kernel.ProcessId kernel.System)
        |> Map.count
        |> shouldEqual 3

        // Bounded rather than exact: CoreLib's own startup holds a handful of
        // native blocks (four, as this suite stands) and this assertion is not
        // about them. The guest opened and closed fifty streams, so a `CloseDir`
        // that failed to free its name buffer would leave at least fifty.
        NativeMemoryPool.liveBlockCount kernel.NativeMemoryPool
        |> shouldBeSmallerThan 20

        VirtualFileSystem.checkInvariants Set.empty (UnixSystem.fileSystem kernel.System)
        |> shouldEqual []

        EmulatedKernel.checkInvariants kernel |> shouldEqual []

    let registrations () : ImpureRegistration list =
        [
            // `DirectoryEntry.NameLength`: -1 under the Linux flavour,
            // paired with the Darwin case below. Neither alone can catch a
            // handler that hardcodes one platform's answer, and no
            // differential test can reach this at all -- the real runtime
            // answers for the machine it is on, not for the flavour this
            // kernel claims.
            ImpureRegistration.runs
                { ImpureCase.make "EnumerateWiringLinuxSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            FileSystem = enumerateWiringSeed
                        }
                    AssertTerminalState = Some assertEnumerationClosedEverything
                }
            // The same field under the Darwin flavour, where it is the
            // name's length in bytes.
            ImpureRegistration.runs
                { ImpureCase.make "EnumerateWiringDarwinSeeded.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            UserId = Some 1000u
                            FileSystem = enumerateWiringSeed
                            UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        }
                    AssertTerminalState = Some assertEnumerationClosedEverything
                }
        ]
