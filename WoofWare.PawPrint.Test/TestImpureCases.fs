namespace WoofWare.Pawprint.Test

open System
open System.Collections.Immutable
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PawPrint.Test.ImpureGuests
open WoofWare.PosixKernel

[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
// Runs guests under the interpreter, which is where essentially all of the suite's
// time goes; `Explicit` keeps it out of a bare `dotnet test` so local iteration is
// quick. CI selects it by category and so runs it, on a runner of its own. See AGENTS.md.
[<Category("GuestImpure")>]
[<Explicit>]
module TestImpureCases =
    let assy = typeof<RunResult>.Assembly

    /// Build one registration of `MacOsProductVersionConfigured.cs` on
    /// `macOsArm64`, with `KernelConfig.MacOsProductVersion` set to `version`
    /// (or left at the kernel's default for `None`), expecting
    /// `Environment.OSVersion.VersionString` to be `expected`. That pins the
    /// chain from the knob through the kernel and `libobjc`'s entry points to
    /// what CoreLib's `GetOperatingSystemVersion` makes of the version.
    let private macOsProductVersionCase
        (version : (uint32 * uint32 * uint32) option)
        (expected : string)
        : EndToEndTestCase
        =
        {
            FileName = "MacOsProductVersionConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    MacOsProductVersion =
                        version
                        |> Option.map (fun (major, minor, patch) ->
                            {
                                MajorVersion = major
                                MinorVersion = minor
                                PatchVersion = patch
                            }
                        )
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes (expected + "\n"))
                )
        }

    /// The two size claims `CurrentDirectoryConfigured.cs`'s long cases rest on. Asserted rather than
    /// trusted: if a future edit to either literal quietly drops one of them
    /// under the 256-byte stackalloc, the corresponding case stops exercising
    /// the grow-and-retry branch and would still pass, silently.
    [<Test>]
    let ``The long current-directory cases really do overflow CoreLib's stackalloc`` () : unit =
        // `Interop.Sys.GetCwd()` stackallocs exactly this much before retrying.
        let stackallocBytes = 256

        Text.Encoding.UTF8.GetByteCount CurrentDirectoryConfigured.longCurrentDirectory
        |> shouldBeGreaterThan stackallocBytes

        Text.Encoding.UTF8.GetByteCount CurrentDirectoryConfigured.multiByteCurrentDirectory
        |> shouldBeGreaterThan stackallocBytes

        // ...and the multi-byte one must be *under* the limit by character
        // count, or it is not testing anything the ASCII case doesn't.
        CurrentDirectoryConfigured.multiByteCurrentDirectory.Length
        |> shouldBeSmallerThan stackallocBytes

    /// What `CopyFileOntoLinkSeeded.cs` copies onto: a link to a file.
    let private copyFileOntoLinkSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let bytes (contents : string) =
            Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

        Map.ofList
            [
                name "f", SeedEntry.file (bytes "hello")
                name "t", SeedEntry.file (bytes "target")
                name "lt", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "t", None)
            ]

    /// `FileSystemWatcherLinux.cs` over an empty directory `w`, which exits 0 having seen the
    /// watcher raise one event of each kind, and the watcher's thread close its inotify descriptor
    /// once it was disposed. Linux only: the guest names Linux's watcher, so it must run on the
    /// Linux CoreLib in `linuxFramework`, which the case checks it did; and only a Linux host's
    /// real runtime is an oracle for it, since a macOS one watches with FSEvents. Its names are
    /// relative. On a busy machine the real runtime's watcher can raise the rename as Deleted and
    /// Created rather than Renamed (the guest's header says why), and the guest accepts either; the
    /// output checked here is PawPrint's, which must be Renamed.
    let private fileSystemWatcherLinuxCase (linuxFramework : string) : EndToEndTestCase =
        {
            FileName = "FileSystemWatcherLinux.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.linuxX64
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "w", SeedEntry.directory Map.empty
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    LinuxCoreLibFlavour.loadedCorelibPath state
                    |> shouldEqual (LinuxCoreLibFlavour.corelibPath linuxFramework)

                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> Text.Encoding.UTF8.GetString
                    |> shouldEqual "Created a\nChanged a\nRenamed a b\nDeleted b\n"
                )
        }

    /// Every case of this fixture, from the F# files beside their guests in `sourcesImpure`.
    let registrations : ImpureRegistration list =
        ImpureGuestDiscovery.registrationsIn (assy.GetTypes ())

    /// Which cases run on `runtime`, and which are parked there.
    let onRuntime (runtime : EmulatedRuntime) : ImpureCasesOnRuntime =
        ImpureRegistration.onRuntime runtime registrations

    /// The cases that run on the runtime under test.
    let cases () : EndToEndTestCase list =
        (onRuntime (FrameworkUnderTest.runtime ())).Run

    /// The cases parked on the runtime under test.
    let unimplemented () : EndToEndTestCase list =
        (onRuntime (FrameworkUnderTest.runtime ())).Parked |> List.map fst

    [<Test>]
    let ``a Darwin guest whose File.Copy reaches fcopyfile stops, naming it`` () : unit =
        // An overwrite onto a link reaches SystemNative_CopyFile whichever
        // CoreLib runs it (see the guest), and on a Darwin kernel that shim is
        // fcopyfile(COPYFILE_ALL), which PawPrint refuses rather than copy
        // without the metadata it carries.
        let source = Assembly.getEmbeddedResourceAsString "CopyFileOntoLinkSeeded.cs" assy
        let image = Roslyn.compile [ source ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "CopyFileOntoLinkSeeded.cs" ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf SimulatedUnixPlatform.macOsArm64)
                GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        let exn =
            Assert.Catch (fun () ->
                BoundedRun.run
                    loggerFactory
                    "CopyFileOntoLinkSeeded.cs"
                    (Some "CopyFileOntoLinkSeeded.cs")
                    peImage
                    { HostConfig.Default dotnetRuntimes with
                        Guest =
                            { GuestConfig.Default dotnetRuntimes with
                                Kernel =
                                    { KernelConfig.Default with
                                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                                        FileSystem = copyFileOntoLinkSeed
                                    }
                            }
                    }
                |> ExpectRun.ended
                |> ignore<RunOutcome>
            )

        exn.Message |> shouldContainText "SystemNative_CopyFile"
        exn.Message |> shouldContainText "fcopyfile"

    /// `MacOsProductVersionConfigured.cs`'s registrations: the kernel's default; a configured
    /// release with every component distinct, so that a handler answering a constant, or swapping
    /// fields, fails; and a major version of 16, which the IL of CoreLib's
    /// `Interop.libobjc.GetOperatingSystemVersion` reports as 26.
    let macOsProductVersionCases () : EndToEndTestCase list =
        [
            macOsProductVersionCase None "Unix 27.0.0"
            macOsProductVersionCase (Some (27u, 2u, 1u)) "Unix 27.2.1"
            macOsProductVersionCase (Some (16u, 7u, 3u)) "Unix 26.7.3"
        ]

    [<TestCaseSource(nameof macOsProductVersionCases)>]
    let ``Environment.OSVersion on macOS is the kernel's macOS product version`` (case : EndToEndTestCase) : unit =
        // Only an arm64 Darwin CoreLib makes exactly these libobjc calls: Linux's
        // reads the kernel release, and x64's returns the struct through
        // objc_msgSend_stret. Outside the Nix devshell the framework is the
        // host's, which may be either.
        FrameworkUnderTest.requireFrameworkPackDirectory SimulatedUnixFlavour.Darwin
        |> ignore<string>

        ImpureCase.run case

    /// Runs `LibobjcCalledDirectly.cs` on `platform` with `argv`, which calls libobjc's entry
    /// points itself, and returns the exception the run stopped with.
    let private runLibobjcCalledDirectly (platform : SimulatedUnixPlatform) (argv : string list) : exn =
        let source = Assembly.getEmbeddedResourceAsString "LibobjcCalledDirectly.cs" assy
        let image = Roslyn.compile [ source ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "LibobjcCalledDirectly.cs" ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage = new MemoryStream (image)

        Assert.Catch (fun () ->
            BoundedRun.run
                loggerFactory
                "LibobjcCalledDirectly.cs"
                (Some "LibobjcCalledDirectly.cs")
                peImage
                { HostConfig.Default dotnetRuntimes with
                    Guest =
                        { GuestConfig.Default dotnetRuntimes with
                            Argv = argv
                            Kernel =
                                { KernelConfig.Default with
                                    UnixPlatform = platform
                                }
                        }
                }
            |> ExpectRun.ended
            |> ignore<RunOutcome>
        )

    [<Test>]
    let ``a guest calling libobjc on a Linux kernel stops at its first call`` () : unit =
        // libobjc.dylib exists only on Apple platforms, so no handle may come
        // back from it on Linux, where the real load fails.
        let exn = runLibobjcCalledDirectly SimulatedUnixPlatform.linuxX64 []
        exn.Message |> shouldContainText "objc_getClass"
        exn.Message |> shouldContainText "no Objective-C runtime"

    [<Test>]
    let ``a guest declaring NSOperatingSystemVersion with long fields stops at objc_msgSend`` () : unit =
        // The layout matches, but PawPrint builds the version in nint fields,
        // which the guest would then read as longs.
        let exn = runLibobjcCalledDirectly SimulatedUnixPlatform.macOsArm64 []
        exn.Message |> shouldContainText "objc_msgSend(operatingSystemVersion)"
        exn.Message |> shouldContainText "three nint fields"

    [<Test>]
    let ``a guest whose NSOperatingSystemVersion real .NET cannot marshal stops at objc_msgSend``
        ([<Values("auto", "marshal-as")>] declaration : string)
        : unit
        =
        // Three nint fields at the right offsets, but with LayoutKind.Auto
        // (real .NET: MarshalDirectiveException) or a field marshalled as I4
        // (real .NET: TypeLoadException).
        let exn = runLibobjcCalledDirectly SimulatedUnixPlatform.macOsArm64 [ declaration ]

        exn.Message |> shouldContainText "objc_msgSend(operatingSystemVersion)"
        exn.Message |> shouldContainText "blittable"

    [<Test>]
    let ``a guest declaring objc_getClass so that real .NET would marshal its result stops before the handler``
        ([<Values("return-marshal-as", "no-preserve-sig")>] declaration : string)
        : unit
        =
        let exn = runLibobjcCalledDirectly SimulatedUnixPlatform.macOsArm64 [ declaration ]
        exn.Message |> shouldContainText "refusing the declaration"
        exn.Message |> shouldContainText "objc_getClass"

    [<Test>]
    let ``System.Native's copy from /dev/urandom, which never ends, stops the run`` () : unit =
        // The shim's read/write loop copies until a read answers 0, which
        // /dev/urandom never does: a real process spins there for ever, and
        // PawPrint, which would spin inside one native call, refuses. The copy
        // from /dev/null before it ends at once.
        let source = Assembly.getEmbeddedResourceAsString "CopyFileFromUrandomLinux.cs" assy
        let image = Roslyn.compile [ source ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "CopyFileFromUrandomLinux.cs" ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf KernelConfig.Default.UnixPlatform)
                GuestApplication.InMemory

        let run (argv : string list) =
            use peImage = new MemoryStream (image)

            BoundedRun.run
                loggerFactory
                "CopyFileFromUrandomLinux.cs"
                (Some "CopyFileFromUrandomLinux.cs")
                peImage
                { HostConfig.Default dotnetRuntimes with
                    Guest =
                        { GuestConfig.Default dotnetRuntimes with
                            Argv = argv
                        }
                }
            |> ExpectRun.ended

        // The copies that end, including the one whose first write fails.
        match run [] with
        | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
        | other -> failwith $"expected a normal exit, got %O{other}"

        let exn = Assert.Catch (fun () -> run [ "endless" ] |> ignore<RunOutcome>)

        exn.Message |> shouldContainText "SystemNative_CopyFile"
        exn.Message |> shouldContainText "never reaches end-of-file"

    [<Test>]
    let ``a Linux kernel older than 5.3 sends System.Native's copy to sendfile, which stops the run`` () : unit =
        // `SupportsCopyFileRange` reads the release's major and minor numbers
        // and uses copy_file_range only from 5.3; below that the shim copies
        // with sendfile, which the kernel does not model. Releases either side
        // of the boundary, and ones whose minor number `%u.%u` cannot read.
        let source = Assembly.getEmbeddedResourceAsString "CopyFileOntoLinkSeeded.cs" assy
        let image = Roslyn.compile [ source ]

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf SimulatedUnixPlatform.linuxX64)
                GuestApplication.InMemory

        let run (release : string) =
            let _messages, loggerFactory =
                LoggerFactory.makeTestWithProperties [ "source_file", "CopyFileOntoLinkSeeded.cs" ]

            use _loggerFactoryResource = loggerFactory
            use peImage = new MemoryStream (image)

            let platform =
                SimulatedUnixPlatform.createOrFail
                    "test"
                    (SimulatedUnixPlatform.kernel SimulatedUnixPlatform.linuxX64)
                    SimulatedUnixArchitecture.X64
                    SimulatedPageSize.FourKiB
                    release

            BoundedRun.run
                loggerFactory
                "CopyFileOntoLinkSeeded.cs"
                (Some "CopyFileOntoLinkSeeded.cs")
                peImage
                { HostConfig.Default dotnetRuntimes with
                    Guest =
                        { GuestConfig.Default dotnetRuntimes with
                            Kernel =
                                { KernelConfig.Default with
                                    UnixPlatform = platform
                                    FileSystem = copyFileOntoLinkSeed
                                }
                        }
                }
            |> ExpectRun.ended

        // `%u` is strtoul's: it skips whitespace and takes a sign, a minus
        // wraps and an overflow saturates (and is then not negated), so "-1.0" reads as a major of
        // 2^32 - 1. The '.' between the two is a literal, which a space before
        // it does not match. Each row is glibc's own answer
        // (docs/plans/2026-08-23-posix-kernel-extraction/release-sscanf.c).
        for release in
            [
                "5.3.0"
                "5.3"
                "6.0"
                "10.1-rc1"
                "5.+3"
                "5. 3"
                " 5.3"
                "-1.0"
                "5.-3"
                "99999999999999999999.1"
                "5.-18446744073709551616"
                "5.-4294967293"
            ] do
            match run release with
            | RunOutcome.NormalExit (state, _, _) -> state.LatchedExitCode |> shouldEqual 0
            | other -> failwith $"%s{release}: expected a normal exit, got %O{other}"

        for release in [ "5.2.99" ; "5" ; "4.19.0" ; "x5.3" ; "5 .3" ; "5.-18446744073709551615" ] do
            let exn = Assert.Catch (fun () -> run release |> ignore<RunOutcome>)
            exn.Message |> shouldContainText "sendfile"

    [<Test>]
    let ``the Linux File.Copy wiring guest answers the same on the pinned linux-x64 CoreLib`` () : unit =
        // On a macOS host the registered case runs a Darwin CoreLib, whose
        // File.Copy first asks clonefile and is told ENOTSUP; this runs the
        // CoreLib CI and production run, which goes straight to
        // SystemNative_CopyFile.
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let source =
            Assembly.getEmbeddedResourceAsString "CopyFileWiringLinuxSeeded.cs" assy

        let image = Roslyn.compile [ source ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", "CopyFileWiringLinuxSeeded.cs" ]

        use _loggerFactoryResource = loggerFactory
        let dotnetRuntimes = LinuxCoreLibFlavour.runtimeDirsPreferringLinux frameworkDir
        use peImage = new MemoryStream (image)

        let terminalState =
            match
                BoundedRun.run
                    loggerFactory
                    "CopyFileWiringLinuxSeeded.cs"
                    (Some "CopyFileWiringLinuxSeeded.cs")
                    peImage
                    { HostConfig.Default dotnetRuntimes with
                        Guest =
                            { GuestConfig.Default dotnetRuntimes with
                                Kernel =
                                    { KernelConfig.Default with
                                        Umask = PermissionBits.parseOrFail "test" 0o077
                                        UserId = Some 1000u
                                        FileSystem = CopyFileWiringSeeded.copyFileWiringLinuxSeed
                                    }
                            }
                    }
                |> ExpectRun.ended
            with
            | RunOutcome.NormalExit (state, _, _) -> state
            | other -> failwith $"expected a normal exit, got %O{other}"

        terminalState.LatchedExitCode |> shouldEqual 0

        LinuxCoreLibFlavour.loadedCorelibPath terminalState
        |> shouldEqual (LinuxCoreLibFlavour.corelibPath frameworkDir)

    [<Test>]
    let ``FileSystemWatcher on the pinned linux-x64 CoreLib raises an event for each change, and ends`` () : unit =
        // On a macOS host the framework under test is a Darwin CoreLib, whose
        // FileSystemWatcher is FSEvents; production and CI run the Linux one, over inotify.
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        ImpureCase.runOn
            (LinuxCoreLibFlavour.runtimeDirsPreferringLinux frameworkDir)
            (fileSystemWatcherLinuxCase frameworkDir)

    [<TestCaseSource(nameof unimplemented)>]
    [<Explicit>]
    let ``Can evaluate C# files, unimplemented`` (case : EndToEndTestCase) = ImpureCase.run case

    [<TestCaseSource(nameof cases)>]
    let ``Can evaluate C# files`` (case : EndToEndTestCase) = ImpureCase.run case
