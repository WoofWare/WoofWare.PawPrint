namespace WoofWare.Pawprint.Test

open System
open System.Collections.Immutable
open System.IO
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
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

    /// Build one registration of `EffectiveUserIdConfigured.cs`. The guest
    /// echoes the effective uid it observed to stdout as four little-endian
    /// bytes, so the assertion is that those bytes are the identity we
    /// configured — which lets one source file pin `SystemNative_GetEUid` at
    /// several distinct identities.
    ///
    /// Through stdout rather than through the exit code, because an exit code
    /// is eight bits and a uid is a `uint32`. Every identity below 2^16 leaves
    /// a truncating handler indistinguishable from a correct one, and every
    /// identity below 2^31 leaves a sign-confusing one indistinguishable too —
    /// so the registrations include `nobody`, which is neither.
    ///
    /// `gid` is always different from `uid`, so a handler reading `GroupId`
    /// fails; the registrations below also swap the pair, so it fails in both
    /// directions. None of them is `UnixSystem.defaultUserId`, so a handler
    /// answering with a constant fails too.
    let private effectiveUserIdCase (uid : uint32) (gid : uint32) : EndToEndTestCase =
        {
            FileName = "EffectiveUserIdConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UserId = Some uid
                    GroupId = Some gid
                    // One file that states no owner, for the guest's
                    // `st_uid == GetEUid()` check.
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "f",
                                SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    // Spelled out rather than taken from `BitConverter`, which
                    // would make this expectation and the guest's own
                    // byte-shifting agree only because the host is
                    // little-endian.
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual
                        [|
                            byte (uid &&& 0xFFu)
                            byte ((uid >>> 8) &&& 0xFFu)
                            byte ((uid >>> 16) &&& 0xFFu)
                            byte ((uid >>> 24) &&& 0xFFu)
                        |]
                )
        }

    /// The seed `ForeignOwnedSeed.cs` reads: a root-owned `etc/` holding a
    /// root-owned `passwd`, and three files of root's in the process's
    /// effective group (1500), one of its supplementary groups (3000), and a
    /// group it is not in (5000). Every mode is one of the probe-measured shapes
    /// the permission rules already answer; what is new is only who owns them.
    let private foreignOwnedSeed : Map<DirectoryEntryName, SeedEntry> =
        let owner (user : uint32) (group : uint32) : InodeOwner option =
            Some
                {
                    User = UserId.parseOrFail "test seed" user
                    Group = GroupId.parseOrFail "test seed" group
                }

        let bytes (text : string) : ImmutableArray<byte> =
            Text.Encoding.UTF8.GetBytes text |> ImmutableArray.CreateRange

        let entry (name : string) (mode : int) (group : uint32) (contents : string) : DirectoryEntryName * SeedEntry =
            DirectoryEntryName.parseOrFail "test seed" name,
            SeedEntry.File (bytes contents, PermissionBits.parseOrFail "test seed" mode, owner 0u group)

        Map.ofList
            [
                DirectoryEntryName.parseOrFail "test seed" "etc",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            entry "passwd" 0o644 0u "root:x:0:0::/root:/bin/sh\n"
                            entry "egid-group" 0o464 1500u "g"
                            entry "extra-group" 0o464 3000u "g"
                            entry "other-group" 0o464 5000u "g"
                        ],
                    PermissionBits.parseOrFail "test seed" 0o755,
                    owner 0u 0u
                )
            ]

    /// The configuration `ForeignOwnedSeed.cs` runs under on `platform`: uid
    /// 1000 in group 1500 (distinct, so that an effective group read from the
    /// user ID shows), with supplementary groups given out of order, and the
    /// root directory root's.
    let private foreignOwnedConfig (platform : SimulatedUnixPlatform) : KernelConfig =
        { KernelConfig.Default with
            UnixPlatform = platform
            UserId = Some 1000u
            GroupId = Some 1500u
            SupplementaryGroups = [ 4000u ; 3000u ; 2000u ]
            FileSystem = foreignOwnedSeed
            FileSystemRootOwner =
                Some
                    {
                        User = UserId.root
                        Group = GroupId.parseOrFail "test seed" 0u
                    }
        }

    /// The registration of `ForeignOwnedSeed.cs` on `platform`, whose guest
    /// echoes the effective group 1500 and `groups`, the list `getgroups(2)`
    /// reports.
    let private foreignOwnedCase (platform : SimulatedUnixPlatform) (groups : uint32 list) : EndToEndTestCase =
        {
            FileName = "ForeignOwnedSeed.cs"
            ExpectedReturnCode = 0
            KernelConfig = foreignOwnedConfig platform
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (
                        Array.ofList (1500u :: uint32 groups.Length :: groups)
                        |> Array.collect (fun value ->
                            [|
                                byte (value &&& 0xFFu)
                                byte ((value >>> 8) &&& 0xFFu)
                                byte ((value >>> 16) &&& 0xFFu)
                                byte ((value >>> 24) &&& 0xFFu)
                            |]
                        )
                    )
                )
        }

    /// The seed `ProtectedFilesSeeded.cs` reads: root's `/etc/passwd`, and a
    /// root-owned sticky world-writable `/tmp` holding a regular file and a
    /// symbolic link to `/etc/passwd`, both of user 2000's.
    let private protectedFilesSeed : Map<DirectoryEntryName, SeedEntry> =
        let owner (user : uint32) : InodeOwner option =
            Some
                {
                    User = UserId.parseOrFail "test seed" user
                    Group = GroupId.parseOrFail "test seed" user
                }

        let bits (mode : int) : PermissionBits =
            PermissionBits.parseOrFail "test seed" mode

        let named (name : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" name

        Map.ofList
            [
                named "etc",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            named "passwd",
                            SeedEntry.File (
                                ImmutableArray.CreateRange "root:x:0:0::/root:/bin/sh\n"B,
                                bits 0o644,
                                owner 0u
                            )
                        ],
                    bits 0o755,
                    owner 0u
                )
                named "tmp",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            named "theirs", SeedEntry.File (ImmutableArray.CreateRange "t"B, bits 0o666, owner 2000u)
                            named "link",
                            SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "/etc/passwd", owner 2000u)
                        ],
                    bits 0o1777,
                    owner 0u
                )
            ]

    /// Build one registration of `ProtectedFilesSeeded.cs` on `platform` under
    /// the sysctls `protection`, as uid 1000 on a root-owned `/`, whose guest
    /// reports how each of its five opens ended: `None` for success, or the
    /// error.
    let private protectedFilesCase
        (platform : SimulatedUnixPlatform)
        (protection : ProtectedFiles)
        (expected : UnixError option list)
        : EndToEndTestCase
        =
        {
            FileName = "ProtectedFilesSeeded.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    UserId = Some 1000u
                    GroupId = Some 1000u
                    FileSystem = protectedFilesSeed
                    FileSystemRootOwner =
                        Some
                            {
                                User = UserId.root
                                Group = GroupId.parseOrFail "test seed" 0u
                            }
                    ProtectedFiles = protection
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (
                        expected
                        |> List.toArray
                        |> Array.collect (fun error ->
                            let value =
                                match error with
                                | None -> 0u
                                | Some error -> uint32 (UnixErrorPal.toPal error)

                            [|
                                byte (value &&& 0xFFu)
                                byte ((value >>> 8) &&& 0xFFu)
                                byte ((value >>> 16) &&& 0xFFu)
                                byte ((value >>> 24) &&& 0xFFu)
                            |]
                        )
                    )
                )
        }

    /// Build one registration of `ProcessIdConfigured.cs`, whose guest echoes the
    /// process ID it observed to stdout as four little-endian bytes. `None` runs
    /// it under `KernelConfig.Default`, pinning `UnixSystem.defaultProcessId` as
    /// part of the replay contract.
    let private processIdCase (pid : int32 option) : EndToEndTestCase =
        let expected =
            pid |> Option.defaultValue (ProcessId.toInt32 UnixSystem.defaultProcessId)

        {
            FileName = "ProcessIdConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                match pid with
                | None -> KernelConfig.Default
                | Some pid ->
                    { KernelConfig.Default with
                        ProcessId = ProcessId.parseOrFail "test" pid
                    }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual
                        [|
                            byte (expected &&& 0xFF)
                            byte ((expected >>> 8) &&& 0xFF)
                            byte ((expected >>> 16) &&& 0xFF)
                            byte ((expected >>> 24) &&& 0xFF)
                        |]
                )
        }

    /// A seed holding exactly the chain of directories `path` names, so that a
    /// process really can be started there. The kernel resolves its current
    /// directory when it is built, so a case configuring one must seed it —
    /// no process is ever started in a directory that does not exist.
    let private directoryChain (path : string) : Map<DirectoryEntryName, SeedEntry> =
        path.Split '/'
        |> Array.filter (fun segment -> segment <> "")
        |> Array.rev
        |> Array.fold
            (fun contents segment ->
                Map.ofList
                    [
                        DirectoryEntryName.parseOrFail "test current directory" segment, SeedEntry.directory contents
                    ]
            )
            FileSystemSeed.empty

    /// Build one registration of `CurrentDirectoryConfigured.cs`. The guest
    /// echoes the directory it observed to stdout, so the assertion is
    /// that the bytes it printed are the UTF-8 of the path we configured —
    /// which pins the whole chain (`KernelConfig.CurrentDirectory` ->
    /// `EmulatedKernel.withFileSystemAndCurrentDirectory` -> `SystemNative_GetCwd` -> CoreLib's
    /// buffer dance -> `Marshal.PtrToStringUTF8`) to an exact value, not a shape.
    let private currentDirectoryCase (dir : string) : EndToEndTestCase =
        {
            FileName = "CurrentDirectoryConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    CurrentDirectory = AbsoluteUnixPath.parseOrFail "test current directory" dir
                    FileSystem = directoryChain dir
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes dir)
                )
        }

    /// Build one registration of `ProcessPathConfigured.cs`. The guest echoes
    /// the executable path it observed to stdout, so the assertion is that the
    /// bytes it printed are the UTF-8 of the path we configured — which pins the
    /// whole chain (`KernelConfig.ProcessPath` -> `withProcessPath` ->
    /// `SystemNative_GetProcessPath` -> CoreLib's `Utf8StringMarshaller` ->
    /// `Environment.ProcessPath`) to an exact value rather than a shape.
    ///
    /// Registered under more than one path below, so that a handler answering a
    /// constant instead of reading `Kernel.ProcessPath` cannot satisfy them all.
    let private processPathCase (path : string) : EndToEndTestCase =
        {
            FileName = "ProcessPathConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    ProcessPath = Some (AbsoluteUnixPath.parseOrFail "test process path" path)
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes path)
                )
        }

    /// Build one registration of `HostNameConfigured.cs` on `platform`, with
    /// `KernelConfig.HostName` set to `name` (or left at the kernel's default for
    /// `None`). The guest prints `Dns.GetHostName()` and `Environment.MachineName`
    /// a line each, so the assertion pins the whole chain
    /// (`KernelConfig.HostName` -> `UnixBootImage.withHostName` ->
    /// `SystemNative_GetHostName` -> CoreLib's 256-byte `stackalloc` -> both
    /// properties) to exact bytes.
    let private hostNameCase (platform : SimulatedUnixPlatform) (name : string option) : EndToEndTestCase =
        let expected = defaultArg name "localhost"
        let machine = expected.Split('.').[0]

        {
            FileName = "HostNameConfigured.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    HostName =
                        name
                        |> Option.map (fun name ->
                            match UnixByteString.ofString name with
                            | Ok name -> name
                            | Error defect -> failwith $"test bug: %O{defect}"
                        )
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.UTF8.GetBytes (expected + "\n" + machine + "\n"))
                )
        }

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

    /// A directory whose UTF-8 encoding exceeds the 256 bytes CoreLib's
    /// `Interop.Sys.GetCwd()` stackallocs, so that the first `SystemNative_GetCwd`
    /// must fail with ERANGE and the guest must take its ArrayPool
    /// grow-and-retry branch. Several segments rather than one long name, so
    /// that the separators have to survive the retry too.
    let private longCurrentDirectory : string =
        List.replicate 20 "0123456789abcdef"
        |> List.fold (fun acc seg -> acc + "/" + seg) ""

    /// A directory of only 121 UTF-16 characters but 264 UTF-8 bytes: under the
    /// 256-byte stackalloc if you measure it in `string` length, over it if you
    /// measure the bytes the kernel actually writes. ERANGE is a *byte* rule,
    /// so this must still take the grow-and-retry branch; an implementation
    /// that compared `bufferSize` against the character count would silently
    /// overrun here rather than retry. ``The long current-directory cases
    /// really do overflow CoreLib's stackalloc`` below asserts those two
    /// counts.
    let private multiByteCurrentDirectory : string =
        // Per segment (including its leading separator): é×5 at 2 UTF-8 bytes,
        // 中×3 at 3, 🐶×1 at 4 (and a surrogate pair, so 2 UTF-16 chars) = 24
        // bytes and 11 chars. A mix, so the test cannot accidentally pass under
        // a wrong-but-constant bytes-per-character assumption.
        List.replicate 11 "é中éé中🐶ééé中" |> List.fold (fun acc seg -> acc + "/" + seg) ""

    /// The two size claims the cases above rest on. Asserted rather than
    /// trusted: if a future edit to either literal quietly drops one of them
    /// under the 256-byte stackalloc, the corresponding case stops exercising
    /// the grow-and-retry branch and would still pass, silently.
    [<Test>]
    let ``The long current-directory cases really do overflow CoreLib's stackalloc`` () : unit =
        // `Interop.Sys.GetCwd()` stackallocs exactly this much before retrying.
        let stackallocBytes = 256

        Text.Encoding.UTF8.GetByteCount longCurrentDirectory
        |> shouldBeGreaterThan stackallocBytes

        Text.Encoding.UTF8.GetByteCount multiByteCurrentDirectory
        |> shouldBeGreaterThan stackallocBytes

        // ...and the multi-byte one must be *under* the limit by character
        // count, or it is not testing anything the ASCII case doesn't.
        multiByteCurrentDirectory.Length |> shouldBeSmallerThan stackallocBytes

    /// A dynamic assembly's scope, which the guest named `name`.
    let private dynamicScopeNamed (state : IlMachineState) (name : string) : EmitScope =
        state.TypeSystem._LoadedAssemblies.TryDynamicScope
            $"%s{name}, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
        |> Option.defaultWith (fun () -> failwith $"the guest's dynamic assembly %s{name} is not loaded")

    /// `TypeBuilderDefineParameterWide.cs` has defined four parameters of `Wide`, at positions 65537, 65536, 256
    /// and 65535. This checks the Sequence column, which holds each position's low sixteen bits.
    let private assertWideParamRows (state : IlMachineState) : unit =
        EmitScope.parameters (dynamicScopeNamed state "Edge")
        |> Seq.map (fun row -> int row.Sequence)
        |> List.ofSeq
        |> shouldEqual [ 1 ; 0 ; 256 ; 65535 ]

    /// <summary>
    /// <c>TypeBuilderSetConstant.cs</c> has set constants in its modules <c>Values</c> and <c>Second</c>. This checks
    /// every Constant row of each, in the scope's order (the order of each owner's first constant), by its owner's
    /// token, its element type and its blob, and each owner's flags: the <c>CLASS</c> blob's four zero bytes and the
    /// blobs an empty string leaves in a row are checked nowhere else in a guest.
    /// </summary>
    let private assertSetConstantRows (state : IlMachineState) : unit =
        let hex (text : string) : byte list =
            text.Split (' ', StringSplitOptions.RemoveEmptyEntries)
            |> Seq.map (fun b -> Convert.ToByte (b, 16))
            |> List.ofSeq

        let rows (scope : EmitScope) =
            EmitScope.constants scope
            |> Seq.map (fun row -> row.Parent.Token, int row.Type, List.ofSeq (EmitScope.blobAt row.Value scope))
            |> List.ofSeq

        let flagsOf (scope : EmitScope) (token : int) : int =
            let rid = token &&& 0x00FFFFFF

            match token >>> 24 with
            | 0x04 -> int (EmitScope.fields scope).[rid - 1].Flags
            | 0x08 -> int (EmitScope.parameters scope).[rid - 1].Flags
            | 0x17 -> int (EmitScope.properties scope).[rid - 1].Flags
            | _ -> failwith $"0x%08x{token} owns no constant"

        // `Values`: case i's parameter (Param 2i+1), return parameter (Param 2i+2), static literal field (Field 2i+1),
        // instance field (Field 2i+2) and property (Property i+1), each given the case's value, in that order, as
        // measured on real .NET 10 and 11 (`setconstant/probe`, scenario `values`).
        let valueCases : (int * string) list =
            [
                0x02, "01"
                0x03, "78 00"
                0x04, "FB"
                0x05, "C8"
                0x06, "D4 FE"
                0x07, "60 EA"
                0x08, "05 00 00 00"
                0x09, "FE FF FF FF"
                0x0A, "EF CD AB 89 67 45 23 01"
                0x0B, "FF FF FF FF FF FF FF FF"
                0x0C, "00 00 C0 3F"
                0x0D, "00 00 00 00 00 00 00 80"
                0x0E, "61 00 62 00 63 00"
                0x12, "00 00 00 00"
                // "a\0b", cut at its NUL by the QCall.
                0x0E, "61 00"
                0x0E, ""
                0x0E, "00 D8 78 00"
                0x0D, "01 00 00 00 00 00 F4 7F"
                0x03, "FF FF"
                0x0C, "01 00 C0 7F"
            ]

        let values = dynamicScopeNamed state "Values"

        let valueOwners (i : int) : (int * int) list =
            [
                0x08000000 ||| (2 * i + 1), 0x1000
                0x08000000 ||| (2 * i + 2), 0x1000
                0x04000000 ||| (2 * i + 1), 0x8056
                0x04000000 ||| (2 * i + 2), 0x8006
                0x17000000 ||| (i + 1), 0x1000
            ]

        rows values
        |> shouldEqual
            [
                for i, (code, blob) in List.indexed valueCases do
                    for token, _ in valueOwners i do
                        yield token, code, hex blob
            ]

        for i in 0 .. valueCases.Length - 1 do
            for token, flags in valueOwners i do
                flagsOf values token |> shouldEqual flags

        // `Second`: sequence k's parameter (Param k+1), static literal field (Field k+1) and property (Property k+1),
        // each given the sequence's two values in turn; then `Alternate`'s `b` (Param 17) and `a` (Param 16). The row
        // keeps the second value's element type, and its blob unless that is empty (`setconstant/probe`, scenario
        // `second`, and `setconstant-decide/probe2`, scenario `odd`).
        let sequences : (int * string) list =
            [
                0x08, "07 00 00 00"
                0x0E, "78 00"
                0x0E, "61 00 62 00 63 00"
                0x0E, "05 00 00 00"
                0x08, "05 00 00 00"
                0x12, "00 00 00 00"
                0x0E, "61 00 62 00 63 00"
                0x05, "02"
                0x0E, "78 00 79 00"
                0x0E, "02"
                0x0E, "01"
                0x0E, "00 00 00 00"
                0x0E, "78 00"
                0x0E, "42 41"
                0x0E, "41 00 42 00 43 00 44 00"
            ]

        let second = dynamicScopeNamed state "Second"

        let sequenceOwners (k : int) : (int * int) list =
            [
                0x08000000 ||| (k + 1), 0x1000
                0x04000000 ||| (k + 1), 0x8056
                0x17000000 ||| (k + 1), 0x1000
            ]

        rows second
        |> shouldEqual
            [
                for k, (code, blob) in List.indexed sequences do
                    for token, _ in sequenceOwners k do
                        yield token, code, hex blob

                yield 0x08000011, 0x08, hex "03 00 00 00"
                yield 0x08000010, 0x08, hex "04 00 00 00"
            ]

        for k in 0 .. sequences.Length - 1 do
            for token, flags in sequenceOwners k do
                flagsOf second token |> shouldEqual flags

        flagsOf second 0x08000010 |> shouldEqual 0x1000
        flagsOf second 0x08000011 |> shouldEqual 0x1000

    /// The cases parked on every runtime, each with why it is parked, what would un-park it, and
    /// how it was verified to behave on real .NET. `onRuntime` folds these into every runtime's
    /// parks.
    let parkedEverywhere : (EndToEndTestCase * string) list =
        [
            {
                FileName = "RuntimeAsyncAsyncVersionAsTask.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """An await of an async version whose IL ends in the `AsTask` tail shape (stage 4c of `docs/plans/2026-11-11-runtime-async.md`), reached through `TarFile.CreateFromDirectoryAsync` of a directory the guest makes, which is why it is impure. It stops before any await, on both runtimes: `TarWriter.ConstructEntryForWriting` names a file entry's owner from the passwd database whatever the entry's format, and "Unimplemented native method (PInvokeImpl libSystem.Native!SystemNative_GetPwUidR)" (measured). Un-park when `SystemNative_GetPwUidR`, and the group lookup after it, are implemented. Verified to exit 0 on real .NET 10 and 11."""
            {
                FileName = "ModuleBuilderLdtokenOwnGenericMethodDefinition.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """`ldtoken` of a created type's generic method definition, emitted through the created type's `MethodInfo`, measured on .NET 10 to exit 0: the operand is a MemberRef `G` under the type's TypeDef, and the handle names `G`. The emit succeeds (stage 5r); the `ldtoken` then stops at `MethodTokenBinding`'s refusal, which a MemberRef with any parent reaches: "TODO: ldtoken of a bare MemberReference to generic method G names the typical instantiation, which needs open generic RuntimeMethodHandle support". Un-parked by an open generic `RuntimeMethodHandle` for a generic method definition."""
            {
                FileName = "TypeBuilderDefinePInvokeMethod.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """`TypeBuilder.DefinePInvokeMethod`, measured on .NET 10 to exit 0. Its first `MetadataToken` defines a P/Invoke row through `TypeBuilder_DefineMethod`, which refuses it with a TODO: `TypeBuilder_SetPInvokeData` writes the import in an ImplMap row afterwards, an emit scope has no ImplMap table yet, and `MethodInfo.read` refuses a P/Invoke row without one. Un-parked by implementing `TypeBuilder_SetPInvokeData` and reading a P/Invoke row whose import is not written yet."""
            {
                FileName = "TypeBuilderNonIlImplementationFlags.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """`MethodBuilder.SetImplementationFlags` with `Native` and then `Unmanaged` on a method with no body, measured on .NET 10 to exit 0. `TypeBuilder_SetMethodImpl` refuses each with a TODO, because `MethodInfo.read` refuses a bodiless method that is not managed IL, abstract, an InternalCall or runtime-provided. Un-parked by letting the dynamic image hold such a row until `CreateType`."""
            {
                FileName = "TypeBuilderDefineParameterStrandedRows.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """What real .NET does once a `DefineParameter` has stranded MethodDef rows (#2253): CoreCLR's `FixParamSequence` starts `ParamPtr` when a parameter slides ahead of an earlier one of its method, and leaves the `ParamList` of every later MethodDef row as `END_OF_TABLE`, after which real .NET refuses or misreports those methods' parameters. Measured on .NET 10 and 11 to exit 0, and a control inverting the third module's name exits 22 on both. It stops at the first module's `X.0`, the call that strands, at the handler's TODO (measured): "TODO: TypeBuilder_SetParamInfo: the parameter at sequence 0 of MethodDef 0x06000001 would slide ahead of an earlier one while no ParamPtr exists and MethodDef 0x06000002 to 0x06000002 have no parameters". Un-parked by a model of the stranded rows, or by an upstream fix in every supported runtime."""
            {
                FileName = "TypeBuilderDefineParameterWide.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertWideParamRows
            },
            """Positions that do not fit the Param row's two-byte Sequence column, on a method of 65537 parameters; `assertWideParamRows` reads the column. Measured on .NET 10 and 11 to exit 0, and a control expecting no row at position 256 exits 2 on both. It passes under PawPrint, terminal-state check included, but only with a larger step budget: it ran out of the harness's 20,000,000 steps in `SignatureHelper.AddOneArgTypeHelperWorker` while building the signature, and passed in 5 m 29 s with the budget raised to 4,000,000,000 (measured on the test build). Un-parked when one case can be given a larger budget, or when the interpreter builds such a signature within the default one. `TestEmitScopeParams` covers the truncation to sixteen bits in the meantime."""
            {
                FileName = "DynamicMethodEmitCallReflected.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """`ILGenerator.EmitCall` naming a reflected method, measured on .NET 10 to exit 0. The emit succeeds and stores a `VarArgMethod` whose `m_dynamicMethod` is null; the call then stops when `ResolveToken` reaches that entry: "TODO: Call names DynamicScope entry 2, a VarArgMethod whose m_dynamicMethod is null, so it wraps a reflected method; PawPrint does not yet resolve the reflected method such a wrapper names". Un-parked by resolving such a wrapper through its `m_method`."""
            {
                FileName = "TypeBuilderGenericParamStructFlag.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """A dynamic type's parameter with the `struct` flag and no GenericParamConstraint row naming `System.ValueType`, measured on .NET 10 to exit 0: `GetGenericParameterConstraints` reports only the rows. PawPrint exits 1, reporting `ValueType` as well: `GenericParameter.readAll` drops a `ValueType` row beside the flag, as Roslyn writes one, and `NativeRuntimeTypeHelpers.genericParameterConstraintTargets` appends `ValueType` for the flag whether or not the metadata had the row. Any image without the row diverges alike, a static one too. Un-parked by reporting the rows as the metadata holds them."""
            {
                FileName = "TypeBuilderEnumLiteralWithoutConstant.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """An `EnumBuilder` whose second literal `DefineLiteral("B", 2L)` is refused, which leaves the field `B` without a constant, and an `EnumBuilder` over `char` (#2281). Measured on .NET 10 and 11 to exit 0: real .NET lists `B` with the value 0 (`B,A,C`) and reads the `char` enum; a control expecting `EMis`'s values to be `A:1,C:3` exits 3 on both. PawPrint stores each constant as real .NET does, and stops at `EMis`'s first read, in `Enum_GetValuesAndNames` (measured): "Enum.GetValuesAndNames: static literal enum field B had no metadata constant"; the `char` enum after it is not reached, and `NativeEnum` refuses its underlying type (read). Un-parked by #2281: `Enum_GetValuesAndNames` reading a literal without a constant as 0, as CoreCLR's `ReflectionInvocation::GetEnumValuesAndNames` does, and a `char` underlying type."""
            {
                FileName = "TypeBuilderPseudoAttributeGenericParamRetry.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """`CreateType` retried after its bake threw for a pseudo-attribute on the type's generic parameter, measured on .NET 10 and 11 to exit 0; a control expecting the type created after the second call exits 4 on both. Real .NET defines the generic parameter again on the second call and throws again. PawPrint raises the first `ArgumentException` and then stops at the second definition of the parameter: "EmitScope.addGenericParam: parameter 0 of TypeDef (TypeDefRid 2), which has 1; CoreCLR's managed callers create an owner's parameters once each, in position order". Un-parked by modelling a retried `CreateType`'s second GenericParam row."""
            {
                FileName = "TypeBuilderValidatedPseudoAttributeUnreadable.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """Rows that the emitter keeps but `GetCustomAttributes` cannot read back (type-builder stage 5z-2), each alone on its owner, measured on .NET 10 and 11 to exit 0; a control expecting the last row read exits 8 on both. Real .NET throws `CustomAttributeFormatException` for each. PawPrint stores each row as real .NET does (`TypeBuilderValidatedPseudoAttributes.cs` checks them, and reads their data), but its attribute reader stops where CoreCLR's throws, on three paths, each measured row by row: a named-argument count with nothing after it ("CustomAttribute.CreatePropertyOrFieldData: failed to parse named arg from CustomAttrib blob: CustomAttrib blob: NamedArg begins at offset 0 but blob has only 0 bytes", the first stop here, and "byte 0xBE at offset 0 is n..." for junk after it); a fixed argument cut short ("CustomAttribute.CreateCustomAttributeInstance: failed to parse fixed args from CustomAttrib blob: CustomAttrib blob: primitive of size 4 ...", and "has 1 byte(s) after fixed args, but the named-arg count requires 2 bytes"); and an `AllowPartiallyTrustedCallers` blob `FF FF` ("TODO: byte-view read past array bounds at cell 2 of length 2 while gathering 4 bytes"). The root cause is `TypeBuilderCustomAttributeMalformedInstance.cs`'s. Un-parked by raising `CustomAttributeFormatException` from PawPrint's attribute reader where CoreCLR's `CustomAttribute_CreateCustomAttribute` and `CustomAttribute_CreatePropertyOrFieldData` throw it."""
            {
                FileName = "TypeBuilderPseudoCustomAttributes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """What CoreCLR's emitter does with each pseudo-attribute and with its two security names: flags, rows of other tables, rows kept after validation, `ArgumentException` for a wrong target or a bad value, and impostors in the module, in another assembly and nested treated as the real attribute. Measured on .NET 10 and 11 to exit 0; a control inverting the first type's `IsSerializable` exits 7 on both. Its first two calls, `Serializable` and `SpecialName` on a type, set their flags (type-builder stage 5z-1); it stops at its third, at the security name's TODO (measured): "TODO: TypeBuilder_DefineCustomAttribute: System.Security.SuppressUnmanagedCodeSecurityAttribute on 0x02000002 sets the owner's HasSecurity flag, as well as storing the row". Un-parked by the rest of the pseudo-attributes and the security names, which later stages of the type-builder plan take in groups."""
            {
                FileName = "TypeBuilderCustomAttributeAfterCreate.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """An ordinary attribute on a created type, on one of its methods and on a parameter of that method, measured on .NET 10 and 11 to exit 0: real .NET writes each row and reflection shows it at once, through the objects obtained before; a control expecting the type's two rows in the other order exits 1 on both. It stops at the first, at the created-owner TODO (measured): "TODO: TypeBuilder_DefineCustomAttribute: the owner 0x02000002 belongs to TypeDef 0x02000002, which is created". Un-parked by admitting a row on a created owner whose attribute the runtime does not read."""
            {
                FileName = "TypeBuilderAssemblyRuntimeAttributes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """Friend attributes on an `AssemblyBuilder` whose names the friend cache cannot parse, which throw out of the QCall after their rows are written, and `DebuggableAttribute` with a short blob and with none, which real .NET accepts. Measured on .NET 10 and 11 to exit 0 (an empty name throws `ArgumentException` on .NET 10 and `FileLoadException` on .NET 11); a control swapping those two exits 6 on both. It stops at its first malformed friend attribute, at the friend TODO (measured): "TODO: TypeBuilder_DefineCustomAttribute: the assembly F0, ... now holds a friend attribute that PawPrint's friend scan rejects". Un-parked by modelling the friend cache's exception and the debugger bits."""
            {
                FileName = "TypeBuilderDuplicateRuntimeAttributes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """Two `InlineArray` attributes on one struct in modules of 25 CustomAttribute rows or more, of which CoreCLR's type loader takes the last added, counted when the type is created (#2258). Measured on .NET 10 and 11 to exit 0; a control expecting the first added exits 1 on both. PawPrint answers wrongly and does not stop: it takes the first added, and exits 1 (measured). Un-parked by modelling the 25-row rule in the readers that look an attribute up by name."""
            {
                FileName = "TypeBuilderCustomAttributeEmptyBlobInstance.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """An emitted row with an empty blob, instantiated through `GetCustomAttributes`, which real .NET refuses with `CustomAttributeFormatException`; measured on .NET 10 and 11 to exit 0, and a control expecting `ArgumentException` exits 2 on both. It stops at the instantiation (measured): "TODO: CustomAttribute.CreateCustomAttributeInstance *ppBlob (start) pointer is null". Un-parked by modelling an empty blob in `NativeCustomAttribute`."""
            {
                FileName = "TypeBuilderCustomAttributeMalformedInstance.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """Emitted rows whose blobs do not parse (a bad prolog, a truncated string, bytes after the arguments), instantiated through `GetCustomAttributes`, which real .NET refuses with `CustomAttributeFormatException`; measured on .NET 10 and 11 to exit 0, and a control expecting no exception for the third exits 3 on both. It stops at the first instantiation, with no guest exception (measured): "CustomAttribute.CreateCustomAttributeInstance: failed to parse fixed args from CustomAttrib blob: CustomAttrib blob has unexpected prolog 0x0002 (expected 0x0001)". Un-parked by raising `CustomAttributeFormatException` in the guest for a blob that does not parse."""
            {
                FileName = "TypeBuilderDuplicateStaticVirtualOverride.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """PawPrint does not verify a dynamic type's MethodImpl rows at `CreateType`. Two `DefineMethodOverride` rows name one static abstract interface method, each with its own body; on real .NET 10 and 11, `CreateType` throws `TypeLoadException` (message "Undefined resource string ID:0x80004005"), and the guest exits 0 (measured; a control with the second row removed exits 1). PawPrint creates the type and the guest exits 1, "CreateType threw nothing" (measured, on both runtimes). Un-parked by verifying the rows at `CreateType`."""
            {
                FileName = "TypeBuilderDuplicateInstanceOverride.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """PawPrint does not verify a dynamic type's MethodImpl rows at `CreateType`. Two `DefineMethodOverride` rows name one instance interface method, with different bodies; on real .NET 10 and 11, `CreateType` throws `TypeLoadException` ("Method 'B2' on type 'C' ... is overriding a method that has been overridden"), and the guest exits 0 (measured; a control with the second row removed exits 1). PawPrint creates the type and the guest exits 1, "CreateType threw nothing" (measured, on both runtimes). Un-parked by verifying the rows at `CreateType`."""
            {
                FileName = "DynamicMethodCompileFailureTiming.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """Where an instruction operand the JIT refuses is raised for a restricted-skip-visibility `DynamicMethod`: from its `CreateDelegate` on real .NET, which compiles it there, and from its first invocation under PawPrint, which binds each operand when its instruction executes (docs/divergences.md, "What a restricted-skip-visibility method's `CreateDelegate` compiles"). Measured to exit 0 on real .NET 10 and 11, and a control expecting the restricted method to hear a rewritten literal exits 7 on both. It exits 1 under PawPrint (measured): the unrestricted control of every check behaves as on real .NET, and the restricted method of every check does not, each raising at its first invocation, or hearing the rewrite. The checks are ordered by the stage of docs/plans/2026-10-24-jit-import-at-method-entry.md that would retire each, so the exit code moves forward as those stages land. Un-parked when the last of them, Stage 8, binds a restricted method's operands at `CreateDelegate`."""
            {
                FileName = "DynamicMethodInvalidIlAtCreateDelegate.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """Invalid IL is never an `InvalidProgramException` under PawPrint (#2278): where the JIT refuses a body (a `pop` of an empty stack, a branch past the end or into an instruction), PawPrint stops the run when the offset executes, for a metadata method and a dynamic one alike, and a restricted-skip-visibility method's `CreateDelegate` returns where real .NET raises. Measured to exit 0 on real .NET 10 and 11, and a control expecting another HResult exits 1 on both. Each check exercises the unrestricted control first, so the run stops at its first invocation: "stack shape: Invalid (Dynamic { RegistryId = 1L }) is executing offset 0, which is invalid IL: StackUnderflow (0, Nullary Pop, 0)" (measured; the registry id is 8 on .NET 11). Un-parked by raising invalid IL as the JIT does, at `CreateDelegate` for the restricted method; no stage of docs/plans/2026-10-24-jit-import-at-method-entry.md does that."""
            {
                FileName = "DynamicBaseInterfaceMember.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            },
            """C# `dynamic` calling, with a dynamic argument, a method that the receiver's static interface type has only through a base interface (`ICollection<T>.Contains` on an `IList<int>` holding an `int[]`; a user `IBase<T>.Get`, implemented explicitly, on an `IDerived<int>`), so that neither binds by looking on the run-time class. The binder looks the member up on the interface's definition, whose interfaces are open constructions since #2309, and reflection asks each for its fields: "TODO: open constructed types are not handled at Native/NativeRuntimeTypeQCall.fs" (`RuntimeTypeHandle.GetFields`, #2348; measured on .NET 10's and 11's CoreLib). Nothing past that stop has been measured. When this passes, it must be shown to fail with a definition's interfaces answered empty, as `DynamicMemberAccess.cs`'s inference check does. Verified to exit 0 on real .NET 10 and 11."""
        ]

    /// Is this the concrete handle for `System.Runtime.ExceptionServices.ExceptionDispatchInfo`?
    let private isExceptionDispatchInfo (state : IlMachineState) (handle : ConcreteTypeHandle) : bool =
        match AllConcreteTypes.lookup handle state.TypeSystem.ConcreteTypes with
        | None -> false
        | Some ct ->
            AssemblyDefinitionName.isNamed "System.Private.CoreLib" ct.AssemblyFullName
            && ct.Namespace = "System.Runtime.ExceptionServices"
            && ct.Name = "ExceptionDispatchInfo"
            && ct.Generics.IsEmpty

    /// The contract `ExceptionNative_GetFrozenStackTrace` has to satisfy, stated where it can
    /// actually be observed. See `sourcesImpure/ExceptionDispatchInfoCaptureState.cs` for why
    /// the differential test cannot carry this.
    ///
    /// Walks `ExceptionDispatchInfo._dispatchState.StackTrace` — the field the QCall writes
    /// through its second `ObjectHandleOnStack` — and requires that it holds a token registered
    /// in `IlMachineState.FrozenStackTraces` whose frames are the guest's real ones. A handler
    /// that wrote null, or that minted a fresh object instead of returning `_stackTrace`, fails
    /// here.
    let private assertCapturedFrozenStackTrace (state : IlMachineState) : unit =
        let ediObjects =
            HeapObserver.nonArrayObjects state.ManagedHeap
            |> List.filter (fun (_, object) -> isExceptionDispatchInfo state object.ConcreteType)

        let _ediAddr, ediObject =
            match ediObjects with
            | [ single ] -> single
            | other ->
                failwith
                    $"expected exactly one ExceptionDispatchInfo on the heap, got %d{other.Length}; the guest parks exactly one in a static"

        let dispatchStateField =
            IlMachineState.requiredOwnInstanceFieldId state ediObject.ConcreteType "_dispatchState"

        let dispatchState =
            match AllocatedNonArrayObject.DereferenceFieldById dispatchStateField ediObject with
            | CliType.ValueType vt -> vt
            | other -> failwith $"expected ExceptionDispatchInfo._dispatchState to be a value type, got %O{other}"

        let stackTraceField =
            IlMachineState.requiredOwnInstanceFieldId state dispatchState.Declared "StackTrace"

        let token =
            match CliValueType.DereferenceFieldById stackTraceField dispatchState with
            | CliType.ObjectRef (Some token) -> token
            | CliType.ObjectRef None ->
                failwith
                    "DispatchState.StackTrace is null after capturing a thrown exception: GetFrozenStackTrace did not return the exception's frozen trace"
            | other -> failwith $"expected DispatchState.StackTrace to be an ObjectRef, got %O{other}"

        let frames =
            match state.FrozenStackTraces |> Map.tryFind token with
            | Some trace -> trace.Frames
            | None ->
                failwith
                    $"DispatchState.StackTrace holds @ %O{token}, which is not a token PawPrint minted; GetFrozenStackTrace must return the exception's own _stackTrace, not a fresh object"

        // The frames must be the guest's, not an empty placeholder: the throwing method and the
        // method that caught it both appear in the trace PawPrint built during unwind.
        let methodNames = frames |> List.map (fun frame -> frame.Method.Name)

        methodNames |> List.contains "Thrower" |> shouldEqual true
        methodNames |> List.contains "Main" |> shouldEqual true

    /// The signals whose disposition is System.Native's handler.
    let private caughtBySystemNative (state : IlMachineState) : Set<Signal> =
        KernelSignals.dispositions state.Kernel.System
        |> Map.filter (fun _ disposition ->
            match disposition with
            | SignalDisposition.Catch action -> action.Handler = NativeSignalHandler.SystemNative
            | SignalDisposition.Default
            | SignalDisposition.Ignore -> false
        )
        |> Map.toSeq
        |> Seq.map fst
        |> Set.ofSeq

    /// The seed both write-wiring guests read: one file per mode shape, each
    /// holding the same five bytes, so a row's answer turns on its mode alone.
    let private writeModeSeed : Map<DirectoryEntryName, SeedEntry> =
        let hello =
            Text.Encoding.UTF8.GetBytes "hello"
            |> System.Collections.Immutable.ImmutableArray.CreateRange

        let entry (name : string) (mode : int) : DirectoryEntryName * SeedEntry =
            DirectoryEntryName.parseOrFail "test seed" name,
            SeedEntry.File (hello, PermissionBits.parseOrFail "test seed" mode, None)

        Map.ofList
            [
                entry "suid" 0o4755
                entry "sgid" 0o2755
                // Set-group-ID without group-execute: the row the two flavours
                // answer differently.
                entry "sgnox" 0o2644
                // Both set-ID bits, still without group-execute. The two flavour
                // rules and "strip nothing" each answer this one differently, so
                // no two of them can be confused on it.
                entry "both" 0o6644
                entry "sticky" 0o1755
                entry "plain" 0o0644
                // Written with a zero-length write, which is not a write at all
                // and must strip nothing.
                entry "zerolen" 0o4755
            ]

    /// The seed both `posix_fadvise`-wiring guests read: one ordinary file, the
    /// hint saying nothing about what is in it.
    let private fadviseSeed : Map<DirectoryEntryName, SeedEntry> =
        Map.ofList
            [
                DirectoryEntryName.parseOrFail "test seed" "f",
                SeedEntry.file (
                    Text.Encoding.UTF8.GetBytes "hello"
                    |> System.Collections.Immutable.ImmutableArray.CreateRange
                )
            ]

    /// The seed both truncation-wiring guests read: one file per mode shape, each
    /// holding the same five bytes, so a row's answer turns on its mode alone.
    let private truncationModeSeed : Map<DirectoryEntryName, SeedEntry> =
        let hello =
            Text.Encoding.UTF8.GetBytes "hello"
            |> System.Collections.Immutable.ImmutableArray.CreateRange

        let entry (name : string) (mode : int) : DirectoryEntryName * SeedEntry =
            DirectoryEntryName.parseOrFail "test seed" name,
            SeedEntry.File (hello, PermissionBits.parseOrFail "test seed" mode, None)

        Map.ofList
            [
                entry "suid" 0o4755
                entry "sgid" 0o2755
                // Set-group-ID without group-execute: the row that separates the
                // real rule from "clear both bits whenever either is set".
                entry "sgnox" 0o2644
                entry "sticky" 0o1755
                // Truncated to the length it already has.
                entry "noop" 0o4755
                // Not writable by its owner, which is what makes `O_TRUNC`'s
                // extra permission demand observable.
                entry "readonly" 0o444
                entry "otrunc" 0o4755
            ]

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

    /// What the two `access` wiring guests ask about: regular files with no
    /// execute bit, the owner's, and the other triple's, a file and a directory
    /// with no bits at all, and a link to the first file. Every entry is the
    /// configured user's.
    let private accessWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let file (bits : int) =
            SeedEntry.File (
                Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange,
                PermissionBits.parseOrFail "test seed" bits,
                None
            )

        Map.ofList
            [
                name "f", file 0o644
                name "x", file 0o100
                name "o", file 0o001
                name "z", file 0o000
                name "d", SeedEntry.Directory (Map.empty, PermissionBits.parseOrFail "test seed" 0o000, None)
                name "lf", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "f", None)
            ]

    /// The kernel the Darwin `access` wiring guest runs under, as uid 1000.
    let private accessWiringDarwinConfig : KernelConfig =
        { KernelConfig.Default with
            UnixPlatform = SimulatedUnixPlatform.macOsArm64
            UserId = Some 1000u
            FileSystem = accessWiringSeed
        }

    /// What `ChModWiringSeeded.cs` changes: two files, a directory, a dangling
    /// link, a file root owns, and a file of uid 1000's own in a group it is not
    /// in.
    let private chModWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                name "f", file "hello"
                name "g", file "hello"
                name "d", SeedEntry.directory Map.empty
                name "dang", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nx", None)
                name "theirs",
                SeedEntry.File (
                    Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange,
                    PermissionBits.parseOrFail "test seed" 0o644,
                    Some
                        {
                            User = UserId.root
                            Group = GroupId.parseOrFail "test seed" 0u
                        }
                )
                name "outside",
                SeedEntry.File (
                    Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange,
                    PermissionBits.parseOrFail "test seed" 0o644,
                    Some
                        {
                            User = UserId.parseOrFail "test seed" 1000u
                            Group = GroupId.parseOrFail "test seed" 4242u
                        }
                )
            ]

    /// What `CopyFileWiringLinuxSeeded.cs` copies from and onto, owned by uid
    /// 1000 unless it says otherwise.
    let private copyFileWiringLinuxSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let bytes (contents : string) =
            Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "src", SeedEntry.file (bytes "hello")
                name "empty", SeedEntry.file (bytes "")
                name "f", SeedEntry.File (bytes "hello", mode 0o640, None)
                name "suid", SeedEntry.File (bytes "hello", mode 0o4755, None)
                name "theirs",
                SeedEntry.File (
                    bytes "previous",
                    mode 0o666,
                    Some
                        {
                            User = UserId.root
                            Group = GroupId.parseOrFail "test seed" 0u
                        }
                )
                name "ro",
                SeedEntry.Directory (
                    Map.ofList [ name "w", SeedEntry.File (bytes "writable inside", mode 0o666, None) ],
                    mode 0o555,
                    None
                )
                name "dang", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nowhere", None)
                name "lt", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "t", None)
                name "t", SeedEntry.file (bytes "target")
            ]

    /// What `CopyFileWiringDarwinSeeded.cs` clones, owned by uid 501.
    let private copyFileWiringDarwinSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let bytes (contents : string) =
            Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.File (bytes "hello", mode 0o640, None)
                name "suid", SeedEntry.File (bytes "hello", mode 0o4755, None)
                name "g", SeedEntry.file (bytes "other")
                name "ro", SeedEntry.Directory (Map.empty, mode 0o555, None)
                name "dang", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nowhere", None)
            ]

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

    /// Shared by the two `mkdir` wiring guests, so that the only thing that
    /// differs between them is the flavour.
    let private mkDirWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "d", SeedEntry.directory Map.empty
                name "lf", SeedEntry.Symlink (target "f", None)
                name "ld", SeedEntry.Symlink (target "d", None)
                // The link whose target Darwin creates and Linux does not.
                // "nx" is deliberately absent.
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "cyc", SeedEntry.Symlink (target "cyc", None)
                // A parent carrying S_ISGID, which only Linux passes on. Seeded
                // rather than chmod'ed into place, so that this case does not also
                // depend on `chmod`'s own rules for the bit.
                name "sg", SeedEntry.Directory (Map.empty, mode 0o2777, None)
                // Searchable but not writable, and holding a child: the child
                // answers EEXIST while a free name beside it answers EACCES,
                // which is what puts the write check *below* the EEXIST arm.
                name "nowrite",
                SeedEntry.Directory (Map.ofList [ name "kid", SeedEntry.directory Map.empty ], mode 0o555, None)
                // Unsearchable, and holding a child: looking the final name up
                // needs the search bit, so this answers EACCES where "nowrite"
                // — which can be searched but not written — answers EEXIST for
                // the same shape.
                name "nosearch",
                SeedEntry.Directory (Map.ofList [ name "kid", SeedEntry.directory Map.empty ], mode 0o666, None)
            ]

    /// Shared by the two `link` wiring guests, so that the only thing that
    /// differs between them is the configured flavour.
    let private linkWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        let root : InodeOwner option =
            Some
                {
                    User = UserId.root
                    Group = GroupId.parseOrFail "test seed" 0u
                }

        let hello = Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange

        Map.ofList
            [
                name "f", SeedEntry.file hello
                name "g", SeedEntry.file hello
                name "lf", SeedEntry.Symlink (target "f", None)
                // "nx" is deliberately absent.
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "ro", SeedEntry.File (hello, mode 0o644, root)
                name "rw", SeedEntry.File (hello, mode 0o666, root)
                name "su", SeedEntry.File (hello, mode 0o4666, root)
            ]

    /// Shared by the two `symlink` wiring guests, so that the only thing that
    /// differs between them is the configured flavour.
    let private symLinkWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        // A directory of another group, which the caller may write: a new link
        // in it takes the caller's group on Linux and the directory's on Darwin.
        let otherGroup : InodeOwner option =
            Some
                {
                    User = UserId.root
                    Group = GroupId.parseOrFail "test seed" 4242u
                }

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "lf", SeedEntry.Symlink (target "f", None)
                // "nx" is deliberately absent.
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "grp", SeedEntry.Directory (Map.empty, mode 0o777, otherGroup)
                name "sg", SeedEntry.Directory (Map.empty, mode 0o2777, otherGroup)
            ]

    /// Shared by the two guests that bind names which are not UTF-8, so that the
    /// only thing that differs between them is the configured flavour.
    let private bindNonUtf8WiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "d", SeedEntry.directory (Map.ofList [ name "f", SeedEntry.file ImmutableArray.Empty ])
                name "ro", SeedEntry.Directory (Map.empty, PermissionBits.parseOrFail "test seed" 0o555, None)
            ]

    /// Shared by the two `unlink` wiring guests, so that the only thing that
    /// differs between them is the configured flavour and the constants each
    /// expects.
    let private unlinkWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                name "d", SeedEntry.directory Map.empty
                name "ld", SeedEntry.Symlink (target "d", None)
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "cyc", SeedEntry.Symlink (target "cyc", None)
                // The row that separates the two walks: with a trailing
                // separator, Darwin follows this to the root and answers EISDIR
                // where Linux never looks and answers ENOTDIR.
                name "lroot", SeedEntry.Symlink (target "/", None)
                // Searchable but not writable, holding one of each kind: the
                // directory is EACCES on Linux and EPERM on Darwin, which is the
                // pair of orderings the two guests exist to tell apart.
                name "nowrite",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            name "kdir", SeedEntry.directory Map.empty
                            name "kid",
                            SeedEntry.file (Text.Encoding.UTF8.GetBytes "inside" |> ImmutableArray.CreateRange)
                        ],
                    mode 0o555,
                    None
                )
            ]

    /// For the guest that closes a directory stream's descriptor behind its
    /// back: an empty directory to remove, and a file to open so the stream's
    /// descriptor number can be derived rather than assumed.
    let private enumerateClosedFdSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "gone", SeedEntry.directory Map.empty
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
            ]

    /// The guest closed its stream's descriptor, removed the directory, and then
    /// closed the stream. Whatever it did, this kernel's own bookkeeping must be
    /// sound afterwards: the directory's inode had nothing left holding it, so
    /// it must have been reaped rather than left unreachable from the root.
    ///
    /// Not a fact any guest can read. Without it, a `CloseDir` that left the
    /// `DIR*` bound, or a descriptor that kept holding the directory after the
    /// guest closed it, would pass every other assertion in this slice.
    let private assertClosedFdLeftNoOrphan (state : IlMachineState) : unit =
        state.Kernel.DirectoryStreamFds |> shouldEqual Map.empty

        VirtualFileSystem.checkInvariants Set.empty (UnixSystem.fileSystem state.Kernel.System)
        |> shouldEqual []

        EmulatedKernel.checkInvariants state.Kernel |> shouldEqual []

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

    /// Shared by the two `rmdir` wiring guests, so that the only thing that
    /// differs between them is the configured flavour and the constants each
    /// expects.
    let private rmDirWiringSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        Map.ofList
            [
                name "f", SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                // Empty, so that Darwin's walk -- which follows `ld` under a
                // trailing separator -- really can remove it. That row is the
                // destructive divergence, and a non-empty `d` would hide it
                // behind ENOTEMPTY.
                name "d", SeedEntry.directory Map.empty
                name "ld", SeedEntry.Symlink (target "d", None)
                name "dang", SeedEntry.Symlink (target "nx", None)
                name "cyc", SeedEntry.Symlink (target "cyc", None)
                // Followed to the root by Darwin's walk, giving EISDIR where
                // Linux never looks and answers ENOTDIR.
                name "lroot", SeedEntry.Symlink (target "/", None)
                // Opened, removed, and `fstat`ed on either side of the removal:
                // the one guest-readable half of
                // `RmDirRules.RemovedDirectoryEffect`.
                name "stamped", SeedEntry.directory Map.empty
                // Searchable but not writable, holding one of each kind: the
                // file is EACCES on Linux and ENOTDIR on Darwin, which is the
                // pair of orderings the two guests exist to tell apart.
                name "nowrite",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            name "kdir", SeedEntry.directory Map.empty
                            name "kid",
                            SeedEntry.file (Text.Encoding.UTF8.GetBytes "inside" |> ImmutableArray.CreateRange)
                        ],
                    mode 0o555,
                    None
                )
            ]

    /// The `rmdir` wiring guests each remove a directory nothing is left holding,
    /// so the inode must be gone rather than merely nameless.
    ///
    /// Not a fact any guest can read — freeing an inode is not something a
    /// process can watch — and the orphan guests cannot check it either, since
    /// everything they remove stays pinned. Without this, a handler that never
    /// called `ObjectLifetime.forgetIfUnheld` would pass every other assertion
    /// in this slice.
    let private assertRmDirLeftNoOrphan (state : IlMachineState) : unit =
        VirtualFileSystem.checkInvariants Set.empty (UnixSystem.fileSystem state.Kernel.System)
        |> shouldEqual []

        EmulatedKernel.checkInvariants state.Kernel |> shouldEqual []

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

    /// Two nested directories, the inner of which the orphan guests stand in and
    /// then remove.
    let private rmDirOrphanSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        Map.ofList
            [
                name "work", SeedEntry.directory (Map.ofList [ name "inner", SeedEntry.directory Map.empty ])
            ]

    let private rmDirOrphanCurrentDirectory : AbsoluteUnixPath =
        AbsoluteUnixPath.parseOrFail "test seed" "/work/inner"

    /// The `rmdir` orphan guests have removed the directory they stand in, and
    /// then its parent. Both inodes must survive — the current directory holds
    /// the first, and the first's ".." holds the second, which is what both
    /// kernels were measured doing — while the directory the guest went on to
    /// create at the root must be ordinarily reachable.
    ///
    /// Not a fact any guest can read: freeing an inode is not something a
    /// process can watch, and the failure mode of getting it wrong is a
    /// `DirectoryContent.Parent` naming an inode the graph no longer contains.
    let private assertRmDirOrphanChainSurvives (state : IlMachineState) : unit =
        let kernel = state.Kernel
        let filesystem = (UnixSystem.fileSystem kernel.System)
        let root = VirtualFileSystem.root filesystem
        let pinned = ObjectLifetime.pinnedInodes kernel.System

        let survivors =
            VirtualFileSystem.inodes filesystem
            |> Map.toList
            |> List.map fst
            |> List.filter (fun inode -> inode <> root)
            // The device filesystem the kernel mounts at boot is not the guest's.
            |> List.filter (fun inode -> (VirtualFileSystem.mountedRootOf inode filesystem).IsNone)

        let orphaned =
            survivors
            |> List.filter (fun inode -> VirtualFileSystem.bindingCount inode filesystem = 0)

        // The current directory, and the parent it climbs to.
        match orphaned with
        | [ _ ; _ ] -> ()
        | other ->
            failwith
                $"expected exactly two orphaned inodes to survive -- the removed current directory and its removed parent -- but %d{other.Length} did: %A{other}. Freeing the parent would leave the orphan's \"..\" dangling; freeing neither means the cascade never fires."

        List.contains (UnixSystem.currentDirectoryInode kernel.ProcessId kernel.System) orphaned
        |> shouldEqual true

        for inode in orphaned do
            Set.contains inode pinned |> shouldEqual true

        // The directory created at the root afterwards is reachable, so the
        // orphaning did not simply break creation everywhere.
        survivors
        |> List.filter (fun inode -> VirtualFileSystem.bindingCount inode filesystem > 0)
        |> List.length
        |> shouldEqual 1

        VirtualFileSystem.checkInvariants pinned filesystem |> shouldEqual []

        // ...and the pin is what excuses them, rather than the rule having gone
        // quiet: without its pin, each is a defect of its own.
        for inode in orphaned do
            VirtualFileSystem.checkInvariants (Set.remove inode pinned) filesystem
            |> List.length
            |> shouldEqual 1

        EmulatedKernel.checkInvariants kernel |> shouldEqual []

    /// The two files `UnlinkReapSeeded.cs` opens, one of which it closes.
    let private unlinkReapSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                name "held", file "payload"
                name "kept", file "kept-bytes"
                // Never opened, so the `unlink` itself has to free it.
                name "plain", file "never opened"
            ]

    /// `TypeBuilderDefineType.cs` has defined five types, none of them created. A guest cannot read a
    /// TypeDef row's parent, flags or interfaces until `CreateType`, so this checks the rows its
    /// dynamic module's scope ends with: the TypeRefs are IThing (1), IDisposable (2), object (3)
    /// and string (4), and each refused definition added nothing.
    let private assertDefinedTypeRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let typeRef (rid : int) =
            Some (TypeDefOrRef.TypeRef (TypeRefRid rid))

        EmitScope.typeDefs scope
        |> Seq.map (fun row ->
            EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope, row.Flags, row.Extends
        )
        |> List.ofSeq
        |> shouldEqual
            [
                "", "<Module>", System.Reflection.TypeAttributes.NotPublic, None
                "N", "A", System.Reflection.TypeAttributes.Public, typeRef 3
                "", "B", System.Reflection.TypeAttributes.NotPublic, typeRef 3
                "",
                "I",
                System.Reflection.TypeAttributes.Public
                ||| System.Reflection.TypeAttributes.Interface
                ||| System.Reflection.TypeAttributes.Abstract,
                None
                "", "C", System.Reflection.TypeAttributes.Public, Some (TypeDefOrRef.TypeDef (TypeDefRid 2))
                "D.E",
                "F",
                System.Reflection.TypeAttributes.Public
                ||| System.Reflection.TypeAttributes.Sealed,
                typeRef 3
            ]

        EmitScope.interfaceImpls scope
        |> Seq.map (fun row -> row.Class, row.Interface)
        |> List.ofSeq
        |> shouldEqual
            [
                TypeDefRid 2, TypeDefOrRef.TypeRef (TypeRefRid 1)
                TypeDefRid 2, TypeDefOrRef.TypeRef (TypeRefRid 2)
                TypeDefRid 2, TypeDefOrRef.TypeRef (TypeRefRid 1)
                TypeDefRid 5, TypeDefOrRef.TypeDef (TypeDefRid 4)
            ]

        (EmitScope.typeRefs scope).Count |> shouldEqual 4

    /// `TypeBuilderDefineMethod.cs` has defined nine methods, none of them of a created type. A guest
    /// cannot read a method row's flags, implementation flags or signature until `CreateType`, so this
    /// checks the rows its dynamic module's scope ends with, which are what .NET 10 reports for each
    /// token once the types are created. The TypeRefs are `object` (1) and `Version` (2).
    let private assertDefinedMethodRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let rtSpecial =
            System.Reflection.MethodAttributes.RTSpecialName
            ||| System.Reflection.MethodAttributes.SpecialName

        let publicStatic =
            System.Reflection.MethodAttributes.Public
            ||| System.Reflection.MethodAttributes.Static

        EmitScope.methodDefs scope
        |> Seq.map (fun row ->
            row.Body |> shouldEqual None

            row.Owner.Rid,
            EmitScope.stringAt row.Name scope,
            row.Flags,
            row.ImplFlags,
            List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                3,
                "M",
                System.Reflection.MethodAttributes.Public,
                System.Reflection.MethodImplAttributes.IL,
                [ 0x20uy ; 0x00uy ; 0x01uy ]
                2,
                "M",
                System.Reflection.MethodAttributes.Public,
                System.Reflection.MethodImplAttributes.IL,
                [ 0x20uy ; 0x00uy ; 0x01uy ]
                2,
                "M",
                System.Reflection.MethodAttributes.Family,
                System.Reflection.MethodImplAttributes.NoInlining,
                [ 0x20uy ; 0x00uy ; 0x01uy ]
                2,
                "N",
                publicStatic,
                System.Reflection.MethodImplAttributes.AggressiveInlining,
                [ 0x00uy ; 0x02uy ; 0x08uy ; 0x12uy ; 0x09uy ; 0x12uy ; 0x0Cuy ]
                2,
                ".ctor",
                System.Reflection.MethodAttributes.Public ||| rtSpecial,
                System.Reflection.MethodImplAttributes.IL,
                [ 0x20uy ; 0x01uy ; 0x01uy ; 0x08uy ]
                2,
                "_VtblGap1_2",
                System.Reflection.MethodAttributes.Public ||| rtSpecial,
                System.Reflection.MethodImplAttributes.IL,
                [ 0x20uy ; 0x00uy ; 0x01uy ]
                2,
                "Reserved",
                System.Reflection.MethodAttributes.Public,
                System.Reflection.MethodImplAttributes.IL,
                [ 0x20uy ; 0x00uy ; 0x01uy ]
                1, "G", publicStatic, System.Reflection.MethodImplAttributes.IL, [ 0x00uy ; 0x00uy ; 0x01uy ]
                2,
                ".ctor",
                System.Reflection.MethodAttributes.Public ||| rtSpecial,
                System.Reflection.MethodImplAttributes.IL,
                [ 0x20uy ; 0x01uy ; 0x01uy ; 0x0Euy ]
            ]

        (EmitScope.typeRefs scope).Count |> shouldEqual 2

    /// `ModuleBuilderMemberRefOfMethodInfo.cs` has asked for eleven method tokens, and nine distinct
    /// methods. A guest cannot read a member reference's parent or signature, so this checks the rows its
    /// dynamic module's scope ends with, which are what .NET 10 reports for each token: each TypeRef is
    /// the method's declaring type, and each signature the method's own bytes.
    let private assertMemberRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                "", "IThing"
                "System", "Object"
                "System", "String"
                "", "Base"
                "", "Other"
                "System", "Array"
            ]

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                MemberRefParent.TypeRef (TypeRefRid 1), "get_Value", [ 0x20uy ; 0x00uy ; 0x08uy ]
                MemberRefParent.TypeRef (TypeRefRid 2), ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                MemberRefParent.TypeRef (TypeRefRid 3), "ToUpper", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 3), "ToLower", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 3), "Concat", [ 0x00uy ; 0x02uy ; 0x0Euy ; 0x0Euy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 3),
                "Concat",
                [ 0x00uy ; 0x03uy ; 0x0Euy ; 0x0Euy ; 0x0Euy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 4), "Name", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 5), "Name", [ 0x20uy ; 0x00uy ; 0x0Euy ]
                MemberRefParent.TypeRef (TypeRefRid 6), "Empty", [ 0x10uy ; 0x01uy ; 0x00uy ; 0x1Duy ; 0x1Euy ; 0x00uy ]
            ]

    /// `TypeBuilderDefineMethodImpl.cs` has defined five method overrides, none of them of a created
    /// type. A guest cannot read a MethodImpl row, so this checks the rows its dynamic module's scope
    /// ends with, in the order the guest defined them: the types are I (2), A (3) and B (4), and the
    /// methods I.M (1), B.M (2), A.get_Value (3), A.M (4) and A.ToString (5).
    let private assertMethodImplRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let typeRefName (rid : TypeRefRid) =
            let row = (EmitScope.typeRefs scope).[rid.Rid - 1]
            EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            match row.Parent with
            | MemberRefParent.TypeRef parent -> typeRefName parent, EmitScope.stringAt row.Name scope
            | parent -> failwith $"the guest's member references are all of TypeRefs, but one is of %O{parent}"
        )
        |> List.ofSeq
        |> shouldEqual [ ("", "IThing"), "get_Value" ; ("System", "Object"), "ToString" ]

        let methodDef (rid : int) =
            MethodDefOrRef.MethodDef (MethodDefRid rid)

        let memberRef (rid : int) =
            MethodDefOrRef.MemberRef (MemberRefRid rid)

        EmitScope.methodImpls scope
        |> Seq.map (fun row -> row.Class.Rid, row.Body, row.Declaration)
        |> List.ofSeq
        |> shouldEqual
            [
                4, methodDef 2, methodDef 1
                3, methodDef 3, memberRef 1
                3, methodDef 4, methodDef 1
                3, methodDef 3, memberRef 1
                3, methodDef 5, memberRef 2
            ]

    /// `TypeBuilderStaticVirtualOverrideOrder.cs` resolves each case against the MethodImpl row count of a
    /// module of its own, which no guest can read. This checks that each module ends with the count its name
    /// promises, so that a filler which wrote no row cannot turn a 25-row case into a 24-row one unseen, and
    /// that `Def25a`'s type `C` (TypeDef 2) has its two rows, `B1` then `B2` for `IDef.M`, first.
    let private assertStaticVirtualOverrideModules (state : IlMachineState) : unit =
        let loaded = state.TypeSystem._LoadedAssemblies

        let scopeOf (name : string) : EmitScope =
            loaded.TryDynamicScope $"%s{name}, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith $"the guest's dynamic assembly %s{name} is not loaded")

        let expected =
            [
                "Def2a", 2
                "Def24a", 24
                "Def25a", 25
                "Def26a", 26
                "Def24b", 24
                "Def25b", 25
                "Swapped2", 2
                "Swapped25", 25
                "Iface2", 2
                "Iface25", 25
                "Var2a", 2
                "Var2b", 2
                "Var25a", 25
                "Var25b", 25
                "Struct2", 2
                "Struct25", 25
                "After25", 30
                "Base25", 25
                "Derived0", 0
                "Base2", 2
                "Derived25", 25
                "WindowOne", 25
                "Window2", 25
                "Window3", 25
                "Overridden", 26
                "Ambiguous28", 26
                "Ambiguous29", 27
            ]

        expected
        |> List.map (fun (name, _) -> name, (EmitScope.methodImpls (scopeOf name)).Count)
        |> shouldEqual expected

        let def25a = scopeOf "Def25a"

        EmitScope.methodImpls def25a
        |> Seq.take 2
        |> Seq.map (fun row -> row.Class.Rid, row.Body, row.Declaration)
        |> List.ofSeq
        |> shouldEqual
            [
                2, MethodDefOrRef.MethodDef (MethodDefRid 1), MethodDefOrRef.MemberRef (MemberRefRid 1)
                2, MethodDefOrRef.MethodDef (MethodDefRid 2), MethodDefOrRef.MemberRef (MemberRefRid 1)
            ]

    /// `TypeBuilderCreateInterface.cs` has created its three interfaces, `N.IEmpty` (TypeDef 2),
    /// `IDerived` (TypeDef 3) and `IAfter` (TypeDef 4), which the runtime must have recorded as
    /// created, so that the dynamic module's scope can no longer change their members.
    let private assertInterfacesCreated (state : IlMachineState) : unit =
        let loaded = state.TypeSystem._LoadedAssemblies
        let name = "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"

        loaded.TryDynamicScope name
        |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")
        |> ignore

        [ 1 ; 2 ; 3 ; 4 ]
        |> List.map (fun rid -> loaded.IsCreatedType name (TypeDefRid rid))
        |> shouldEqual [ false ; true ; true ; true ]

    /// `TypeBuilderSetMethodIL.cs` has created `I` and `T`, and with them called `SetMethodIL` for each
    /// method: `I.M` (MethodDef 1), abstract, whose empty body sets none, and `T`'s `FortyTwo`, `Seven`,
    /// `Sum` and `Twice` (2 to 5). A guest cannot read a body's header, so this checks the bytes each
    /// method's row holds, as .NET 10 reports their parts: a fat header (ECMA-335 II.25.4.3) of flags,
    /// max stack, code size and local signature token, then the code. The local signatures are
    /// `StandAloneSig` 1, holding no locals, which `I.M`'s empty body asked for first, and 2, holding
    /// one `int`.
    let private assertMethodBodies (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.standAloneSigs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual [ [ 0x07uy ; 0x00uy ] ; [ 0x07uy ; 0x01uy ; 0x08uy ] ]

        // `CorILMethod_FatFormat`, with `CorILMethod_InitLocals` when the method zeroes its locals, and
        // the header's size of three words in the top nibble.
        let fat (initLocals : bool) (maxStack : byte) (code : byte list) (localSig : byte) : byte list =
            [ (if initLocals then 0x13uy else 0x03uy) ; 0x30uy ; maxStack ; 0x00uy ]
            @ [ byte code.Length ; 0x00uy ; 0x00uy ; 0x00uy ]
            @ [ localSig ; 0x00uy ; 0x00uy ; 0x11uy ]
            @ code

        EmitScope.methodDefs scope
        |> Seq.map (fun row -> row.Body |> Option.map List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                None
                Some (fat true 1uy [ 0x1Fuy ; 0x2Auy ; 0x2Auy ] 1uy)
                Some (fat true 1uy [ 0x1Duy ; 0x0Auy ; 0x06uy ; 0x2Auy ] 2uy)
                Some (fat false 2uy [ 0x02uy ; 0x03uy ; 0x58uy ; 0x0Auy ; 0x06uy ; 0x2Auy ] 2uy)
                Some (
                    fat
                        true
                        2uy
                        [
                            0x28uy
                            0x02uy
                            0x00uy
                            0x00uy
                            0x06uy
                            0x28uy
                            0x02uy
                            0x00uy
                            0x00uy
                            0x06uy
                            0x58uy
                            0x2Auy
                        ]
                        1uy
                )
            ]

    /// `TypeBuilderSetMethodILExceptions.cs` has created `T`, whose five methods' bodies have exception
    /// handlers. A guest cannot read a body's sections, so this reads each body back from the image of
    /// the module's scope and checks it against what .NET 10's `GetMethodBody` reports for the same
    /// method: code length, max stack, local signature, and each clause's kind, try and handler ranges,
    /// and catch type or filter offset. It also checks each section's format, small but for `Long`'s,
    /// whose try block is too long for a small clause, and `Finally`'s section whole: CoreCLR writes a
    /// finally clause's class token as `mdTypeRefNil`.
    let private assertExceptionSections (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write scope)
        use _ = pe

        // `InvalidOperationException` is the module's second TypeRef, after `object`.
        let invalidOperation = 0x01000002

        // Kind, try offset and length, handler offset and length, and the catch type token or the
        // filter offset.
        let expected =
            [
                21, 1, [ 0, 0, 11, 11, 8, invalidOperation ]
                15, 2, [ 2, 0, 7, 7, 6, 0 ]
                25, 1, [ 1, 0, 11, 15, 8, 11 ]
                31, 2, [ 4, 0, 11, 11, 3, 0 ; 0, 0, 19, 19, 10, invalidOperation ]
                321, 1, [ 0, 0, 311, 311, 8, invalidOperation ]
            ]

        for rid, (codeLength, maxStack, clauses) in Seq.indexed expected |> Seq.map (fun (i, e) -> i + 1, e) do
            let rva =
                (reader.GetMethodDefinition (
                    System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle rid
                ))
                    .RelativeVirtualAddress

            let block = System.Reflection.Metadata.PEReaderExtensions.GetMethodBody (pe, rva)

            block.GetILBytes().Length |> shouldEqual codeLength
            block.MaxStack |> shouldEqual maxStack

            System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken (
                System.Reflection.Metadata.StandaloneSignatureHandle.op_Implicit block.LocalSignature
                : System.Reflection.Metadata.EntityHandle
            )
            |> shouldEqual 0x11000001

            block.ExceptionRegions
            |> Seq.map (fun r ->
                let catchOrFilter =
                    match r.Kind with
                    | System.Reflection.Metadata.ExceptionRegionKind.Filter -> r.FilterOffset
                    | System.Reflection.Metadata.ExceptionRegionKind.Catch ->
                        System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken r.CatchType
                    | _ -> 0

                int r.Kind, r.TryOffset, r.TryLength, r.HandlerOffset, r.HandlerLength, catchOrFilter
            )
            |> List.ofSeq
            |> shouldEqual clauses

        let section (rid : int) : byte list =
            let body = (EmitScope.methodDefs scope).[rid - 1].Body.Value
            let codeLength = int (LittleEndianBytes.ToUInt32 (body.AsSpan().Slice (4, 4)))
            // The section starts at the first 4-byte boundary after the code.
            let start = 12 + ((codeLength + 3) &&& ~~~3)
            List.ofSeq body |> List.skip start

        // `CorILMethod_Sect_EHTable`, and `CorILMethod_Sect_FatFormat` for `Long`.
        [ 1..5 ]
        |> List.map (fun rid -> List.head (section rid))
        |> shouldEqual [ 0x01uy ; 0x01uy ; 0x01uy ; 0x01uy ; 0x41uy ]

        // A small section of one clause: kind, data size, two reserved bytes, then the flags, try offset,
        // try length, handler offset, handler length and class token.
        section 2
        |> shouldEqual
            [
                0x01uy
                0x10uy
                0x00uy
                0x00uy
                0x02uy
                0x00uy
                0x00uy
                0x00uy
                0x07uy
                0x07uy
                0x00uy
                0x06uy
                0x00uy
                0x00uy
                0x00uy
                0x01uy
            ]

    /// `TypeBuilderDefineField.cs` has defined four fields, of `Counter` (TypeDef 2), `Box` (3) and
    /// `Pair` (4). This checks each row's owner, name, flags and signature as .NET 10 reports them for the
    /// created fields: `Box.value` without the reserved `HasDefault` it was defined with, which the
    /// managed caller clears, and `Pair.value__` with the `RTSpecialName` and `SpecialName` the emitter
    /// adds.
    let private assertFieldRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.fields scope
        |> Seq.map (fun row ->
            row.Owner.Rid,
            EmitScope.stringAt row.Name scope,
            int row.Flags,
            EmitScope.blobAt row.Signature scope |> List.ofSeq
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, "count", 0x0011, [ 0x06uy ; 0x08uy ]
                3, "value", 0x0001, [ 0x06uy ; 0x0Auy ]
                4, "value__", 0x0606, [ 0x06uy ; 0x08uy ]
                4, "second", 0x0006, [ 0x06uy ; 0x0Euy ]
            ]

    /// `TypeBuilderDefineProperty.cs` has defined fourteen properties in module `Props`, of `A` (TypeDef 2), `B`
    /// (3), `D` (4), `C` (6), `Other` (9) and `Named` (8), and twelve accessors. This checks each Property row's
    /// owner, name, flags and signature, and each MethodSemantics row in the order added, as real .NET 10 reports
    /// the created properties; and, from the image, the PropertyMap in first-property order (`Other`'s before
    /// `Named`'s) and the PropertyPtr that `A`'s interleaved properties need, as CoreCLR's read-write metadata
    /// holds them (read from its source: no API shows them).
    let private assertPropertyRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Props, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Props is not loaded")

        let int32 = [ 0x08uy ; 0x00uy ; 0x08uy ]

        EmitScope.properties scope
        |> Seq.map (fun row ->
            row.Owner.Rid,
            EmitScope.stringAt row.Name scope,
            int row.Flags,
            EmitScope.blobAt row.Signature scope |> List.ofSeq
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, "P1", 0, int32
                3, "Q1", 0x0200, [ 0x08uy ; 0x00uy ; 0x0Euy ]
                2, "P2", 0, [ 0x28uy ; 0x00uy ; 0x0Auy ]
                2, "Dup", 0, int32
                2, "Dup", 0, int32
                2, "S", 0, int32
                2, "Item", 0, [ 0x08uy ; 0x02uy ; 0x08uy ; 0x08uy ; 0x0Euy ]
                2, "Self", 0, [ 0x08uy ; 0x01uy ; 0x12uy ; 0x08uy ; 0x12uy ; 0x0Cuy ]
                4, "X", 0, int32
                6, "V", 0, [ 0x08uy ; 0x00uy ; 0x13uy ; 0x00uy ]
                9, "O", 0, int32
                8, "First", 0, int32
                8, "", 0, int32
                8, "Last", 0, int32
            ]

        EmitScope.methodSemantics scope
        |> Seq.map (fun row ->
            let property =
                match row.Association with
                | HasSemantics.Property property -> property.Rid
                | HasSemantics.Event ev -> failwith $"Props defines no event, but an accessor names Event %d{ev.Rid}"

            int row.Semantics, row.Method.Rid, property
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, 1, 2
                1, 3, 1
                2, 2, 1
                2, 4, 3
                4, 7, 3
                2, 5, 3
                4, 6, 3
                4, 8, 3
                2, 9, 6
                2, 10, 7
                2, 13, 9
                2, 14, 10
            ]

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write scope)
        use _ = pe

        EmitScopeGen.mapRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.PropertyMap
        |> shouldEqual [ 2, 1 ; 3, 8 ; 4, 9 ; 6, 10 ; 9, 11 ; 8, 12 ]

        EmitScopeGen.pointerRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.PropertyPtr
        |> shouldEqual (Some [ 1 ; 3 ; 4 ; 5 ; 6 ; 7 ; 8 ; 2 ; 9 ; 10 ; 11 ; 12 ; 13 ; 14 ])

    /// `TypeBuilderDefineEvent.cs` has defined events in modules `Ref`, `Flags`, `Inter` and `S11`, among
    /// others. No API shows an Event row's event type, a dynamic module's EventMap or EventPtr, or the
    /// MethodSemantics rows in the order added, so this checks them as the guest's measured tokens imply:
    /// `Ref`'s Event rows, each with its owner (`A` is TypeDef 2, `G` 3 and `B` 4), name, flags and event type
    /// (TypeRef 2 is `Action`, 5 `EventHandler`; each TypeSpec RID is the one the guest's TypeSpec probes
    /// leave for it, the two `Action<int>` events sharing 10); `Flags`' flags column; `Inter`'s EventMap, in
    /// first-event order (`B`, `A`, `C`, `E`), and the EventPtr that `A`'s interleaved events need; and
    /// `S11`'s MethodSemantics rows, a property's and an event's of one RID interleaved.
    let private assertEventRows (state : IlMachineState) : unit =
        let scopeOf (name : string) =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                $"%s{name}, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith $"the guest's dynamic assembly %s{name} is not loaded")

        let rows (scope : EmitScope) =
            EmitScope.events scope
            |> Seq.map (fun row -> row.Owner.Rid, EmitScope.stringAt row.Name scope, int row.Flags, row.EventType)
            |> List.ofSeq

        let action = TypeDefOrRef.TypeRef (TypeRefRid 2)
        let typeSpec (rid : int) = TypeDefOrRef.TypeSpec (TypeSpecRid rid)

        rows (scopeOf "Ref")
        |> shouldEqual
            [
                2, "E0", 0, action
                2, "E1", 0, action
                2, "a", 0, action
                2, "ByRef", 0, typeSpec 2
                2, "Ptr", 0, typeSpec 4
                2, "Arr", 0, typeSpec 6
                2, "Open", 0, typeSpec 8
                2, "AI1", 0, typeSpec 10
                2, "AI2", 0, typeSpec 10
                3, "OfT", 0, typeSpec 12
                2, "OfA", 0, TypeDefOrRef.TypeDef (TypeDefRid 2)
                2, "OfG", 0, typeSpec 15
                2, "EH", 0, TypeDefOrRef.TypeRef (TypeRefRid 5)
                2, "E1", 0, action
                2, "Acc", 0, action
                4, "F", 0, action
            ]

        rows (scopeOf "Flags")
        |> List.map (fun (_, _, flags, _) -> flags)
        |> shouldEqual (
            [ for i in 0..15 -> if i = 10 then 0 else 1 <<< i ]
            @ List.replicate 16 0
            @ [ 0 ; 0x0200 ; 0xFBFF ; 0xFBFE ; 0xFBFF ; 0x0200 ; 0 ; 0xFBFE ; 0xFBFF ]
        )

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write (scopeOf "Inter"))
        use _ = pe

        EmitScopeGen.mapRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.EventMap
        |> shouldEqual [ 3, 1 ; 2, 3 ; 4, 7 ; 6, 10 ]

        EmitScopeGen.pointerRows pe reader System.Reflection.Metadata.Ecma335.TableIndex.EventPtr
        |> shouldEqual (Some [ 1 ; 5 ; 2 ; 4 ; 6 ; 8 ; 3 ; 7 ; 10 ; 9 ; 11 ])

        EmitScope.methodSemantics (scopeOf "S11")
        |> Seq.map (fun row ->
            let association =
                match row.Association with
                | HasSemantics.Property property -> "Property", property.Rid
                | HasSemantics.Event ev -> "Event", ev.Rid

            int row.Semantics, row.Method.Rid, association
        )
        |> List.ofSeq
        |> shouldEqual
            [
                2, 1, ("Property", 1)
                8, 2, ("Event", 1)
                4, 3, ("Property", 1)
                16, 4, ("Event", 1)
                4, 5, ("Event", 1)
                1, 6, ("Property", 1)
                8, 7, ("Event", 1)
                2, 8, ("Property", 1)
                4, 9, ("Event", 1)
                32, 10, ("Event", 1)
                32, 11, ("Event", 1)
            ]

    /// A scope's Param rows in RID order, each its method's RID, its Sequence, its Flags and its name; and, from
    /// the image, the `ParamPtr` table, if it has one.
    let private paramRowsOf (scope : EmitScope) : (int * int * int * string) list * int list option =
        let rows =
            EmitScope.parameters scope
            |> Seq.map (fun row -> row.Owner.Rid, int row.Sequence, int row.Flags, EmitScope.stringAt row.Name scope)
            |> List.ofSeq

        let pe, reader = EmitScopeGen.readImage (EmitScopeImage.write scope)
        use _ = pe
        rows, EmitScopeGen.paramPtrRows pe reader

    /// `TypeBuilderDefineParameter.cs` has defined parameters in modules `Order`, `Dup` and
    /// `DirectTableThenSlide`. This checks each module's Param rows, which are CoreCLR's in CoreCLR's RID order,
    /// duplicates included; and, from the image, each `ParamPtr` table, which lists every method's rows by
    /// Sequence with ties in RID order, as CoreCLR's read-write metadata holds it (read from its source: no API
    /// shows it). Reflection cannot see a slide, so this is what checks one.
    let private assertParamRows (state : IlMachineState) : unit =
        paramRowsOf (dynamicScopeNamed state "Order")
        |> shouldEqual (
            [
                1, 3, 0, "c"
                1, 1, 0, "a"
                1, 0, 0, "ret"
                1, 2, 0, "b"
                3, 1, 0, "w"
                2, 1, 0, "x"
                4, 1, 0, "z"
                2, 2, 0, "y"
                4, 0, 0, "qret"
            ],
            Some [ 3 ; 2 ; 4 ; 1 ; 6 ; 8 ; 5 ; 9 ; 7 ]
        )

        paramRowsOf (dynamicScopeNamed state "Dup")
        |> shouldEqual (
            [
                1, 1, 0x0002, "first"
                1, 1, 0x0001, "second"
                2, 0, 0, "r1"
                2, 0, 0, "r2"
                3, 1, 0, "x"
                3, 1, 0, "y"
                3, 1, 0, "z"
                4, 2, 0, "b1"
                4, 1, 0, "a"
                4, 2, 0, "b2"
                5, 1, 0, "a"
                5, 0, 0, "r"
                5, 1, 0, "b"
            ],
            Some [ 1 ; 2 ; 3 ; 4 ; 5 ; 6 ; 7 ; 9 ; 8 ; 10 ; 12 ; 11 ; 13 ]
        )

        paramRowsOf (dynamicScopeNamed state "DirectTableThenSlide")
        |> shouldEqual (
            [
                3, 1, 0, "z"
                1, 2, 0, "b"
                1, 1, 0, "a"
                2, 2, 0, "d"
                2, 1, 0, "c"
                2, 0, 0, "r"
                3, 0, 0, "zr"
            ],
            Some [ 3 ; 2 ; 6 ; 5 ; 4 ; 7 ; 1 ]
        )

    /// `TypeBuilderCustomAttributes.cs` has defined custom attributes in modules `Order` and `Parents`. This checks the
    /// rows no reflection API shows. `Order`: every row in RID order (its owner's token, its constructor and its blob),
    /// interleaved over `A` (TypeDef 2), `B` (TypeDef 3) and the assembly, as CoreCLR hands out the tokens; and the index
    /// of the image, which gives each owner its rows in RID order. `Parents`: each row's owner and constructor tokens as
    /// SRM reads them from the image, so that a swapped tag is seen without reflection.
    let private assertCustomAttributeRows (state : IlMachineState) : unit =
        let order = dynamicScopeNamed state "Order"

        // `MultiInhAttribute(int)`'s blob: the prolog, the argument, and no named arguments.
        let multi (n : int) : byte list =
            [
                1uy
                0uy
                byte n
                byte (n >>> 8)
                byte (n >>> 16)
                byte (n >>> 24)
                0uy
                0uy
            ]

        let expected =
            [
                for i in 0..29 do
                    yield (if i % 3 = 0 then 0x02000002 else 0x02000003), multi i

                    if i = 12 then
                        yield 0x20000001, multi 112
                yield 0x02000003, multi 998
                yield 0x20000001, multi 999
            ]

        let constructor = MethodDefOrRef.MemberRef (EmitScope.tryMemberRefRid 1 order).Value

        EmitScope.customAttributes order
        |> Seq.map (fun row -> row.Parent.Token, row.Constructor, List.ofSeq (EmitScope.blobAt row.Value order))
        |> List.ofSeq
        |> shouldEqual (expected |> List.map (fun (owner, blob) -> owner, constructor, blob))

        use dumped =
            Assembly.read
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance
                (Some "Order.dll")
                (new MemoryStream (EmitScopeImage.write order))

        for owner in [ 0x02000002 ; 0x02000003 ; 0x20000001 ] do
            List.ofSeq dumped.CustomAttributesByParentToken.[owner]
            |> shouldEqual
                [
                    for i, (o, _) in List.indexed expected do
                        if o = owner then
                            yield 0x0C000000 ||| (i + 1)
                ]

        let pe, reader =
            EmitScopeGen.readImage (EmitScopeImage.write (dynamicScopeNamed state "Parents"))

        use _ = pe

        [
            for i in
                1 .. System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount (
                    reader,
                    System.Reflection.Metadata.Ecma335.TableIndex.CustomAttribute
                ) do
                let row =
                    reader.GetCustomAttribute (
                        System.Reflection.Metadata.Ecma335.MetadataTokens.CustomAttributeHandle i
                    )

                yield EmitScopeGen.token row.Parent, EmitScopeGen.token row.Constructor
        ]
        |> shouldEqual
            [
                // `M2`'s generic parameter, written when `DefineConstructor` tokenises `M2`.
                0x2A000001, 0x0A000001
                0x20000001, 0x0A000001
                0x02000002, 0x0A000001
                0x00000001, 0x0A000001
                0x06000001, 0x0A000001
                0x04000001, 0x0A000001
                0x02000002, 0x0A000001
                0x06000003, 0x0A000001
                0x17000001, 0x0A000001
                0x14000001, 0x0A000001
                0x08000001, 0x0A000001
                0x20000001, 0x0A000001
                0x02000002, 0x0A000001
                // `DebuggableAttribute` on the module.
                0x00000001, 0x0A000002
                // `G`'s generic parameter, written when `G` is created.
                0x2A000002, 0x0A000001
            ]

    /// `TypeBuilderPseudoAttributeFlags.cs` has applied flag pseudo-attributes in modules `Matrix`, `Order` and
    /// `GenParam`. This checks that each flag is in its owner's row of the scope, and that neither a flag nor a refusal
    /// consumed a CustomAttribute row: `Matrix`'s and `Order`'s rows are exactly the guest's ordinary attributes, in RID
    /// order, and `GenParam` has none, since its types' bakes threw at a generic parameter's pseudo-attribute before
    /// the ordinary attribute queued after it.
    let private assertPseudoAttributeFlagRows (state : IlMachineState) : unit =
        // `TagAttribute(string)`'s blob: the prolog, the string, and no named arguments.
        let tag (value : string) : byte list =
            [ 1uy ; 0uy ; byte value.Length ]
            @ List.ofArray (Text.Encoding.UTF8.GetBytes value)
            @ [ 0uy ; 0uy ]

        let rows (scope : EmitScope) =
            EmitScope.customAttributes scope
            |> Seq.map (fun row -> row.Parent.Token, List.ofSeq (EmitScope.blobAt row.Value scope))
            |> List.ofSeq

        let typeNamed (scope : EmitScope) (name : string) : TypeDefRid =
            EmitScope.typeDefs scope
            |> Seq.findIndex (fun row -> EmitScope.stringAt row.Name scope = name)
            |> fun i -> TypeDefRid (i + 1)

        // Each of a type's rows that a flag pseudo-attribute can own, with its flags column (and a method's
        // implementation flags): the type, `M` and its implementation flags, the constructor and its implementation
        // flags, `M`'s parameter `x`, its return parameter, the field, the property and the event.
        let flagsOf (scope : EmitScope) (typeDef : TypeDefRid) : int list =
            let methodNamed (name : string) : int * MethodDefRow =
                EmitScope.methodDefs scope
                |> Seq.indexed
                |> Seq.find (fun (_, row) -> row.Owner = typeDef && EmitScope.stringAt row.Name scope = name)
                |> fun (i, row) -> i + 1, row

            let m, mRow = methodNamed "M"
            let _, ctor = methodNamed ".ctor"

            let param (sequence : uint16) : int =
                EmitScope.parameters scope
                |> Seq.find (fun row -> row.Owner.Rid = m && row.Sequence = sequence)
                |> fun row -> int row.Flags

            let owned (rows : seq<TypeDefRid * int>) : int =
                rows |> Seq.filter (fun (owner, _) -> owner = typeDef) |> Seq.exactlyOne |> snd

            [
                int (EmitScope.typeDefs scope).[typeDef.Rid - 1].Flags
                int mRow.Flags
                int mRow.ImplFlags
                int ctor.Flags
                int ctor.ImplFlags
                param 1us
                param 0us
                owned (EmitScope.fields scope |> Seq.map (fun row -> row.Owner, int row.Flags))
                owned (EmitScope.properties scope |> Seq.map (fun row -> row.Owner, int row.Flags))
                owned (EmitScope.events scope |> Seq.map (fun row -> row.Owner, int row.Flags))
            ]

        let matrix = dynamicScopeNamed state "Matrix"

        let expected =
            [
                "SerializableAttribute", [ 0x2001 ; 0x16 ; 0 ; 0x1806 ; 0 ; 0 ; 0 ; 0x06 ; 0 ; 0 ]
                "NonSerializedAttribute", [ 0x0001 ; 0x16 ; 0 ; 0x1806 ; 0 ; 0 ; 0 ; 0x86 ; 0 ; 0 ]
                "SpecialNameAttribute", [ 0x0401 ; 0x816 ; 0 ; 0x1806 ; 0 ; 0 ; 0 ; 0x206 ; 0x200 ; 0x200 ]
                "InAttribute", [ 0x0001 ; 0x16 ; 0 ; 0x1806 ; 0 ; 0x01 ; 0x01 ; 0x06 ; 0 ; 0 ]
                "OutAttribute", [ 0x0001 ; 0x16 ; 0 ; 0x1806 ; 0 ; 0x02 ; 0x02 ; 0x06 ; 0 ; 0 ]
                "OptionalAttribute", [ 0x0001 ; 0x16 ; 0 ; 0x1806 ; 0 ; 0x10 ; 0x10 ; 0x06 ; 0 ; 0 ]
                "PreserveSigAttribute", [ 0x0001 ; 0x16 ; 0x80 ; 0x1806 ; 0x80 ; 0 ; 0 ; 0x06 ; 0 ; 0 ]
            ]

        for name, flags in expected do
            flagsOf matrix (typeNamed matrix name) |> shouldEqual flags

        rows matrix
        |> shouldEqual
            [
                for name, _ in expected do
                    yield 0x02000000 ||| (typeNamed matrix name).Rid, tag $"after %s{name}"
            ]

        let order = dynamicScopeNamed state "Order"
        let t = typeNamed order "T"

        flagsOf order t
        |> shouldEqual [ 0x2001 ; 0x16 ; 0 ; 0x1806 ; 0 ; 0x10 ; 0 ; 0x06 ; 0 ; 0 ]

        rows order
        |> shouldEqual [ for value in [ "a" ; "b" ; "c" ; "d" ] -> 0x02000000 ||| t.Rid, tag value ]

        rows (dynamicScopeNamed state "GenParam") |> shouldEqual []

    /// <summary>
    /// <c>TypeBuilderValidatedPseudoAttributes.cs</c> has applied the six pseudo-attributes that the emitter validates
    /// and keeps. This checks every CustomAttribute row of its modules <c>Targets0</c> to <c>Targets7</c>,
    /// <c>Values</c>, <c>Assembly0</c> to <c>Assembly12</c>, <c>Order</c> and <c>GenParam</c>, in RID order, by its
    /// owner, its attribute type's name and its blob: each kept row as given, including those real .NET cannot read
    /// back, and no row, nor any token, for a refused one.
    /// </summary>
    let private assertValidatedPseudoAttributeRows (state : IlMachineState) : unit =
        let hex (text : string) : byte list =
            text.Split (' ', StringSplitOptions.RemoveEmptyEntries)
            |> Seq.map (fun b -> Convert.ToByte (b, 16))
            |> List.ofSeq

        let tag (value : string) : byte list =
            [ 1uy ; 0uy ; byte value.Length ]
            @ List.ofArray (Text.Encoding.UTF8.GetBytes value)
            @ [ 0uy ; 0uy ]

        let guidText = "01234567-89ab-cdef-0123-456789abcdef"

        let ascii (text : string) : byte list =
            List.ofArray (Text.Encoding.ASCII.GetBytes text)
        // A blob holding one GUID-like string with a one-byte length, then `tail`.
        let guid (text : string) (tail : byte list) : byte list =
            [ 1uy ; 0uy ; byte text.Length ] @ ascii text @ tail

        // Each row as its owner's token, its attribute type's name (read through the MemberRef's TypeRef) and its blob.
        let rows (scope : EmitScope) : (int * string * byte list) list =
            EmitScope.customAttributes scope
            |> Seq.map (fun row ->
                let name =
                    match row.Constructor with
                    | MethodDefOrRef.MemberRef rid ->
                        match (EmitScope.memberRefs scope).[rid.Rid - 1].Parent with
                        | MemberRefParent.TypeRef typeRef ->
                            EmitScope.stringAt (EmitScope.typeRefs scope).[typeRef.Rid - 1].Name scope
                        | parent -> failwith $"the guest's attributes are all CoreLib's or its own, not on %A{parent}"
                    | MethodDefOrRef.MethodDef rid ->
                        let owner = (EmitScope.methodDefs scope).[rid.Rid - 1].Owner
                        EmitScope.stringAt (EmitScope.typeDefs scope).[owner.Rid - 1].Name scope

                row.Parent.Token, name, List.ofSeq (EmitScope.blobAt row.Value scope)
            )
            |> List.ofSeq

        let typeToken (scope : EmitScope) (name : string) : int =
            EmitScope.typeDefs scope
            |> Seq.findIndex (fun row -> EmitScope.stringAt row.Name scope = name)
            |> fun i -> 0x02000000 ||| (i + 1)

        let classInterface = "ClassInterfaceAttribute"
        let interfaceType = "InterfaceTypeAttribute"
        let guidAttribute = "GuidAttribute"
        let typeLibVersion = "TypeLibVersionAttribute"

        // Each constructor's well-formed blob, and the owners that accept it among the assembly, the module and the
        // type, in that order; no other owner accepts any.
        let targets =
            [
                classInterface, hex "01 00 01 00 00 00", [ "assembly" ; "type" ]
                classInterface, hex "01 00 01 00 00 00 00 00", [ "assembly" ; "type" ]
                interfaceType, hex "01 00 01 00 00 00", [ "type" ]
                interfaceType, hex "01 00 01 00 00 00 00 00", [ "type" ]
                guidAttribute, guid guidText [ 0uy ; 0uy ], [ "assembly" ; "module" ; "type" ]
                typeLibVersion, hex "01 00 01 00 00 00 02 00 00 00 00 00", [ "assembly" ]
                "ComCompatibleVersionAttribute",
                hex "01 00 01 00 00 00 02 00 00 00 03 00 00 00 04 00 00 00 00 00",
                [ "assembly" ]
                "AllowPartiallyTrustedCallersAttribute", hex "01 00 00 00", [ "assembly" ]
            ]

        for c, (name, blob, owners) in List.indexed targets do
            let scope = dynamicScopeNamed state $"Targets%d{c}"
            let t = typeToken scope "T"

            rows scope
            |> shouldEqual (
                [
                    for owner in owners do
                        let token =
                            match owner with
                            | "assembly" -> 0x20000001
                            | "module" -> 0x00000001
                            | _ -> t

                        yield token, name, blob
                ]
                @ [ t, "TagAttribute", tag "after" ]
            )

        // The kept rows of the guest's `TypeRows`, each on its own type `V{index}`; every other row was refused.
        let values =
            [
                0, classInterface, hex "01 00 00 00 00 00 00 00"
                1, classInterface, hex "01 00 02 00 00 00 00 00"
                9, classInterface, hex "01 00 01 00 00 00"
                10, classInterface, hex "01 00 01 00 00 00 01 00 54 08 03 46 6F 6F 01 00 00 00"
                13, interfaceType, hex "01 00 00 00 00 00 00 00"
                14, interfaceType, hex "01 00 03 00 00 00 00 00"
                24, classInterface, hex "01 00 01 00 FF FF"
                25, classInterface, hex "01 00 01 00 00 80"
                26, classInterface, hex "01 00 01 00 FF FF DE AD"
                28, classInterface, hex "01 00 01 00 00"
                29, classInterface, hex "01 00 01 00 FF"
                33, classInterface, hex "01 00 01 00 00 00 DE AD BE EF"
                36, classInterface, hex "01 00 01 00"
                39, guidAttribute, guid guidText []
                40, guidAttribute, guid (guidText.ToUpperInvariant ()) [ 0uy ; 0uy ]
                41, guidAttribute, guid "01234567-89AB-cdef-0123-456789ABcdef" [ 0uy ; 0uy ]
                42, guidAttribute, [ 1uy ; 0uy ; 0x80uy ; 36uy ] @ ascii guidText @ [ 0uy ; 0uy ]
                43, guidAttribute, [ 1uy ; 0uy ; 0xC0uy ; 0uy ; 0uy ; 36uy ] @ ascii guidText @ [ 0uy ; 0uy ]
                44, guidAttribute, guid guidText [ 0xFFuy ; 0xFFuy ]
                46, guidAttribute, guid guidText [ 7uy ]
            ]

        let valuesScope = dynamicScopeNamed state "Values"

        rows valuesScope
        |> shouldEqual [ for i, name, blob in values -> typeToken valuesScope $"V%d{i}", name, blob ]

        // The guest's `AssemblyRows`: each kept one alone on its own assembly.
        let assemblies =
            [
                Some (classInterface, hex "01 00 02 00 00 00 00 00")
                None
                None
                None
                None
                Some ("AllowPartiallyTrustedCallersAttribute", hex "FF FF")
                Some ("AllowPartiallyTrustedCallersAttribute", [])
                Some (typeLibVersion, hex "01 00 01 00 00 00 02 00 00 00")
                Some (typeLibVersion, hex "01 00 01 00 00 00 02 00 00 00 FF FF")
                None
                Some (typeLibVersion, hex "01 00 00 00 00 00 00 00 00 00")
                None
                None
            ]

        for i, kept in List.indexed assemblies do
            rows (dynamicScopeNamed state $"Assembly%d{i}")
            |> shouldEqual
                [
                    match kept with
                    | Some (name, blob) -> yield 0x20000001, name, blob
                    | None -> ()
                ]

        let order = dynamicScopeNamed state "Order"
        let t = typeToken order "T"
        let classInterfaceOne = hex "01 00 01 00 00 00 00 00"

        rows order
        |> shouldEqual
            [
                t, "TagAttribute", tag "a"
                t, classInterface, classInterfaceOne
                t, "TagAttribute", tag "b"
                t, "TagAttribute", tag "c"
                t, classInterface, classInterfaceOne
                t, "TagAttribute", tag "d"
            ]

        rows (dynamicScopeNamed state "GenParam") |> shouldEqual []

    /// `ModuleBuilderStringConstant.cs` has asked for six strings, `"hello"` twice. This checks the
    /// module's `#US` entries, each as its UTF-16 code units and its final byte: the space the heap
    /// starts with, whose final byte is 0, then each distinct string once, in the order asked for, with
    /// a final byte of 1.
    let private assertUserStrings (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.userStrings scope
        |> Seq.map (fun entry ->
            let units =
                [|
                    for i in 0..2 .. entry.Length - 2 -> char (int entry.[i] ||| (int entry.[i + 1] <<< 8))
                |]

            System.String units, entry.[entry.Length - 1]
        )
        |> List.ofSeq
        |> shouldEqual
            [
                " ", 0uy
                "hello", 1uy
                "", 1uy
                // A lone surrogate, which an F# literal cannot spell.
                string (char 0xD800), 1uy
                System.String ('y', 8200), 1uy
                " ", 1uy
            ]

    /// `TypeBuilderAddInterfaceImpl.cs` has defined `IDynamic` (TypeDef 2), `Both` (3) and `Added` (4),
    /// whose `IMarker` is TypeRef 1 and whose parent `object` is TypeRef 2 (measured on .NET 10:
    /// `DefineType` asks for the interfaces' tokens before the parent's). A guest cannot read an
    /// `InterfaceImpl` row, so this checks the rows the scope ends with, in the order they were added:
    /// `Both`'s two from `DefineType`, which does not look for a duplicate, then `Added`'s two from
    /// `AddInterfaceImplementation`, which does, so neither repeated call adds one.
    let private assertInterfaceImplRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.interfaceImpls scope
        |> Seq.map (fun row -> row.Class.Rid, row.Interface)
        |> List.ofSeq
        |> shouldEqual
            [
                3, TypeDefOrRef.TypeRef (TypeRefRid 1)
                3, TypeDefOrRef.TypeRef (TypeRefRid 1)
                4, TypeDefOrRef.TypeRef (TypeRefRid 1)
                4, TypeDefOrRef.TypeDef (TypeDefRid 2)
            ]

    /// `ModuleBuilderTypeSpec.cs` has named `List<int>` twice and `Dictionary<string, int>` once. This
    /// checks the module's TypeSpec rows, as .NET 10 reports their signatures: each instantiation once,
    /// naming its generic type by the TypeRef the module has for it (`List`1` is TypeRef 2 and
    /// `Dictionary`2` TypeRef 3, after `object`).
    let private assertTypeSpecRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                "System", "Object"
                "System.Collections.Generic", "List`1"
                "System.Collections.Generic", "Dictionary`2"
            ]

        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                [ 0x15uy ; 0x12uy ; 0x09uy ; 0x01uy ; 0x08uy ]
                [ 0x15uy ; 0x12uy ; 0x0Duy ; 0x02uy ; 0x0Euy ; 0x08uy ]
            ]

    /// `ModuleBuilderMemberRefFromSignature.cs` has named three members of `List<int>`, `Add` twice. This
    /// checks the module's MemberRef rows as .NET 10 reports them: each member once, its parent the one
    /// TypeSpec, `List<int>`, and its signature built from the generic definition (`Add` takes `!0`).
    let private assertMemberRefsOfTypeSpec (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual [ [ 0x15uy ; 0x12uy ; 0x09uy ; 0x01uy ; 0x08uy ] ]

        let listOfInt = MemberRefParent.TypeSpec (EmitScope.tryTypeSpecRid 1 scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, EmitScope.blobAt row.Signature scope |> List.ofSeq
        )
        |> List.ofSeq
        |> shouldEqual
            [
                listOfInt, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                listOfInt, "Add", [ 0x20uy ; 0x01uy ; 0x01uy ; 0x13uy ; 0x00uy ]
                listOfInt, "get_Count", [ 0x20uy ; 0x00uy ; 0x08uy ]
            ]

    /// `ModuleBuilderDefineMethodSpec.cs` has called `Array.IndexOf<int>`, `Array.Empty<int>` twice,
    /// `Array.Empty<string>` and `List<int>.ConvertAll<long>`. This checks the module's MemberRef and
    /// MethodSpec rows as .NET 10 reports them: a MemberRef to each generic method definition, once,
    /// whose parent is `Array`'s TypeRef (3) or `List<int>`'s TypeSpec and whose signature is the
    /// definition's; then a MethodSpec for each distinct instantiation, `Empty<int>` once. .NET 10's
    /// reflection gives no MethodSpec's blob, only its parent and, through `ResolveMethod`, its type
    /// arguments; the bytes here are those `SignatureHelper.GetMethodSpecSigHelper` writes for them.
    let private assertMethodSpecRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                "System", "Object"
                "System", "Int32"
                "System", "Array"
                "System.Collections.Generic", "List`1"
                "System", "Converter`2"
            ]

        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual [ [ 0x15uy ; 0x12uy ; 0x11uy ; 0x01uy ; 0x08uy ] ]

        let array = MemberRefParent.TypeRef (EmitScope.tryTypeRefRid 3 scope).Value
        let listOfInt = MemberRefParent.TypeSpec (EmitScope.tryTypeSpecRid 1 scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, EmitScope.blobAt row.Signature scope |> List.ofSeq
        )
        |> List.ofSeq
        |> shouldEqual
            [
                array,
                "IndexOf",
                [
                    0x10uy
                    0x01uy
                    0x02uy
                    0x08uy
                    0x1Duy
                    0x1Euy
                    0x00uy
                    0x1Euy
                    0x00uy
                ]
                array, "Empty", [ 0x10uy ; 0x01uy ; 0x00uy ; 0x1Duy ; 0x1Euy ; 0x00uy ]
                listOfInt,
                "ConvertAll",
                [
                    0x30uy
                    0x01uy
                    0x01uy
                    0x15uy
                    0x12uy
                    0x11uy
                    0x01uy
                    0x1Euy
                    0x00uy
                    0x15uy
                    0x12uy
                    0x15uy
                    0x02uy
                    0x13uy
                    0x00uy
                    0x1Euy
                    0x00uy
                ]
            ]

        let memberRef (rid : int) =
            MethodDefOrRef.MemberRef (EmitScope.tryMemberRefRid rid scope).Value

        EmitScope.methodSpecs scope
        |> Seq.map (fun row -> row.Method, EmitScope.blobAt row.Instantiation scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                memberRef 1, [ 0x0Auy ; 0x01uy ; 0x08uy ]
                memberRef 2, [ 0x0Auy ; 0x01uy ; 0x08uy ]
                memberRef 2, [ 0x0Auy ; 0x01uy ; 0x0Euy ]
                memberRef 3, [ 0x0Auy ; 0x01uy ; 0x0Auy ]
            ]

    /// `ModuleBuilderMemberRefOfOwnGenericType.cs` has called `C<int>.M<long>` and `C<int>.Id`, of its own generic
    /// type `C<T>` (TypeDef 2), from `User.Before` through `TypeBuilder.GetMethod` before `C` was created, and from
    /// `After.A` through the created `C<int>`'s `MethodInfo`s. This checks the rows as .NET 10 reports them: one
    /// TypeSpec, `C<int>` naming `C` by its TypeDef; a MemberRef under it for each method, with the generic
    /// definition's signature; a MethodSpec for `M<long>` under `M`'s MemberRef; no TypeRef but `object`; and both
    /// bodies naming the same rows, so `A` found each row `Before` added. The operands are read from the bodies,
    /// since the guest cannot see them, and resolving a token cannot tell which body named it. .NET 10's reflection
    /// gives no MethodSpec's blob; the bytes here are those `SignatureHelper.GetMethodSpecSigHelper` writes.
    let private assertOwnGenericTypeMemberRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System", "Object" ]

        EmitScope.typeDefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "<Module>" ; "C" ; "User" ; "After" ]

        // GENERICINST, CLASS `C` (TypeDef 2 as a TypeDefOrRef coded index), one argument: I4.
        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual [ [ 0x15uy ; 0x12uy ; 0x08uy ; 0x01uy ; 0x08uy ] ]

        let cOfInt = MemberRefParent.TypeSpec (EmitScope.tryTypeSpecRid 1 scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, EmitScope.blobAt row.Signature scope |> List.ofSeq
        )
        |> List.ofSeq
        |> shouldEqual
            [
                // GENERIC, one type parameter, two parameters; MVAR 0 returned; VAR 0 and MVAR 0 taken.
                cOfInt,
                "M",
                [
                    0x10uy
                    0x01uy
                    0x02uy
                    0x1Euy
                    0x00uy
                    0x13uy
                    0x00uy
                    0x1Euy
                    0x00uy
                ]
                // DEFAULT, one parameter; VAR 0 returned and taken.
                cOfInt, "Id", [ 0x00uy ; 0x01uy ; 0x13uy ; 0x00uy ; 0x13uy ; 0x00uy ]
            ]

        // GENERICINST, one argument: I8.
        EmitScope.methodSpecs scope
        |> Seq.map (fun row -> row.Method, EmitScope.blobAt row.Instantiation scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                MethodDefOrRef.MemberRef (EmitScope.tryMemberRefRid 1 scope).Value, [ 0x0Auy ; 0x01uy ; 0x0Auy ]
            ]

        // The token operands of the method `name` of the type `typeName`, read from the IL the guest emitted.
        let operands (typeName : string) (name : string) : int list =
            let owner =
                EmitScope.typeDefs scope
                |> Seq.findIndex (fun row -> EmitScope.stringAt row.Name scope = typeName)
                |> fun index -> index + 1

            let body =
                EmitScope.methodDefs scope
                |> Seq.filter (fun row -> row.Owner.Rid = owner && EmitScope.stringAt row.Name scope = name)
                |> Seq.exactlyOne
                |> fun row -> row.Body.Value

            // A tiny header holds the code's length in its top six bits; a fat one is 12 bytes, with the length at 4.
            let code =
                match body.[0] &&& 0x03uy with
                | 0x02uy -> body.AsSpan().Slice(1, int body.[0] >>> 2).ToArray ()
                | 0x03uy ->
                    body.AsSpan().Slice(12, int (LittleEndianBytes.ToUInt32 (body.AsSpan().Slice (4, 4)))).ToArray ()
                | other -> failwith $"%s{typeName}.%s{name}'s body has no method header (0x%02x{other})"

            let rec scan (at : int) (found : int list) : int list =
                if at = code.Length then
                    List.rev found
                else
                    match code.[at] with
                    // ldc.i4.m1 to ldc.i4.8, add, conv.i4, ret
                    | op when op >= 0x15uy && op <= 0x1Euy -> scan (at + 1) found
                    | 0x58uy
                    | 0x69uy
                    | 0x2Auy -> scan (at + 1) found
                    // ldc.i4.s, ldc.i4, ldc.i8
                    | 0x1Fuy -> scan (at + 2) found
                    | 0x20uy -> scan (at + 5) found
                    | 0x21uy -> scan (at + 9) found
                    | 0x28uy -> scan (at + 5) (LittleEndianBytes.ToInt32 (code, at + 1) :: found)
                    | op ->
                        failwith
                            $"%s{typeName}.%s{name} holds the opcode 0x%02x{op} at %d{at}, which the guest does not emit"

            scan 0 []

        // `call M<long>` is MethodSpec 1 and `call Id` MemberRef 2, in both bodies.
        operands "User" "Before" |> shouldEqual [ 0x2B000001 ; 0x0A000002 ]
        operands "After" "A" |> shouldEqual [ 0x2B000001 ; 0x0A000002 ]

    /// `ModuleBuilderMemberRefTranslatedSignature.cs` has asked for references to four CoreLib methods
    /// whose signatures name CoreLib types, and for two of those types. A guest cannot read a TypeRef's
    /// scope or a member reference's signature, so this checks the rows its dynamic module's scope ends
    /// with, as .NET 10 reports them: each TypeRef a translated signature names is scoped by CoreLib's
    /// AssemblyRef, or by the TypeRef of the type enclosing it, and is the row `GetTypeRef` gives the
    /// parent or the type when it asks first or later.
    let private assertTranslatedSignatureRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System.Private.CoreLib" ]

        let coreLib =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 1 scope).Value

        let typeRef (rid : int) =
            (EmitScope.tryTypeRefRid rid scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual
            [
                coreLib, "System", "Type"
                coreLib, "System", "Guid"
                coreLib, "System", "Environment"
                ResolutionScope.TypeRef (typeRef 3), "", "SpecialFolder"
                coreLib, "System", "String"
                coreLib, "System.Collections.Generic", "IEnumerable`1"
            ]

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                MemberRefParent.TypeRef (typeRef 1), "GetType", [ 0x00uy ; 0x01uy ; 0x12uy ; 0x05uy ; 0x0Euy ]
                MemberRefParent.TypeRef (typeRef 2), "Parse", [ 0x00uy ; 0x01uy ; 0x11uy ; 0x09uy ; 0x0Euy ]
                MemberRefParent.TypeRef (typeRef 3), "GetFolderPath", [ 0x00uy ; 0x01uy ; 0x0Euy ; 0x11uy ; 0x11uy ]
                MemberRefParent.TypeRef (typeRef 5),
                "Join",
                [
                    0x00uy
                    0x02uy
                    0x0Euy
                    0x0Euy
                    0x15uy
                    0x12uy
                    0x19uy
                    0x01uy
                    0x0Euy
                ]
            ]

    /// `ModuleBuilderMemberRefTranslatedTypeRef.cs` has asked for references to methods of System.Console
    /// and System.Linq, whose signatures name types of other assemblies by TypeRef, and for
    /// `typeof(TextWriter)`. A guest cannot read a TypeRef's scope or an AssemblyRef's hash, so this
    /// checks the rows its dynamic module's scope ends with, as .NET 10 reports them: the translation
    /// copies each source TypeRef's AssemblyRef (System.Runtime, System.Collections), with its empty hash,
    /// so `SetOut`'s `TextWriter` is not `GetTypeRef`'s, which is scoped by System.Private.CoreLib.
    let private assertTranslatedTypeRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.HashValue scope))
        |> List.ofSeq
        |> shouldEqual
            [
                "System.Console", []
                "System.Runtime", []
                "System.Private.CoreLib", []
                "System.Linq", []
                "System.Collections", []
            ]

        let assemblyRef (rid : int) =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid rid scope).Value

        let typeRef (rid : int) =
            (EmitScope.tryTypeRefRid rid scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual
            [
                assemblyRef 1, "System", "Console"
                assemblyRef 2, "System.IO", "TextWriter"
                assemblyRef 3, "System.IO", "TextWriter"
                assemblyRef 4, "System.Linq", "Enumerable"
                assemblyRef 5, "System.Collections.Generic", "List`1"
                assemblyRef 2, "System.Collections.Generic", "IEnumerable`1"
            ]

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                MemberRefParent.TypeRef (typeRef 1), "SetOut", [ 0x00uy ; 0x01uy ; 0x01uy ; 0x12uy ; 0x09uy ]
                MemberRefParent.TypeRef (typeRef 1), "SetError", [ 0x00uy ; 0x01uy ; 0x01uy ; 0x12uy ; 0x09uy ]
                MemberRefParent.TypeRef (typeRef 4),
                "ToList",
                [
                    0x10uy
                    0x01uy
                    0x01uy
                    0x15uy
                    0x12uy
                    0x15uy
                    0x01uy
                    0x1Euy
                    0x00uy
                    0x15uy
                    0x12uy
                    0x19uy
                    0x01uy
                    0x1Euy
                    0x00uy
                ]
            ]

    /// `ModuleBuilderMemberRefOfFieldInfo.cs` has referred to `String.Empty`, `Type.EmptyTypes`,
    /// `Regex.InfiniteMatchTimeout` and `ValueTuple<int,int>.Item1`. A guest cannot read a member
    /// reference's parent or signature, or a TypeRef's scope, so this checks the rows its dynamic
    /// module's scope ends with, as .NET 10 reports them: each field's signature translated into the
    /// module, `TimeSpan` through a copy of System.Text.RegularExpressions' reference to System.Runtime,
    /// and `Item1` a member of the instantiation's TypeSpec.
    let private assertFieldRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                "System.Private.CoreLib"
                "System.Text.RegularExpressions"
                "System.Runtime"
            ]

        let assemblyRef (rid : int) =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid rid scope).Value

        let typeRef (rid : int) =
            (EmitScope.tryTypeRefRid rid scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual
            [
                assemblyRef 1, "System", "Object"
                assemblyRef 1, "System", "String"
                assemblyRef 1, "System", "Type"
                assemblyRef 2, "System.Text.RegularExpressions", "Regex"
                assemblyRef 3, "System", "TimeSpan"
                assemblyRef 1, "System", "ValueTuple`2"
            ]

        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual [ [ 0x15uy ; 0x11uy ; 0x19uy ; 0x02uy ; 0x08uy ; 0x08uy ] ]

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                MemberRefParent.TypeRef (typeRef 2), "Empty", [ 0x06uy ; 0x0Euy ]
                MemberRefParent.TypeRef (typeRef 2), "get_Length", [ 0x20uy ; 0x00uy ; 0x08uy ]
                MemberRefParent.TypeRef (typeRef 3), "EmptyTypes", [ 0x06uy ; 0x1Duy ; 0x12uy ; 0x0Duy ]
                MemberRefParent.TypeRef (typeRef 4), "InfiniteMatchTimeout", [ 0x06uy ; 0x11uy ; 0x15uy ]
                MemberRefParent.TypeSpec (EmitScope.tryTypeSpecRid 1 scope).Value, "Item1", [ 0x06uy ; 0x13uy ; 0x00uy ]
            ]

    /// `ModuleBuilderOwnTypeReferences.cs` has asked for the tokens of its own created types, their
    /// field, method and constructor, and emitted a method using them, then referred to `string` and
    /// `object.ToString`. None of its own types gained a TypeRef or a MemberRef, so the module's scope
    /// ends with `object`'s TypeRef and the default constructor's `object..ctor`, then the two the guest
    /// asked for last, as .NET 10 numbers them.
    let private assertOwnTypeRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System.Private.CoreLib" ]

        let corelib =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 1 scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual [ corelib, "System", "Object" ; corelib, "System", "String" ]

        let objectRef = MemberRefParent.TypeRef (EmitScope.tryTypeRefRid 1 scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                objectRef, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                objectRef, "ToString", [ 0x20uy ; 0x00uy ; 0x0Euy ]
            ]

    /// `TypeBuilderDefineGenericParam.cs` has created `Box<T, U>` (TypeDef 3) and then `IOut<out V>`
    /// (TypeDef 4): one GenericParam row for each parameter, in the order `CreateType` made them, each
    /// with its number, flags and name, as .NET 10 numbers them.
    let private assertGenericParamRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let owner (rid : int) =
            TypeOrMethodDef.TypeDef (EmitScope.tryTypeDefRid rid scope).Value

        EmitScope.genericParams scope
        |> Seq.map (fun row -> row.Owner, row.Number, row.Flags, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                owner 3, 0us, System.Reflection.GenericParameterAttributes.None, "T"
                owner 3,
                1us,
                System.Reflection.GenericParameterAttributes.ReferenceTypeConstraint
                ||| System.Reflection.GenericParameterAttributes.DefaultConstructorConstraint,
                "U"
                owner 4, 0us, System.Reflection.GenericParameterAttributes.Covariant, "V"
            ]

    /// `TypeBuilderGenericParamConstraints.cs` has created `Box<T, U, V, W>` (TypeDef 4), whose parameters
    /// are GenericParam rows 1 to 4: one GenericParamConstraint row for each constraint, each parameter's
    /// interfaces' and then its base type's, in parameter order, as .NET 10 numbers and fills them. A
    /// TypeRef is shown by its name and a TypeSpec by its signature.
    let private assertGenericParamConstraintRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let describe (target : TypeDefOrRef) : string =
            match target with
            | TypeDefOrRef.TypeDef rid -> $"TypeDef %d{rid.Rid}"
            | TypeDefOrRef.TypeRef rid ->
                let row = (EmitScope.typeRefs scope).[rid.Rid - 1]

                $"TypeRef %d{rid.Rid} %s{EmitScope.stringAt row.Namespace scope}.%s{EmitScope.stringAt row.Name scope}"
            | TypeDefOrRef.TypeSpec rid ->
                let row = (EmitScope.typeSpecs scope).[rid.Rid - 1]

                let bytes =
                    EmitScope.blobAt row.Signature scope
                    |> Seq.map (sprintf "%02X")
                    |> String.concat " "

                $"TypeSpec %d{rid.Rid} %s{bytes}"

        EmitScope.genericParamConstraints scope
        |> Seq.map (fun row -> row.Owner.Rid, describe row.Constraint)
        |> List.ofSeq
        |> shouldEqual
            [
                // T : IComparable<T>: GENERICINST CLASS TypeRef 2 (IComparable`1), one argument, VAR 0.
                1, "TypeSpec 2 15 12 09 01 13 00"
                // U : Stream, IDisposable, IAsyncDisposable: the base type set first, and its row last.
                2, "TypeRef 3 System.IDisposable"
                2, "TypeRef 4 System.IAsyncDisposable"
                2, "TypeRef 5 System.IO.Stream"
                // V : Base, IMark.
                3, "TypeDef 2"
                3, "TypeDef 3"
                // W : T, which is VAR 0.
                4, "TypeSpec 1 13 00"
            ]

    /// `TypeBuilderGenericMethod.cs` has given `D.G<X>` (MethodDef 2) its token by emitting `Caller`'s calls to
    /// `G<int>`, twice, and `G<string>`, and then created `D` and `E`, whose `Pick<V, W>` (MethodDef 3) `CreateType`
    /// gave its token: one GenericParam row for each method's parameter, in the order each method was given
    /// its token, `X`'s constraint as a GenericParamConstraint row, and one MethodSpec for each distinct
    /// instantiation of `G`, whose parent is `G`'s MethodDef, as .NET 10 numbers them. The bytes are those
    /// `SignatureHelper.GetMethodSpecSigHelper` writes for each instantiation.
    let private assertGenericMethodRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        let methodDef (rid : int) =
            (EmitScope.tryMethodDefRid rid scope).Value

        EmitScope.genericParams scope
        |> Seq.map (fun row -> row.Owner, row.Number, row.Flags, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual
            [
                TypeOrMethodDef.MethodDef (methodDef 2), 0us, System.Reflection.GenericParameterAttributes.None, "X"
                TypeOrMethodDef.MethodDef (methodDef 3), 0us, System.Reflection.GenericParameterAttributes.None, "V"
                TypeOrMethodDef.MethodDef (methodDef 3), 1us, System.Reflection.GenericParameterAttributes.None, "W"
            ]

        EmitScope.genericParamConstraints scope
        |> Seq.map (fun row ->
            match row.Constraint with
            | TypeDefOrRef.TypeRef rid ->
                let target = (EmitScope.typeRefs scope).[rid.Rid - 1]

                row.Owner.Rid,
                $"%s{EmitScope.stringAt target.Namespace scope}.%s{EmitScope.stringAt target.Name scope}"
            | other -> failwith $"X's constraint is IComparable, a TypeRef, not %O{other}"
        )
        |> List.ofSeq
        |> shouldEqual [ 1, "System.IComparable" ]

        EmitScope.methodSpecs scope
        |> Seq.map (fun row -> row.Method, EmitScope.blobAt row.Instantiation scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                // GENERICINST, one argument, I4.
                MethodDefOrRef.MethodDef (methodDef 2), [ 0x0Auy ; 0x01uy ; 0x08uy ]
                // GENERICINST, one argument, STRING.
                MethodDefOrRef.MethodDef (methodDef 2), [ 0x0Auy ; 0x01uy ; 0x0Euy ]
            ]

    /// The guest's dynamic module `Dyn` has these GenericParam rows, each given as its owner, number and
    /// name, in RID order: the order CoreCLR created them in, which need not be owner order.
    let private assertGenericParamOwners
        (expected : (TypeOrMethodDef * uint16 * string) list)
        (state : IlMachineState)
        : unit
        =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.genericParams scope
        |> Seq.map (fun row -> row.Owner, row.Number, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual expected

    /// `TypeBuilderMixedParamsMethodAfterType.cs` has created `C<T>` (TypeDef 2), whose `M<U>` (MethodDef 1)
    /// `CreateType` gave its token after creating `T`, as .NET 10 numbers them.
    let private assertMixedParamsMethodAfterType : IlMachineState -> unit =
        assertGenericParamOwners
            [
                TypeOrMethodDef.TypeDef (TypeDefRid 2), 0us, "T"
                TypeOrMethodDef.MethodDef (MethodDefRid 1), 0us, "U"
            ]

    /// `TypeBuilderMixedParamsMethodBeforeType.cs` has asked `C<T>.M<U>` (MethodDef 4) for its token, and
    /// then created `C` (TypeDef 3), as .NET 10 numbers them.
    let private assertMixedParamsMethodBeforeType : IlMachineState -> unit =
        assertGenericParamOwners
            [
                TypeOrMethodDef.MethodDef (MethodDefRid 4), 0us, "U"
                TypeOrMethodDef.TypeDef (TypeDefRid 3), 0us, "T"
            ]

    /// `TypeBuilderMixedParamsLaterGenericType.cs` has created `A<TA>` (TypeDef 3), with `M<U>` (MethodDef
    /// 4), and then `B<TB>` (TypeDef 4), as .NET 10 numbers them.
    let private assertMixedParamsLaterGenericType : IlMachineState -> unit =
        assertGenericParamOwners
            [
                TypeOrMethodDef.TypeDef (TypeDefRid 3), 0us, "TA"
                TypeOrMethodDef.MethodDef (MethodDefRid 4), 0us, "U"
                TypeOrMethodDef.TypeDef (TypeDefRid 4), 0us, "TB"
            ]

    /// `TypeBuilderMixedParamsGenericMethodThenType.cs` has created `P` (TypeDef 2), with `G<X>` (MethodDef
    /// 4), and then `Q<T>` (TypeDef 3), whose `Call` calls `G<T>`: the GenericParam rows as .NET 10 numbers
    /// them, and one MethodSpec, whose parent is `G`'s MethodDef and whose instantiation is `Q`'s `T`.
    let private assertMixedParamsGenericMethodThenType (state : IlMachineState) : unit =
        assertGenericParamOwners
            [
                TypeOrMethodDef.MethodDef (MethodDefRid 4), 0us, "X"
                TypeOrMethodDef.TypeDef (TypeDefRid 3), 0us, "T"
            ]
            state

        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.methodSpecs scope
        |> Seq.map (fun row -> row.Method, EmitScope.blobAt row.Instantiation scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                // GENERICINST, one argument, VAR 0.
                MethodDefOrRef.MethodDef (MethodDefRid 4), [ 0x0Auy ; 0x01uy ; 0x13uy ; 0x00uy ]
            ]

    /// `ModuleBuilderMemberRefOfBuilder.cs` has named `DynLib`'s `Lib.Thing` and four of its members from
    /// `DynUser`: one TypeRef scoped by an AssemblyRef for `DynLib`, and one MemberRef per member, each
    /// under that TypeRef with the signature translated from `DynLib`, `Instance`'s naming `Thing` by the
    /// same TypeRef. The created type's members found the same rows, and `string`'s TypeRef came next.
    /// Last, `Box<int>`'s field and constructor were named under its TypeSpec, which names `Box` by a TypeRef
    /// scoped by the same AssemblyRef, all as .NET 10 numbers them.
    let private assertMemberRefOfBuilderRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "DynUser, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly DynUser is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System.Private.CoreLib" ; "DynLib" ]

        let corelib =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 1 scope).Value

        let dynLib = ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 2 scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual
            [
                corelib, "System", "Object"
                dynLib, "Lib", "Thing"
                corelib, "System", "String"
                dynLib, "Lib", "Box"
            ]

        // GENERICINST CLASS, TypeRef 4 as a TypeDefOrRef coded index, one argument, I4.
        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual [ [ 0x15uy ; 0x12uy ; 0x11uy ; 0x01uy ; 0x08uy ] ]

        let thingRef = MemberRefParent.TypeRef (EmitScope.tryTypeRefRid 2 scope).Value
        let boxOfInt = MemberRefParent.TypeSpec (EmitScope.tryTypeSpecRid 1 scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                thingRef, "Value", [ 0x06uy ; 0x08uy ]
                // CLASS, then TypeRef 2 as a TypeDefOrRef coded index.
                thingRef, "Instance", [ 0x06uy ; 0x12uy ; 0x09uy ]
                thingRef, "Add", [ 0x00uy ; 0x01uy ; 0x08uy ; 0x08uy ]
                thingRef, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                // VAR 0, as `DynLib` wrote it.
                boxOfInt, "Content", [ 0x06uy ; 0x13uy ; 0x00uy ]
                boxOfInt, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
            ]

    /// `ModuleBuilderSelfReferences.cs` has named members of `Box<int>`, `Box<Thing>` and `Box<!0>` from its
    /// own module, `Box<T>` being TypeDef 3 and `Thing` TypeDef 2: each a MemberRef under the instantiation's
    /// TypeSpec, with the member's signature as the module holds it, `Thing` named by its TypeDef and
    /// `Version` by its TypeRef. The created type's fields found the same rows, and no TypeRef or
    /// AssemblyRef was added until `Random` and `DynLib`'s `Pair`. Last, `Pair<!0>`'s `Second`, FieldDef 2 of
    /// `DynLib`, was named as the module's own FieldDef 2, `Partner`; all as .NET 10 numbers them.
    let private assertSelfReferenceRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.assemblyRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System.Private.CoreLib" ; "DynLib" ]

        let corelib =
            ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 1 scope).Value

        let dynLib = ResolutionScope.AssemblyRef (EmitScope.tryAssemblyRefRid 2 scope).Value

        EmitScope.typeRefs scope
        |> Seq.map (fun row ->
            row.ResolutionScope, EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope
        )
        |> List.ofSeq
        |> shouldEqual
            [
                corelib, "System", "Object"
                corelib, "System", "Version"
                corelib, "System", "Random"
                dynLib, "Lib", "Pair"
            ]

        // GENERICINST CLASS, a TypeDefOrRef coded index (TypeDef 3 is 0x0C, TypeRef 4 is 0x11), one argument.
        EmitScope.typeSpecs scope
        |> Seq.map (fun row -> EmitScope.blobAt row.Signature scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                // `Box<!0>`
                [ 0x15uy ; 0x12uy ; 0x0Cuy ; 0x01uy ; 0x13uy ; 0x00uy ]
                // `Box<int>`
                [ 0x15uy ; 0x12uy ; 0x0Cuy ; 0x01uy ; 0x08uy ]
                // `Box<Thing>`, `Thing` being TypeDef 2
                [ 0x15uy ; 0x12uy ; 0x0Cuy ; 0x01uy ; 0x12uy ; 0x08uy ]
                // `Pair<!0>`
                [ 0x15uy ; 0x12uy ; 0x11uy ; 0x01uy ; 0x13uy ; 0x00uy ]
            ]

        let objectRef = MemberRefParent.TypeRef (EmitScope.tryTypeRefRid 1 scope).Value

        let spec (rid : int) =
            MemberRefParent.TypeSpec (EmitScope.tryTypeSpecRid rid scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                objectRef, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                spec 1, "Content", [ 0x06uy ; 0x13uy ; 0x00uy ]
                spec 2, "Content", [ 0x06uy ; 0x13uy ; 0x00uy ]
                // CLASS, then TypeDef 2 as a TypeDefOrRef coded index.
                spec 2, "Partner", [ 0x06uy ; 0x12uy ; 0x08uy ]
                // CLASS, then TypeRef 2 as a TypeDefOrRef coded index.
                spec 2, "Version", [ 0x06uy ; 0x12uy ; 0x09uy ]
                spec 2, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                spec 2, "Get", [ 0x20uy ; 0x00uy ; 0x13uy ; 0x00uy ]
                spec 3, "Content", [ 0x06uy ; 0x13uy ; 0x00uy ]
                spec 3, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                spec 3, "Get", [ 0x20uy ; 0x00uy ; 0x13uy ; 0x00uy ]
                spec 3, "Version", [ 0x06uy ; 0x12uy ; 0x09uy ]
                spec 4, "Partner", [ 0x06uy ; 0x12uy ; 0x08uy ]
            ]

    /// `ModuleBuilderMemberRefOfOwnTypeDef.cs` has named members of its own created types `D` (TypeDef 2) and `K`
    /// (TypeDef 3) from `E`'s bodies: `G<X>`'s and `H<Y>`'s instantiations through the created type's `MethodInfo`s,
    /// each a MemberRef under `D`'s TypeDef with a MethodSpec under it, `G<int>` through the `MethodBuilder` a
    /// MethodSpec under `G`'s MethodDef, `N` by its MethodDef, and `N`, `F` and `K..ctor` through user-derived
    /// members, each a MemberRef under its type's TypeDef; each found again when asked again; and a user-derived
    /// method of `U` (TypeDef 5), never created, under `U`'s TypeDef; all as .NET 10 numbers them, and no TypeRef
    /// added for any of the types. The operands are read from `E`'s bodies, since the
    /// guest cannot see them, and resolving a token cannot tell MethodSpecs 1 and 4 apart, nor a TypeDef parent
    /// from a TypeRef one.
    let private assertOwnTypeDefMemberRefRows (state : IlMachineState) : unit =
        let scope =
            state.TypeSystem._LoadedAssemblies.TryDynamicScope
                "Dyn, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null"
            |> Option.defaultWith (fun () -> failwith "the guest's dynamic assembly Dyn is not loaded")

        EmitScope.typeRefs scope
        |> Seq.map (fun row -> EmitScope.stringAt row.Namespace scope, EmitScope.stringAt row.Name scope)
        |> List.ofSeq
        |> shouldEqual [ "System", "Object" ; "System", "RuntimeMethodHandle" ]

        let objectRef = MemberRefParent.TypeRef (EmitScope.tryTypeRefRid 1 scope).Value

        let typeDef (rid : int) =
            MemberRefParent.TypeDef (EmitScope.tryTypeDefRid rid scope).Value

        EmitScope.memberRefs scope
        |> Seq.map (fun row ->
            row.Parent, EmitScope.stringAt row.Name scope, List.ofSeq (EmitScope.blobAt row.Signature scope)
        )
        |> List.ofSeq
        |> shouldEqual
            [
                objectRef, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                // GENERIC, one type parameter, one parameter; MVAR 0 returned and taken.
                typeDef 2, "G", [ 0x10uy ; 0x01uy ; 0x01uy ; 0x1Euy ; 0x00uy ; 0x1Euy ; 0x00uy ]
                // GENERIC, one type parameter, two parameters; I4 returned; CLASS `D` (TypeDef 2 as a
                // TypeDefOrRef coded index) and MVAR 0 taken.
                typeDef 2, "H", [ 0x10uy ; 0x01uy ; 0x02uy ; 0x08uy ; 0x12uy ; 0x08uy ; 0x1Euy ; 0x00uy ]
                typeDef 2, "N", [ 0x00uy ; 0x01uy ; 0x08uy ; 0x08uy ]
                typeDef 2, "F", [ 0x06uy ; 0x08uy ]
                typeDef 3, ".ctor", [ 0x20uy ; 0x00uy ; 0x01uy ]
                // `U`, never created.
                typeDef 5, "M", [ 0x00uy ; 0x00uy ; 0x08uy ]
            ]

        let memberRef (rid : int) =
            MethodDefOrRef.MemberRef (EmitScope.tryMemberRefRid rid scope).Value

        EmitScope.methodSpecs scope
        |> Seq.map (fun row -> row.Method, EmitScope.blobAt row.Instantiation scope |> List.ofSeq)
        |> List.ofSeq
        |> shouldEqual
            [
                // GENERICINST, one argument: I4, STRING, I8.
                memberRef 2, [ 0x0Auy ; 0x01uy ; 0x08uy ]
                memberRef 3, [ 0x0Auy ; 0x01uy ; 0x0Euy ]
                memberRef 2, [ 0x0Auy ; 0x01uy ; 0x0Auy ]
                MethodDefOrRef.MethodDef (EmitScope.tryMethodDefRid 1 scope).Value, [ 0x0Auy ; 0x01uy ; 0x08uy ]
                memberRef 2, [ 0x0Auy ; 0x01uy ; 0x0Euy ]
            ]

        // The token operands of a body `E` holds, each with its instruction, read from the IL the guest emitted.
        let operands (name : string) : (string * int) list =
            let e =
                EmitScope.typeDefs scope
                |> Seq.findIndex (fun row -> EmitScope.stringAt row.Name scope = "E")
                |> fun index -> index + 1

            let body =
                EmitScope.methodDefs scope
                |> Seq.filter (fun row -> row.Owner.Rid = e && EmitScope.stringAt row.Name scope = name)
                |> Seq.exactlyOne
                |> fun row -> row.Body.Value

            // A tiny header holds the code's length in its top six bits; a fat one is 12 bytes, with the length at 4.
            let code =
                match body.[0] &&& 0x03uy with
                | 0x02uy -> body.AsSpan().Slice(1, int body.[0] >>> 2).ToArray ()
                | 0x03uy ->
                    body.AsSpan().Slice(12, int (LittleEndianBytes.ToUInt32 (body.AsSpan().Slice (4, 4)))).ToArray ()
                | other -> failwith $"%s{name}'s body has no method header (0x%02x{other})"

            let token (at : int) = LittleEndianBytes.ToInt32 (code, at)

            let rec scan (at : int) (found : (string * int) list) : (string * int) list =
                if at = code.Length then
                    List.rev found
                else
                    match code.[at] with
                    // ldnull, ldc.i4.m1 to ldc.i4.8, pop, add, conv.i4, ret
                    | 0x14uy
                    | 0x26uy
                    | 0x58uy
                    | 0x69uy
                    | 0x2Auy -> scan (at + 1) found
                    | op when op >= 0x15uy && op <= 0x1Euy -> scan (at + 1) found
                    // ldc.i4.s, ldc.i4, ldc.i8, ldstr
                    | 0x1Fuy -> scan (at + 2) found
                    | 0x20uy
                    | 0x72uy -> scan (at + 5) found
                    | 0x21uy -> scan (at + 9) found
                    | 0x28uy -> scan (at + 5) (("call", token (at + 1)) :: found)
                    | 0x73uy -> scan (at + 5) (("newobj", token (at + 1)) :: found)
                    | 0x7Euy -> scan (at + 5) (("ldsfld", token (at + 1)) :: found)
                    | 0x80uy -> scan (at + 5) (("stsfld", token (at + 1)) :: found)
                    | 0xD0uy -> scan (at + 5) (("ldtoken", token (at + 1)) :: found)
                    | 0xFEuy when code.[at + 1] = 0x06uy -> scan (at + 6) (("ldftn", token (at + 2)) :: found)
                    | op -> failwith $"%s{name} holds the opcode 0x%02x{op} at %d{at}, which the guest does not emit"

            scan 0 []

        operands "Calls"
        |> shouldEqual
            [
                "call", 0x2B000001
                "call", 0x2B000001
                "call", 0x06000002
                "call", 0x2B000002
                "call", 0x2B000003
                "call", 0x2B000004
            ]

        operands "ThroughDerivedMethod"
        |> shouldEqual [ "call", 0x0A000004 ; "call", 0x0A000004 ]

        operands "ThroughDerivedFieldAndConstructor"
        |> shouldEqual [ "stsfld", 0x0A000005 ; "newobj", 0x0A000006 ; "ldsfld", 0x0A000005 ]

        operands "AgainInAnother" |> shouldEqual [ "call", 0x2B000001 ]
        operands "FunctionPointer" |> shouldEqual [ "ldftn", 0x2B000001 ]
        operands "TokenOfInstantiation" |> shouldEqual [ "ldtoken", 0x2B000005 ]

    /// `UnlinkReapSeeded.cs` has removed the last name of three inodes: one it
    /// never opened, one it opened and closed, and one it still holds. The first
    /// two must be gone — freed by the `unlink` and by the `close` respectively,
    /// which are the two halves of the rule — and the third must not be, excused
    /// its unreachability by being pinned.
    ///
    /// This is the only place either half of `ObjectLifetime.forgetIfUnheld` is
    /// visible: freeing an inode is not something a guest can observe, and
    /// failing to free one shows up only as a filesystem that grows without
    /// bound.
    let private assertUnlinkReapedExactlyOne (state : IlMachineState) : unit =
        let kernel = state.Kernel
        let filesystem = (UnixSystem.fileSystem kernel.System)
        let pinned = ObjectLifetime.pinnedInodes kernel.System

        let survivors =
            VirtualFileSystem.inodes filesystem
            |> Map.toList
            |> List.map fst
            |> List.filter (fun inode -> inode <> VirtualFileSystem.root filesystem)
            // The device filesystem the kernel mounts at boot is not the guest's.
            |> List.filter (fun inode -> (VirtualFileSystem.mountedRootOf inode filesystem).IsNone)

        match survivors with
        | [ kept ] ->
            // Held open, so unreachable and legitimately so.
            VirtualFileSystem.bindingCount kept filesystem |> shouldEqual 0
            Set.contains kept pinned |> shouldEqual true

            VirtualFileSystem.checkInvariants pinned filesystem |> shouldEqual []

            // ...and the pin is what excuses it, rather than the rule having
            // gone quiet: without it, this is a defect.
            VirtualFileSystem.checkInvariants (Set.remove kept pinned) filesystem
            |> List.length
            |> shouldEqual 1

            EmulatedKernel.checkInvariants kernel |> shouldEqual []
        | other ->
            failwith
                $"expected exactly one inode besides the root to survive the run -- the one the guest still holds open -- but %d{other.Length} did: %A{other}. The guest unlinks three files: one it never opened (so the unlink must free it), one it opened and closed (so the close must), and one it still holds. A survivor beyond the third means one of those two halves did not reap; none means something reaped an inode a descriptor still names."

    /// Shared by the two search-permission wiring guests, so that the only thing
    /// that differs between them is the uid.
    let private searchPermissionSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                // Readable but not searchable, and holding things worth reaching:
                // a directory, a file, and (by absence) a name that is not there.
                name "ns",
                SeedEntry.Directory (
                    Map.ofList [ name "kid", SeedEntry.directory Map.empty ; name "f", file "hello" ],
                    mode 0o666,
                    None
                )
                // The control: the same shape, searchable.
                name "open",
                SeedEntry.Directory (Map.ofList [ name "kid", SeedEntry.directory Map.empty ], mode 0o755, None)
                // A component spliced in from a symlink target is looked up like
                // any other, so this earns the same answer "ns/kid" does.
                name "lns", SeedEntry.Symlink (target "ns", None)
            ]

    /// An unsearchable directory holding the current directory, for the guest
    /// that pins how a relative path is resolved.
    let private searchPermissionCwdSeed : Map<DirectoryEntryName, SeedEntry> =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        let mode (raw : int) =
            PermissionBits.parseOrFail "test seed" raw

        let file (contents : string) =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

        Map.ofList
            [
                name "outer",
                SeedEntry.Directory (
                    Map.ofList
                        [
                            name "inner",
                            SeedEntry.Directory (
                                Map.ofList [ name "target", file "hello" ; name "sub", SeedEntry.directory Map.empty ],
                                mode 0o755,
                                None
                            )
                        ],
                    mode 0o666,
                    None
                )
            ]

    /// Build one registration of `StdioNonBlocking.cs` under `platform`. The
    /// guest's own checks say what the flag does to each stream; the
    /// assertion here is that its two non-blocking writes delivered their bytes
    /// whole, to the stream each named.
    let private stdioNonBlockingCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "StdioNonBlocking.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.ASCII.GetBytes "out")

                    OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                    |> Seq.toArray
                    |> shouldEqual (Text.Encoding.ASCII.GetBytes "err")
                )
        }

    /// Build one registration of `PipeRaw.cs` under `platform`. The guest's own
    /// checks say what the handlers answer of a pipe's ends; the assertion here
    /// is that closing both freed the pipe from the kernel's table.
    let private pipeRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeRaw.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    let system = state.Kernel.System

                    // Only the standard streams' pipes are left, which the
                    // guest was launched with and still holds.
                    UnixSystem.pipes system
                    |> Map.forall (fun _ pipe ->
                        match pipe.Origin with
                        | PipeOrigin.Launched _ -> true
                        | PipeOrigin.Made _ -> false
                    )
                    |> shouldEqual true

                    // The launch made three pipes and the guest two, so the
                    // next one made is the sixth.
                    match
                        UnixPipe.pipe2 (LoneProcess.leader system) 0 (UserBuffer.Mapped KernelAddress.ByValue) system
                    with
                    | Pipe2Answer.Created _, after ->
                        Set.difference
                            (UnixSystem.pipes after |> Map.keys |> Set.ofSeq)
                            (UnixSystem.pipes system |> Map.keys |> Set.ofSeq)
                        |> shouldEqual (Set.singleton (PipeId 5L))
                    | other -> failwith $"making one more pipe: %A{other}"
                )
        }

    /// `MkFifo.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    /// Compared against the real runtime on a host of the same flavour: the
    /// guest observes no mode that depends on what the umask is.
    let private mkFifoCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "MkFifo.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "g",
                                SeedEntry.file (ImmutableArray.CreateRange "hello"B)
                                DirectoryEntryName.parseOrFail "test seed" "dang",
                                SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nx", None)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketUnconnectedTransfer.cs` under `platform`: 0 for Linux's answers
    /// and 100 for Darwin's. Compared against the real runtime on a host of the
    /// same flavour, since the guest asserts nothing but errnos.
    let private socketUnconnectedTransferCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketUnconnectedTransfer.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            // Linux's TCP writes raised SIGPIPE, which the runtime's startup
            // ignores, so none is left pending.
            AssertTerminalState = Some (fun state -> SignalState.pending state.Kernel.Signals |> shouldEqual [])
        }

    /// `SocketShutdown.cs` under `platform`: `Socket.Shutdown`, reaching
    /// `SystemNative_Shutdown`, on loopback connections, and the shim's own
    /// screen of the `SocketShutdown` value. Compared against the real runtime
    /// on a host of the same flavour: it asserts only what both flavours'
    /// runtimes agree on (end of file after the peer's FIN or the end's own
    /// shut receive side, `SocketError.Shutdown` from a send after the end's
    /// own, and no exception from a shutdown Darwin answers ENOTCONN to).
    let private socketShutdownCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketShutdown.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketAbortiveClose.cs` under `platform`: a client's close lingering
    /// for no time, by `LingerState` {1, 0} and by `Close(0)`, resets the
    /// connection: the server reads what was sent, then `ConnectionReset`, then
    /// end of file, and the client's endpoint binds at once. Compared against
    /// the real runtime on a host of the same flavour.
    let private socketAbortiveCloseCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketAbortiveClose.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketSendReceive.cs` under `platform`: the synchronous Socket API and
    /// hand-rolled P/Invokes of `SystemNative_Receive`, `SystemNative_Send`,
    /// `SystemNative_GetBytesAvailable`, `SystemNative_Read` and
    /// `SystemNative_Write` over a loopback connection, including a blocking
    /// peek and receive on a second thread. Compared against the real runtime
    /// on a host of the same flavour: it asserts counts, bytes and PAL errors,
    /// on which the flavours agree.
    let private socketSendReceiveCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketSendReceive.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            // No transfer is left asleep: the blocking peek and receive the
            // worker thread made have both returned. (The SocketAsyncEngine's
            // thread sleeps in its wait for events, as it always does.)
            AssertTerminalState =
                Some (fun state ->
                    state.Kernel.Tasks
                    |> Map.toList
                    |> List.choose (fun (thread, task) ->
                        match UnixThreadState.park task |> Option.map (fun park -> park.Syscall) with
                        | Some (ParkedSyscall.ConnectionRead _ as parked)
                        | Some (ParkedSyscall.ConnectionWrite _ as parked) -> Some (thread, parked)
                        | Some _
                        | None -> None
                    )
                    |> shouldEqual []
                )
        }

    /// `SocketSendMessage.cs` under `platform`: `SystemNative_SendMessage` from
    /// CoreLib's `Socket.Send` of a list of buffers and `Socket.SendTo`, and from
    /// hand-rolled P/Invokes, including a blocking gather-send that sleeps until
    /// a reader drains it. The TCP buffers are as small as the flavour admits, so
    /// that the guest's bytes outgrow them. Compared against the
    /// real runtime on a host of the same flavour, whose buffers are the
    /// defaults: it asserts counts, bytes and PAL errors, which no buffer size
    /// changes.
    let private socketSendMessageCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let config =
            match SimulatedUnixPlatform.flavour platform with
            | SimulatedUnixFlavour.Linux ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpaceMax = Some 30000
                    TcpReceiveSpace = Some 10000
                }
            | SimulatedUnixFlavour.Darwin ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpace = Some UnixMachineState.darwinLoopbackSendPipe
                    TcpReceiveSpace = Some UnixMachineState.darwinLoopbackReceivePipe
                }

        {
            FileName = "SocketSendMessage.cs"
            ExpectedReturnCode = 0
            KernelConfig = config
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            // The blocking gather-send has returned: no transfer is left asleep.
            AssertTerminalState =
                Some (fun state ->
                    state.Kernel.Tasks
                    |> Map.toList
                    |> List.choose (fun (thread, task) ->
                        match UnixThreadState.park task |> Option.map (fun park -> park.Syscall) with
                        | Some (ParkedSyscall.ConnectionRead _ as parked)
                        | Some (ParkedSyscall.ConnectionWrite _ as parked) -> Some (thread, parked)
                        | Some _
                        | None -> None
                    )
                    |> shouldEqual []
                )
        }

    /// `OutParameterOverPointerValue.cs` under `platform`: System.Native shims
    /// storing through out-parameters whose slots held pointer-derived values,
    /// each after failing on a closed descriptor or a refused argument. Every
    /// answer and every store is the C's on either kernel, so it is compared on
    /// every host.
    let private outParameterOverPointerValueCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "OutParameterOverPointerValue.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Always
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `NetworkStreamAsync.cs` under `platform`: NetworkStream's `ReadAsync`
    /// and `WriteAsync` over a loopback connection, through the
    /// SocketAsyncEngine's epoll port or kqueue. The TCP buffers are as small
    /// as the flavour admits, so that its 200000 bytes outgrow them and the
    /// writer waits for room. Compared against the real runtime on a host of
    /// the same flavour, whose buffers are the defaults: it asserts only the
    /// bytes, which no buffer size changes.
    let private networkStreamAsyncCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let config =
            match SimulatedUnixPlatform.flavour platform with
            | SimulatedUnixFlavour.Linux ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpaceMax = Some 30000
                    TcpReceiveSpace = Some 10000
                }
            | SimulatedUnixFlavour.Darwin ->
                { KernelConfig.Default with
                    UnixPlatform = platform
                    TcpSendSpace = Some UnixMachineState.darwinLoopbackSendPipe
                    TcpReceiveSpace = Some UnixMachineState.darwinLoopbackReceivePipe
                }

        {
            FileName = "NetworkStreamAsync.cs"
            ExpectedReturnCode = 0
            KernelConfig = config
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// Build one registration of `PipeBrokenRaw.cs` under `platform`, whose
    /// exit code is the flavour's answer to a zero-length write with no reader:
    /// 0 on Linux, 100 (EPIPE) on Darwin. The assertion here is that none of
    /// the SIGPIPEs its writes raised was left pending, the runtime ignoring
    /// it, and that the pipe was freed.
    let private pipeBrokenRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeBrokenRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.Never
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    SignalState.pending state.Kernel.Signals |> shouldEqual []

                    (UnixSystem.pipes state.Kernel.System)
                    |> Map.forall (fun _ pipe ->
                        match pipe.Origin with
                        | PipeOrigin.Launched _ -> true
                        | PipeOrigin.Made _ -> false
                    )
                    |> shouldEqual true
                )
        }

    /// Build one registration of `PipeReaderLeavesDuringWrite.cs` under
    /// `platform`, whose exit code is the flavour's answer to the reader of a
    /// pipe leaving while a write into it sleeps with part of it in: 0 for the
    /// count on Linux, 100 for EPIPE on Darwin (`pipe-blocking.c` section E).
    /// The assertion here is that the SIGPIPE it raised was not left pending,
    /// the runtime ignoring it, and that no task is left asleep.
    let private pipeReaderLeavesCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "PipeReaderLeavesDuringWrite.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    SignalState.pending state.Kernel.Signals |> shouldEqual []

                    state.Kernel.Tasks
                    |> Map.forall (fun thread _ ->
                        (UnixThreadState.parkedIn (EmulatedKernel.taskOf thread state.Kernel.Tasks)).IsNone
                    )
                    |> shouldEqual true
                )
        }

    /// Build one registration of a guest in which one thread closes the only
    /// descriptor another's blocking call was made through, under `platform`:
    /// `CloseEndsSleepingAccept.cs` or `CloseEndsSleepingPipeTransfer.cs`. Each
    /// exits 0 for Linux's answer, the call sleeping on, and 100 for Darwin's,
    /// the call ended at the close (`close-ends-call.c`). The assertion here is
    /// that no task is left asleep and no signal pending, every SIGPIPE raised
    /// having been ignored by the runtime.
    let private closeEndsCallCase (fileName : string) (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = fileName
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState =
                Some (fun state ->
                    SignalState.pending state.Kernel.Signals |> shouldEqual []

                    state.Kernel.Tasks
                    |> Map.forall (fun _ task -> (UnixThreadState.park task).IsNone)
                    |> shouldEqual true
                )
        }

    /// `SocketConnectPortZero.cs` under `platform`: a managed `Socket.Connect`
    /// to port 0, which exits 0 for Linux's ECONNREFUSED and 100 for Darwin's
    /// EADDRNOTAVAIL (`sockaddr-connect-ladder.c`, section Z).
    let private socketConnectPortZeroCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketConnectPortZero.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketConnectDestinations.cs` under `platform`: managed connects to the
    /// wildcard and to port 0 on a datagram socket and to a multicast group on
    /// a stream socket, which exit 0 for Linux's answers and 100 for Darwin's
    /// (`sockaddr-dgram-connect.c`, section D).
    let private socketConnectDestinationsCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketConnectDestinations.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketOptions.cs` under `platform`: TCP_NODELAY, IPV6_V6ONLY and
    /// SO_LINGER through the managed `Socket` API, which exits 0 for Linux's
    /// answers where the flavours disagree and 100 for Darwin's
    /// (`https://github.com/Smaug123/WoofWare.PosixKernel/tree/a31630834a56ee717dede659a307c979fe83728e/docs/probes/sockopt-options`).
    let private socketOptionsCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketOptions.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketPeerName.cs` under `platform`: `getpeername(2)` through the
    /// managed `RemoteEndPoint` and by hand, which exits 0 for Linux's ENOTCONN
    /// on a refused socket and 100 for Darwin's EINVAL
    /// (`https://github.com/Smaug123/WoofWare.PosixKernel/blob/a31630834a56ee717dede659a307c979fe83728e/docs/probes/getpeername/getpeername.c`).
    let private socketPeerNameCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketPeerName.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `SocketDualMode.cs` under `platform`: a dual-mode IPv6 socket talking
    /// to an IPv4 listener through the managed `Socket` API, which exits 0 for
    /// Linux's answers where the flavours disagree and 100 for Darwin's
    /// (`https://github.com/Smaug123/WoofWare.PosixKernel/tree/a31630834a56ee717dede659a307c979fe83728e/docs/probes/dual-mode`).
    let private socketDualModeCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "SocketDualMode.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `ChflagsDarwin.cs`, over files `f` and `g`, a link `l` to `f`, and a directory `d` of files `a` and
    /// `b`. The user is not root, whose changes of a file's flags the emulated kernel refuses.
    let private chflagsDarwinCase : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        let file = SeedEntry.file (ImmutableArray.CreateRange "hello"B)

        {
            FileName = "ChflagsDarwin.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    UserId = Some 1000u
                    FileSystem =
                        Map.ofList
                            [
                                name "f", file
                                name "g", file
                                name "l", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "f", None)
                                name "d", SeedEntry.directory (Map.ofList [ name "a", file ; name "b", file ])
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `VectoredFilesRaw.cs` under `platform`: 0 for Linux's answers and 100 for Darwin's.
    let private vectoredFilesRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        {
            FileName = "VectoredFilesRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                name "f", SeedEntry.file (ImmutableArray.CreateRange "hello"B)
                                name "d", SeedEntry.directory Map.empty
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `TempNamesRaw.cs` under `platform`: 0 for glibc's answers and 100 for Darwin's.
    let private tempNamesRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        {
            FileName = "TempNamesRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                name "f", SeedEntry.file (ImmutableArray.CreateRange "hello"B)
                                name "d", SeedEntry.directory Map.empty
                                name "l", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "d", None)
                                name "dl", SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "nowhere", None)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `BootTimeTicks.cs` under `platform`: 0 on Linux and 100 on Darwin.
    let private bootTimeTicksCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "BootTimeTicks.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    WallClockEpochMs = 1_699_920_000_123L
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `RealPathRaw.cs` under `platform`: 0 for glibc's answers and 100 for Darwin's.
    let private realPathRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) : DirectoryEntryName =
            DirectoryEntryName.parseOrFail "test seed" s

        let link (target : string) : SeedEntry =
            SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" target, None)

        {
            FileName = "RealPathRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    // Not root, which may search any directory.
                    UserId = Some 1000u
                    FileSystem =
                        Map.ofList
                            [
                                name "f", SeedEntry.file ImmutableArray.Empty
                                name "d", SeedEntry.directory (Map.ofList [ name "e", SeedEntry.directory Map.empty ])
                                name "l", link "d"
                                name "dl", link "nowhere"
                                name "loop", link "loop"
                                name "nx",
                                SeedEntry.Directory (
                                    Map.ofList [ name "k", SeedEntry.file ImmutableArray.Empty ],
                                    PermissionBits.parseOrFail "test seed" 0o600,
                                    None
                                )
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `TempFilesAndDirectories.cs` under `platform`, over an empty directory `/tmp`.
    let private tempFilesAndDirectoriesCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        {
            FileName = "TempFilesAndDirectories.cs"
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "tmp", SeedEntry.directory Map.empty
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `InotifyRaw.cs` under `platform`, over a directory `d` and a file `f`:
    /// 0 for Linux, where the shim passes each call to the kernel, and 100 for
    /// Darwin, where the shim is built without inotify and answers ENOTSUP
    /// itself. Compared against the real runtime on a host of the same flavour:
    /// every row is an errno, a count or a record, and the guest names only
    /// relative paths.
    let private inotifyRawCase (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let name (s : string) =
            DirectoryEntryName.parseOrFail "test seed" s

        {
            FileName = "InotifyRaw.cs"
            ExpectedReturnCode =
                match SimulatedUnixPlatform.flavour platform with
                | SimulatedUnixFlavour.Linux -> 0
                | SimulatedUnixFlavour.Darwin -> 100
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    FileSystem =
                        Map.ofList
                            [
                                name "d", SeedEntry.directory Map.empty
                                name "f",
                                SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

    /// `fileName`, which sets the times of files `f` and `g` and a link `l` to `f` by calling the shim itself with the
    /// arguments of `platform`'s own numbering, and exits 0. Compared against the real runtime on a
    /// host of the same flavour: the guest checks each errno and time itself, and names only
    /// relative paths.
    let private fileTimesRawCase (fileName : string) (platform : SimulatedUnixPlatform) : EndToEndTestCase =
        let file =
            SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)

        {
            FileName = fileName
            ExpectedReturnCode = 0
            KernelConfig =
                { KernelConfig.Default with
                    UnixPlatform = platform
                    // Far from the epoch, so that a `UTIME_NOW` which stored a
                    // zero time is not taken for the clock's.
                    WallClockEpochMs = 1_700_000_000_000L
                    FileSystem =
                        Map.ofList
                            [
                                DirectoryEntryName.parseOrFail "test seed" "f", file
                                DirectoryEntryName.parseOrFail "test seed" "g", file
                                DirectoryEntryName.parseOrFail "test seed" "l",
                                SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" "f", None)
                            ]
                }
            AppContext = AppContextProperties.empty
            Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
            ExpectsUnhandledException = false
            AssertTerminalState = None
        }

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

    /// The cases registered on every runtime, each with its expected ending there. On each runtime
    /// `onRuntime` runs every one that runtime does not park.
    let registeredEverywhere : EndToEndTestCase list =
        [
            // Both of these have a current directory whose UTF-8 encoding
            // overflows the 256 bytes `Interop.Sys.GetCwd()` stackallocs, so
            // `SystemNative_GetCwd` returns NULL with errno=ERANGE and the
            // guest takes its ArrayPool grow-and-retry branch. That branch runs
            // through `Interop.Sys.GetLastErrorInfo()`, which converts the raw
            // errno with `SystemNative_ConvertErrorPlatformToPal` and compares
            // the result against `Interop.Error.ERANGE` to decide whether to
            // retry or throw — so these are the cases that exercise that
            // handler against *real* CoreLib, including its `Interop.Error`
            // enum return type, rather than a hand-rolled P/Invoke declaration.
            currentDirectoryCase longCurrentDirectory
            currentDirectoryCase multiByteCurrentDirectory
            {
                // PawPrint's contract for the NaN a float opcode makes from non-NaN operands,
                // and for which of two NaN operands it propagates. Impure because the real
                // runtime's answer is the host CPU's: x64 delivers the negative quiet NaN
                // where PawPrint fixes the positive one, so an x64 oracle would disagree.
                FileName = "NaNGeneratedPayloadCanonical.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Pins the PawPrint-side contract of `ExceptionNative_GetFrozenStackTrace`.
                // Impure because the claim is about interpreter state (the token and the frame
                // table behind it), which the real runtime has no analogue of — its equivalent
                // is a native `StackTraceArray` of `MethodDesc*`.
                FileName = "ExceptionDispatchInfoCaptureState.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertCapturedFrozenStackTrace
            }
            // The default current directory is part of PawPrint's replay
            // contract: a guest that resolves a relative path must get the same
            // answer on every machine, so the default has to be a fixed value
            // rather than the host's. Registered explicitly (rather than relying
            // on the other cases) so that a change to `defaultCurrentDirectory`
            // fails a test that says so.
            currentDirectoryCase "/"
            currentDirectoryCase "/home/pawprint/work"
            // Non-ASCII, but short enough for the 256-byte stackalloc, so CoreLib decodes the UTF-8
            // straight out of that buffer rather than out of a rented array.
            currentDirectoryCase "/héllo/中文/🐶"
            // Two distinct executable paths, so a handler that answered a
            // constant rather than reading `Kernel.ProcessPath` fails one of
            // them. An apphost-shaped path and a muxer-shaped one, which are the
            // two things a real `Environment.ProcessPath` actually reports.
            // The kernel's default, which is part of the replay contract; then
            // configured names on each flavour, among them the longest each
            // flavour's kernel holds (64 bytes on Linux; 255 on Darwin, which
            // with its terminator fills CoreLib's 256-byte buffer exactly).
            hostNameCase SimulatedUnixPlatform.linuxX64 None
            hostNameCase SimulatedUnixPlatform.linuxX64 (Some "pawprint-test.example.org")
            hostNameCase SimulatedUnixPlatform.linuxX64 (Some (String.replicate 64 "h"))
            hostNameCase SimulatedUnixPlatform.macOsArm64 (Some "pawprint-mac.local")
            hostNameCase SimulatedUnixPlatform.macOsArm64 (Some (String.replicate 251 "h" + ".lan"))
            processPathCase "/home/pawprint/work/Guest"
            processPathCase "/usr/share/dotnet/dotnet"
            // A path whose UTF-8 encoding is longer than its character count, so
            // that a handler measuring the wrong one truncates visibly.
            processPathCase "/héllo/中文/🐶/Guest"
            {
                // PawPrint's *default*: a process with no executable path at
                // all, which the entry point reports as NULL with errno ENOENT.
                // That default is part of the replay contract, so it is
                // registered explicitly rather than left implicit in the cases
                // above — a change to `defaultProcessPath` must fail a test that
                // says so.
                FileName = "ProcessPathAbsent.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            // Root, which is the identity `defaultUserId` deliberately avoids:
            // `Environment.IsPrivilegedProcess` is exactly `GetEUid() == 0`, so
            // this is the only case in the suite that observes a guest taking
            // its privileged branch.
            effectiveUserIdCase 0u 200u
            // An ordinary unprivileged identity, and the same pair swapped, so
            // that reporting the gid fails whichever way round it is.
            effectiveUserIdCase 37u 200u
            effectiveUserIdCase 200u 37u
            // `nobody` on Linux, and the `nogroup` beside it. Both have their
            // high bit set and neither fits in sixteen bits, which is what
            // makes a truncating or sign-confusing handler visible at all.
            effectiveUserIdCase 4294967294u 4294967293u
            // A Linux process on a filesystem it does not own: EACCES on
            // writing and on creating, and CoreLib's read-only check through
            // `GetEGid` and `GetGroups`. The guest echoes the effective group
            // and the reported groups, which Linux sorts although they were
            // configured out of order.
            foreignOwnedCase SimulatedUnixPlatform.linuxX64 [ 2000u ; 3000u ; 4000u ]
            // The same on Darwin, whose group list is the effective group
            // followed by the supplementary groups as they were configured.
            foreignOwnedCase SimulatedUnixPlatform.macOsArm64 [ 1500u ; 4000u ; 3000u ; 2000u ]
            // The `fs.protected_*` sysctls reach the kernel's walk and its
            // creating open: following user 2000's link in root's sticky /tmp,
            // and `O_CREAT` on user 2000's file there, are refused only under
            // the sysctls that forbid them. `O_CREAT|O_NOFOLLOW` on the link is
            // EACCES on Linux whatever the sysctls (Linux screens a sticky
            // directory's entries for a creating open), and ELOOP on Darwin,
            // which does not.
            protectedFilesCase
                SimulatedUnixPlatform.linuxX64
                {
                    Symlinks = SymlinkProtection.InWorldWritableStickyDirectories
                    RegularFiles = CreationProtection.InWorldWritableStickyDirectories
                    Fifos = CreationProtection.Off
                    Hardlinks = HardlinkProtection.Off
                }
                [
                    Some UnixError.EACCES
                    None
                    None
                    Some UnixError.EACCES
                    Some UnixError.EACCES
                ]
            protectedFilesCase
                SimulatedUnixPlatform.linuxX64
                ProtectedFiles.off
                [ None ; None ; None ; None ; Some UnixError.EACCES ]
            protectedFilesCase
                SimulatedUnixPlatform.macOsArm64
                ProtectedFiles.off
                [ None ; None ; None ; None ; Some UnixError.ELOOP ]
            // Both flavours: they answered every row alike, so a handler that
            // branched on the flavour for a standard stream would show here.
            stdioNonBlockingCase SimulatedUnixPlatform.linuxX64
            stdioNonBlockingCase SimulatedUnixPlatform.macOsArm64
            {
                // Darwin's answers are in `ChflagsDarwin.cs`.
                FileName = "ChflagsLinuxRaw.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            pipeRawCase SimulatedUnixPlatform.linuxX64
            pipeRawCase SimulatedUnixPlatform.macOsArm64
            chflagsDarwinCase
            vectoredFilesRawCase SimulatedUnixPlatform.linuxX64
            vectoredFilesRawCase SimulatedUnixPlatform.macOsArm64
            tempNamesRawCase SimulatedUnixPlatform.linuxX64
            tempNamesRawCase SimulatedUnixPlatform.macOsArm64
            tempFilesAndDirectoriesCase SimulatedUnixPlatform.linuxX64
            tempFilesAndDirectoriesCase SimulatedUnixPlatform.macOsArm64
            realPathRawCase SimulatedUnixPlatform.linuxX64
            realPathRawCase SimulatedUnixPlatform.macOsArm64
            bootTimeTicksCase SimulatedUnixPlatform.linuxX64
            bootTimeTicksCase SimulatedUnixPlatform.macOsArm64
            inotifyRawCase SimulatedUnixPlatform.linuxX64
            inotifyRawCase SimulatedUnixPlatform.macOsArm64
            fileTimesRawCase "FileTimesLinuxRaw.cs" SimulatedUnixPlatform.linuxX64
            fileTimesRawCase "FileTimesDarwinRaw.cs" SimulatedUnixPlatform.macOsArm64
            pipeBrokenRawCase SimulatedUnixPlatform.linuxX64
            pipeBrokenRawCase SimulatedUnixPlatform.macOsArm64
            mkFifoCase SimulatedUnixPlatform.linuxX64
            mkFifoCase SimulatedUnixPlatform.macOsArm64
            socketUnconnectedTransferCase SimulatedUnixPlatform.linuxX64
            socketUnconnectedTransferCase SimulatedUnixPlatform.macOsArm64
            socketSendReceiveCase SimulatedUnixPlatform.linuxX64
            socketSendReceiveCase SimulatedUnixPlatform.macOsArm64
            socketShutdownCase SimulatedUnixPlatform.linuxX64
            socketShutdownCase SimulatedUnixPlatform.macOsArm64
            socketAbortiveCloseCase SimulatedUnixPlatform.linuxX64
            socketAbortiveCloseCase SimulatedUnixPlatform.macOsArm64
            networkStreamAsyncCase SimulatedUnixPlatform.linuxX64
            networkStreamAsyncCase SimulatedUnixPlatform.macOsArm64
            socketSendMessageCase SimulatedUnixPlatform.linuxX64
            socketSendMessageCase SimulatedUnixPlatform.macOsArm64
            outParameterOverPointerValueCase SimulatedUnixPlatform.linuxX64
            outParameterOverPointerValueCase SimulatedUnixPlatform.macOsArm64
            {
                // Managed async connect, accept, send and receive over loopback on a
                // Darwin kernel: SystemNative_Send and SystemNative_Receive, with
                // the receive issued before the send, so that it waits for
                // SocketAsyncEngine's kqueue to report the bytes.
                FileName = "SocketAsyncSendReceiveDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared: it asserts only the bytes.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            pipeReaderLeavesCase SimulatedUnixPlatform.linuxX64
            pipeReaderLeavesCase SimulatedUnixPlatform.macOsArm64
            closeEndsCallCase "CloseEndsSleepingAccept.cs" SimulatedUnixPlatform.linuxX64
            closeEndsCallCase "CloseEndsSleepingAccept.cs" SimulatedUnixPlatform.macOsArm64
            closeEndsCallCase "CloseEndsSleepingPipeTransfer.cs" SimulatedUnixPlatform.linuxX64
            closeEndsCallCase "CloseEndsSleepingPipeTransfer.cs" SimulatedUnixPlatform.macOsArm64
            socketConnectPortZeroCase SimulatedUnixPlatform.linuxX64
            socketConnectPortZeroCase SimulatedUnixPlatform.macOsArm64
            socketConnectDestinationsCase SimulatedUnixPlatform.linuxX64
            socketConnectDestinationsCase SimulatedUnixPlatform.macOsArm64
            socketOptionsCase SimulatedUnixPlatform.linuxX64
            socketOptionsCase SimulatedUnixPlatform.macOsArm64
            socketPeerNameCase SimulatedUnixPlatform.linuxX64
            socketPeerNameCase SimulatedUnixPlatform.macOsArm64
            socketDualModeCase SimulatedUnixPlatform.linuxX64
            socketDualModeCase SimulatedUnixPlatform.macOsArm64
            {
                // A managed bind of a multicast and of the broadcast address under
                // Darwin: EAFNOSUPPORT on a stream socket, EADDRNOTAVAIL for the
                // broadcast address on a datagram one (`sockaddr-bind-ladder.c`,
                // M and Z). Linux binds all three, which the kernel library
                // refuses to record, so there is no Linux case.
                FileName = "SocketBindGroupAddressDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            processIdCase None
            // Small enough to fit in a byte, so the case above is not the only
            // one that pins the handler to the configuration.
            processIdCase (Some 3)
            // The largest process ID Linux hands out: one below the largest
            // `pid_max` it accepts. It needs all but the top byte, so a handler
            // truncating to 16 bits is caught here.
            processIdCase (Some 4194303)
            {
                FileName = "SysLogDebugWrite.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        let entry (level : SystemLogLevel) (message : string) : SystemLogLevel * byte list =
                            level, List.ofArray (Text.Encoding.UTF8.GetBytes message)

                        state.Kernel.SystemLog
                        |> Seq.map (fun e -> e.Level, List.ofSeq (UnixByteString.toBytes e.Message))
                        |> List.ofSeq
                        |> shouldEqual
                            [
                                entry SystemLogLevel.Debug "plain"
                                entry SystemLogLevel.Debug "line\n"
                                // `Debug.IndentSize` defaults to four.
                                entry SystemLogLevel.Debug "    indented"
                                entry SystemLogLevel.Debug "\n"
                                entry SystemLogLevel.Debug ""
                                entry SystemLogLevel.Error "raw error"
                                entry SystemLogLevel.Emergency "raw emergency"
                                entry SystemLogLevel.Informational "raw info"
                                SystemLogLevel.Debug, [ byte 'r' ; byte 'a' ; byte 'w' ; byte ' ' ; 0xFFuy ; 0xE9uy ]
                            ]

                        // syslog(3) writes to neither standard stream unless
                        // `openlog` asked for LOG_PERROR, which CoreLib never does.
                        state.Kernel.OutputLog |> Seq.toList |> shouldEqual []
                    )
            }
            {
                // A thread's id is minted when it is started: the never-started
                // thread takes none, and the two workers, started in the reverse
                // of their construction order, take the ids after the pid in
                // start order.
                FileName = "ThreadIdsFollowStartOrder.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Real .NET's own runtime threads take ids too; the order alone
                // is measured by `thread-start-order.cs`.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                        |> Seq.toArray
                        |> shouldEqual (
                            let pid = ProcessId.toInt32 UnixSystem.defaultProcessId

                            [| pid ; pid + 1 ; pid + 2 |]
                            |> Array.collect (fun value ->
                                [|
                                    byte (value &&& 0xFF)
                                    byte ((value >>> 8) &&& 0xFF)
                                    byte ((value >>> 16) &&& 0xFF)
                                    byte ((value >>> 24) &&& 0xFF)
                                |]
                            )
                        )

                        // The never-started thread has no task, and the workers'
                        // exits took theirs.
                        EmulatedKernel.checkTaskInvariants
                            (state.ThreadState |> Map.map (fun _ ts -> ts.Status))
                            state.Kernel
                        |> shouldEqual []
                    )
            }
            {
                // The replay contract for the two random entry points: under
                // the default configuration these bytes are what every run
                // hands the guest. The guest's header says what each row reads. A
                // change here changes every `Guid.NewGuid` and `new Random()`
                // a recorded trace observed, so it is never a test to update
                // in passing.
                FileName = "EntropyStreamsDefault.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        let hex =
                            OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                            |> Seq.map (fun (b : byte) -> b.ToString "x2")
                            |> String.concat ""

                        // One row per thing the guest emits, in its order.
                        let rows =
                            [ 16 ; 8 ; 24 ; 24 ; 16 ]
                            |> List.mapFold
                                (fun (offset : int) (bytes : int) ->
                                    hex.Substring (offset, 2 * bytes), offset + 2 * bytes
                                )
                                0
                            |> fst

                        hex.Length |> shouldEqual (2 * 88)

                        // Each row is reproduced outside PawPrint by
                        // docs/plans/2026-08-23-posix-kernel-extraction/entropy-streams-default.py,
                        // from the pool's splitmix64 at `UnixSystem.defaultEntropySeed`,
                        // glibc's lrand48 after `srand48(0)` (the clock starts
                        // at the epoch and has not reached a second), and
                        // CoreLib's xoshiro256**.
                        rows
                        |> shouldEqual
                            [
                                // `Guid.NewGuid()`: the pool's first 16 bytes.
                                "21a2be4a9ff6b04c8989142347031794"
                                // `new Random()`, then `Next()` twice: seeded with
                                // the pool's next 32 bytes XOR lrand48.
                                "84047026f637fd28"
                                // `SystemNative_GetCryptographicallySecureRandomBytes`
                                "e4a7fbf850d15909ea9edb3cf11673a9680052f95882cd74"
                                // `SystemNative_GetNonCryptographicallySecureRandomBytes`
                                "3190ca8ed60c980af5341a9ba230b2ffb265b8fe253fd6fe"
                                // `Guid.NewGuid()`
                                "05394f5285586f49b6b2a36c38561daf"
                            ]
                    )
            }
            {
                // minipal's /dev/urandom descriptor is the guest's to see and to
                // close; the guest's header says what each check reads.
                FileName = "MinipalUrandomDescriptorLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A secure read that writes part of the buffer and then fails,
                // under the non-secure entry point, whose mask then goes over the
                // buffer as it stands; the guest's header says how.
                FileName = "MinipalPartialReadLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Reads every field `SystemNative_Stat`/`LStat` write, through a
                // hand-rolled P/Invoke. Impure because most of those fields
                // *cannot* agree with a real filesystem: a real file's owner is
                // whoever ran the suite, and its timestamps are "just now",
                // whereas the emulated kernel's are its boot instant. The
                // cross-runtime half of the story — which paths exist, and what
                // kind of thing lives at each — is `sourcesPure/FileExistsSeeded.cs`.
                FileName = "StatFieldsSeeded.cs"
                ExpectedReturnCode = 0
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
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                    name "d", SeedEntry.directory Map.empty
                                    name "lf", SeedEntry.Symlink (target "f", None)
                                    name "dang", SeedEntry.Symlink (target "nx", None)
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The three parts of `SystemNative_ReadLink`'s contract the
                // differential oracle cannot be asked about; the guest's own
                // header says why each one is here rather than in the pure
                // sibling `SystemNativeReadLink.cs`.
                FileName = "ReadLinkRawSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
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
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_GetFileSystemType` for every kind of descriptor
                // the table holds, under each flavour in turn. Not differential:
                // the number a *file* reports is a property of whichever mount
                // the oracle's scratch directory is on, where PawPrint's is
                // `KernelConfig.Mount`. The portable half — that the
                // reported filesystem is one CoreCLR will lock, so
                // `File.WriteAllBytes` works — is in `WriteSeeded.cs` and
                // `FlockContentionSeeded.cs`.
                FileName = "GetFileSystemTypeLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem = getFileSystemTypeSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same checks in the same order under the Darwin flavour,
                // where `fstatfs(2)` refuses every object that is not on a
                // filesystem. This case is what pins the Darwin column even when
                // CI runs on Linux: the flavour is the kernel's configuration
                // rather than the host's.
                FileName = "GetFileSystemTypeDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem = getFileSystemTypeSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The one filesystem whose *behaviour* differs: CoreCLR will not
                // take a shared lock under write access on NFS. Pairs with
                // `FlockContentionSeeded.cs` check 10, which is the same two
                // opens under the default filesystem, where they do contend.
                FileName = "FileSystemTypeNfs.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        Mount = Some EmulatedMount.Nfs
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_FLock`'s contract on the points where Linux and
                // Darwin disagree — operation validation, `flock` on a
                // pipe, and the raw number of `EWOULDBLOCK`. PawPrint simulates
                // Linux, so a *pure* case would assert whichever machine ran it;
                // the guest's header carries the measured table for both.
                // `FlockContentionSeeded.cs` is the cross-runtime half.
                FileName = "FlockRawSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_PRead`'s contract at the syscall boundary,
                // including the *order* its checks run in. Impure because that
                // order is Linux's — on a two-fault input such as a negative
                // offset with a bad fd, Linux answers EINVAL and Darwin EBADF —
                // and because several arms are about PawPrint's own simulated
                // fd table and address space. The single-fault rows all agree
                // across platforms; `ReadAllBytesSeeded.cs` is the differential
                // half.
                FileName = "PReadRawSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                    name "d", SeedEntry.directory Map.empty
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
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
                FileName = "PWriteRawSeeded.cs"
                ExpectedReturnCode = 0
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
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The write path's Darwin arms, which the case above cannot reach
                // because it runs on the default Linux flavour: which of
                // unwritability and unseekability wins for a pipe, and whether the
                // access mode is settled before a negative offset (it is for
                // `pread` on Darwin and not for `pwrite`, where Linux checks the
                // offset first for both).
                //
                // Configured as macOS for the same reason `SpliceLengthSeeded.cs`
                // is: on the default kernel these rows have different answers, so
                // there is no flavour that exercises both files.
                FileName = "WriteDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem =
                            Map.ofList
                                [
                                    DirectoryEntryName.parseOrFail "test seed" "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Linux's EINVAL for a transfer that would carry the file
                // position past INT64_MAX, through all four entry points, and
                // where it sits against the range screen and EISDIR. Configured
                // as arm64 rather than the default x86-64, so that a handler
                // which read the platform from anywhere but the kernel it was
                // given would be caught. Not differential: the Darwin half
                // answers these reads 0.
                FileName = "TransferPositionLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxArm64
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                    name "d", SeedEntry.directory Map.empty
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same reads under Darwin, which has no such check, and its
                // answers at INT64_MAX itself.
                FileName = "TransferPositionDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                    name "d", SeedEntry.directory Map.empty
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A socket event port as a descriptor: that
                // `SystemNative_CreateSocketEventPort` allocates one like any
                // other fd, that `dup`/`close` treat it like any other, and what
                // the ordinary file operations answer for one under the Linux
                // flavour.
                //
                // Not differential: the descriptor numbers are unpredictable
                // under the oracle (OpenFdNumbering.cs gives the reason), and
                // every errno row but pread/pwrite is flavour-dependent.
                FileName = "SocketEventPortLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared: it asserts descriptor numbers throughout.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The `bind(2)` rows the flavours answer differently: which
                // addresses are local, which declared lengths are accepted, and
                // -- the subtle one -- which of two simultaneous faults gets
                // reported, since the two check in different orders.
                FileName = "SocketBindLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared even on Linux: the privileged-port row asserts EACCES,
                // which is the answer for a non-root uid only, and the file says so
                // itself. The oracle runs as whoever runs the suite.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same rows under Darwin, where every one of them inverts.
                FileName = "SocketBindDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Not compared, for the privileged-port row its Linux sibling carries.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The raw errno numbers `accept(2)`'s failures leave, under the
                // Linux flavour. The classification is flavour-independent
                // (SocketAccept.cs carries it differentially); the numbers are
                // not -- EAGAIN 11/35, ENOTSOCK 88/38, EOPNOTSUPP 95/102.
                FileName = "SocketAcceptLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared: every row is an errno or a returned address, and nothing here
                // names a descriptor number.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "SocketPollLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared. The `triggered` counts it asserts are poll's own answers
                // rather than descriptor numbers, so real Linux can be asked all of them.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_StrErrorR` under glibc: the C library's text,
                // which the flavours do not share, and GNU `strerror_r`'s
                // returned pointers. Once per glibc build, which differ in
                // errno 134 alone; the guest reads that row's text from its
                // environment. This is the mainstream build, as Microsoft's
                // .NET images run it.
                FileName = "StrErrorLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        CLibrary = Some (CLibrary.Glibc GlibcErrnoSet.ThroughEHWPOISON)
                        Environment = [ "STRERROR_134=Unknown error 134" ]
                    }
                AppContext = AppContextProperties.empty
                // Compared only on a host whose shim runs this build.
                Oracle =
                    if HostCLibrary.runs (CLibrary.Glibc GlibcErrnoSet.ThroughEHWPOISON) then
                        OraclePolicy.WhenHostMatchesEmulatedFlavour
                    else
                        OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same, under the glibc built against Linux 7.2's headers,
                // which names errno 134.
                FileName = "StrErrorLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        CLibrary = Some (CLibrary.Glibc GlibcErrnoSet.ThroughEFTYPE)
                        Environment = [ "STRERROR_134=Inappropriate file type or format" ]
                    }
                AppContext = AppContextProperties.empty
                // Compared only on a host whose shim runs this build.
                Oracle =
                    if HostCLibrary.runs (CLibrary.Glibc GlibcErrnoSet.ThroughEFTYPE) then
                        OraclePolicy.WhenHostMatchesEmulatedFlavour
                    else
                        OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same under Darwin's libc and XSI `strerror_r`.
                FileName = "StrErrorDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared, as its Linux sibling is.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same rows under Darwin's numbering.
                FileName = "SocketAcceptDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared, as its Linux sibling is.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The epoll-only rows of
                // `SystemNative_TryChangeSocketEventRegistration`: EEXIST, the
                // (fd, description) registration key, EPERM for a file target,
                // EINVAL for a non-epoll port, and the check orderings —
                // everything kqueue answers differently, measured with a C
                // probe on Linux 6.18.5 and the guest itself on real Linux
                // .NET. The flavour-agreement rows live differentially in
                // sourcesPure/SocketEventRegistration.cs. No Darwin twin: the
                // Darwin arm is a refusal, which no exit-code guest can
                // observe.
                FileName = "SocketEventRegistrationLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared: it registers fd 0 with the port and expects success, which
                // holds because PawPrint models the standard streams as pipes. A real
                // process's stdin is whatever its parent handed it, and `epoll_ctl`
                // refuses a /dev/null with EPERM. Measured on ext4; the
                // EPERM-for-a-regular-file rows do hold there, but not on a virtiofs bind
                // mount, where such a file is pollable.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_GetSocketErrorOption` under Linux: a pending
                // refusal reads once and the read takes it, the connect after
                // that answers ECONNABORTED and resets, a completed connect
                // reads SUCCESS and keeps its report for the next connect, the
                // shim's NULL screen, and a failed getsockopt's errno.
                // Expectations confirmed on real Linux .NET before the handler
                // existed.
                FileName = "SocketErrorOptionLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared: errnos and connection outcomes on loopback only.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_GetSocketErrorOption` under Darwin: as its Linux
                // sibling, except that connect answers EISCONN after a refusal
                // whether or not the read has taken it, and after a completed
                // connect. Expectations confirmed on real macOS 27 .NET.
                FileName = "SocketErrorOptionDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared, as its Linux sibling is.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `connect(2)`'s flavour-divergent rows under Linux: EISCONN
                // on the listening socket itself, the retry-after-async
                // semantics (SUCCESS-once after establishment; ECONNREFUSED
                // delivered once then a reset after refusal), the
                // bound-not-listening RST, AF_UNSPEC as no-op and UDP
                // dissolve, the oversized-sockaddr prefix read, the raw errno
                // numbers, the backlog+1 queue capacity, and connect's
                // length check ahead of ENOTSOCK. Expectations confirmed on
                // real Linux .NET before the handler existed (the last on
                // Linux 6.18.5 aarch64, 2026-10-02);
                // the agreement rows live differentially in
                // sourcesPure/SocketConnect.cs.
                FileName = "SocketConnectLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared: errnos and connection outcomes on loopback only.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The readiness delivery's Linux-flavour rows: the exact
                // `Events` masks the PAL's EPOLLHUP fold produces (an idle
                // socket delivers READ|WRITE, a pending refusal 0x17 under
                // full interest and 0x13 under READ-only), the refusal
                // reset's re-signal, batch order (edge arrival; re-signal
                // immobility; ADD-of-ready at ADD time; dup ties newest
                // first), interest-filtered entries dropping silently,
                // truncation with the buffer beyond the batch untouched, and
                // MOD's re-arm. Expectations confirmed on real Linux .NET
                // before the delivery existed; the flavour-portable rows
                // live differentially in sourcesPure/SocketEventDelivery.cs.
                FileName = "SocketEventDeliveryLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared. The `3` it reads out of an event is the user data it
                // registered, not a descriptor number.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A signal interrupts the main thread's socket event wait, and
                // the shim's EINTR loop leaves errno at EINTR when the wait then
                // succeeds. Compared on every host: epoll_wait and kevent both
                // fail with EINTR under SA_RESTART, and EINTR is 4 on both
                // kernels, so the real runtime reports the same errno whichever
                // kernel the host runs. The guest's comment says how it makes
                // sure the wait is interrupted on the real runtime.
                FileName = "SignalInterruptsSocketEventWait.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A callback installed with SystemNative_SetPosixSignalHandler
                // names System.Collections only in a local, which is loaded,
                // and announced to an AssemblyLoad handler, when the callback
                // is compiled. Compared on every host.
                FileName = "SignalCallbackLocalsAnnounced.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A signal interrupts a blocking read of an empty pipe, which
                // SA_RESTART restarts on both kernels, so the read returns the
                // byte the handler writes and errno is left at 0. Compared on
                // every host.
                FileName = "SignalRestartsPipeRead.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A signal ends a blocking write with part of it in: the call
                // returns the count put in, restart or not, on both kernels.
                // Compared on every host.
                FileName = "SignalEndsPartPipeWrite.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A shim function a signal interrupts calls again with what it
                // copied from the caller's memory before its loop: accept's
                // length and poll's descriptors, rewritten by another thread
                // while the call slept. Compared on every host: both shims copy,
                // on both kernels.
                FileName = "SignalRetryKeepsShimCopies.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A socket event wait a signal interrupts is made again past the
                // wrapper's screens, so a count rewritten to -1 meanwhile reaches
                // epoll_wait, which answers EINVAL. Linux only: macOS's kevent
                // answers a negative count with no events.
                FileName = "SignalRetrySocketWaitCountLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A blocked epoll_wait holds its port by file reference:
                // closing the fd the wait went through, with a dup keeping
                // the description alive, still delivers when the edge
                // arrives. Linux-flavour because that is measured to be
                // epoll's behaviour and not kevent's — the same guest on
                // real macOS exits 13 (the wait ends with an error), which
                // is why the Darwin-flavoured kernel refuses such a close.
                FileName = "SocketEventWaitSurvivesCloseLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared, though it agrees on real Linux when it is run: the
                // waiter sets `AboutToWait` *before* it enters the wait, and the main
                // thread only sleeps 100ms before closing the alias. On a real kernel
                // a waiter descheduled across that gap enters the wait after the close,
                // by which time the fd it was handed has been reused by the next
                // socket -- Linux allocates the lowest free descriptor -- so the wait
                // fails and the guest exits 13. Under PawPrint the sleep yields to the
                // waiter deterministically, which is exactly why this reads as a
                // divergence rather than as the scheduling accident it is. The other
                // compared guests' sleeps wait for a loopback handshake or RST the
                // kernel settles in softirq context, where a late wake only makes the
                // state more settled.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same divergences under Darwin's answers: EOPNOTSUPP on
                // the listening socket, EISCONN retries after an establishment
                // and after a refusal alike (the refusal is never delivered by
                // connect), AF_UNSPEC refused everywhere, exact-length
                // sockaddr, capacity = backlog. Expectations confirmed on real
                // macOS 27 .NET.
                FileName = "SocketConnectDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared, as its Linux sibling is.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The bytes `SocketAddressPal` lays a `sockaddr_in` and
                // `sockaddr_in6` out in, under the Linux flavour. Not
                // differential: the family field is two bytes at offset 0 here
                // and one byte at offset 1 on Darwin, so no claim about these
                // bytes holds on both. `SocketAddressRoundTrip.cs` carries what
                // does.
                FileName = "SocketAddressLinuxBytes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared: the byte layout of a sockaddr is the shim's, and the shim on a
                // Linux host is the one this file describes.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same rows under Darwin, where `sa_len` occupies byte 0 and
                // `AF_INET6` is 30. Configured as macOS for the same reason
                // `SocketCreateDarwin.cs` is; the pair is what makes the flavour
                // split load-bearing in both directions rather than only pinning
                // the default.
                FileName = "SocketAddressDarwinBytes.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared, as its Linux sibling is.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // FD_CLOEXEC through `SystemNative_FcntlGetFD` and
                // `SystemNative_FcntlSetFD`, and where the descriptors the shim
                // makes get it, under each flavour: the shim reaches it by
                // `SOCK_CLOEXEC` and `accept4` on Linux and by a `fcntl` after
                // the call on Darwin, so each flavour's wiring needs a run.
                FileName = "FcntlDescriptorFlags.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Compared where the host is the flavour run: the answers are
                // the same on both, but the oracle runs the host's shim.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same program under Darwin.
                FileName = "FcntlDescriptorFlags.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A descriptor argument with bits set above its low 32, which
                // the shim truncates to `int`. Compared on every host: the
                // truncation is the shim's, and the descriptor flags the guest
                // reads are the same on both kernels.
                FileName = "DescriptorHighBits.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same program under Darwin.
                FileName = "DescriptorHighBits.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Always
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The `SystemNative_Socket` rows true only under the Linux
                // flavour — the Unix-domain sockets Darwin refuses — together
                // with the two descriptor-level rows a differential guest cannot
                // reach: `flock` on a socket, and `lseek`'s screen order.
                FileName = "SocketCreateLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared: it asserts the descriptor numbers 3 and 4. The emulated fd
                // table starts at 3 with nothing else open; a real process has already
                // opened files by the time `Main` runs.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The two address families the shim's own `#ifdef`s compile out
                // on Darwin, so that the wrapper refuses them before any kernel
                // sees them. Configured as macOS for the same reason
                // `SocketEventPortDarwin.cs` is.
                FileName = "SocketCreateDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Not compared, for the descriptor-number row its Linux sibling carries.
                // Measured: real macOS answers 5.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The port rows Darwin answers differently: ENXIO rather than
                // EINVAL for read/write, and ESPIPE rather than a successful 0
                // for `lseek` — a kqueue is not seekable at all, where an epoll
                // descriptor is seekable-but-inert. Configured as macOS for the
                // same reason `WriteDarwinSeeded.cs` is.
                FileName = "SocketEventPortDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Not compared, for the same reason. Measured: real macOS answers 1, at
                // the first such row.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_WaitForSocketEvents` under the Linux flavour:
                // `epoll_wait`'s four screens, the order they are applied in, and
                // the `*count = 0` sentinel each error row writes.
                //
                // Not differential: five of the eight rows of the entry point's
                // contract differ between the two kernels, so a differential guest
                // would have to agree with whichever kernel the test host is. The
                // rows both kernels agree on are in
                // `sourcesPure/SocketEventsWaitScreening.cs`.
                FileName = "SocketEventsWaitLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared: it asserts the port's descriptor number.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The wait rows Darwin answers differently: `*count = -1` as the
                // error sentinel, EBADF rather than EINVAL for a live non-port
                // descriptor, and a `*count == 0` that succeeds immediately instead
                // of being rejected. Configured as macOS for the same reason
                // `SocketEventPortDarwin.cs` is.
                FileName = "SocketEventsWaitDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Not compared, for the same reason. Measured: real macOS answers 2.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A Darwin process's socket event port, which is a kqueue, through
                // the shim: a wait for no events, a wait through a non-kqueue, a
                // close that drains the kqueue under a waiter while a dup keeps it
                // open, the drain outliving the close, and the registration rows
                // a kevent answers without applying a change. Every row measured
                // on Darwin 27.0.0 by kqueue-kevent.c.
                FileName = "KqueueWaitDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared: it asserts no descriptor number, only errnos, counts
                // and whether a waiter has returned.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        state.Kernel.Tasks
                        |> Map.forall (fun thread _ ->
                            (UnixThreadState.parkedIn (EmulatedKernel.taskOf thread state.Kernel.Tasks)).IsNone
                        )
                        |> shouldEqual true
                    )
            }
            {
                // Registrations on a Darwin process's kqueue through the shim:
                // what a listener, a connected socket, a refused one and a peer's
                // close report, converted to SocketEvents, and a removal of what
                // is not registered. Every row measured on Darwin 27.0.0 by
                // kevent-register.c.
                FileName = "KqueueRegistrationDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared: it asserts no descriptor number or port, only results,
                // counts, data and SocketEvents. Its send-buffer sizes are the
                // defaults of a macOS host's net.inet.tcp.sendspace and lo0 MTU,
                // which a host that changed either would not report.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Managed AcceptAsync over loopback on a Darwin kernel:
                // SocketAsyncEngine registers the listener with its kqueue and waits
                // for its READ to report each connection.
                FileName = "SocketAsyncAcceptDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared: it asserts no port number, only that the two ends of
                // each connection agree.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Managed ConnectAsync and AcceptAsync over loopback on a Darwin
                // kernel, one connect completing and one refused, with no data
                // carried. Each completes through SocketPal.TryCompleteConnect,
                // which polls the socket for POLLOUT before reading SO_ERROR.
                FileName = "SocketAsyncConnectDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared: it asserts no port number, only that the ends agree and
                // which SocketError the refusal raises.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_Poll`'s Darwin-flavour rows: Darwin's poll is built
                // over kqueue, so nothing is reported unasked, a descriptor named
                // twice reports into the later entry, and a reported HUP suppresses
                // OUT. Every row measured on Darwin 27.0.0 by poll-darwin.c.
                FileName = "SocketPollDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Compared: it asserts revents and counts, and no descriptor number
                // or port.
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The event-buffer stride under the epoll backend, seen through the
                // count at which PawPrint can no longer address the block. Not
                // differential: a real libc succeeds at every count here.
                FileName = "SocketEventBufferLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Not compared, as the file's own header explains: the boundary it
                // measures is PawPrint's int32 block offset, and a real 64-bit libc
                // succeeds at both counts by overcommit.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same rows under kqueue, whose 32-byte stride halves the
                // largest representable count. The last row of each file is the pair
                // that disagrees.
                FileName = "SocketEventBufferDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                // Not compared, for the reason its Linux sibling gives. Measured: real
                // macOS answers 4.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The `SystemNative_LSeek` rows on which Linux and Darwin
                // disagree: the order `whence` validity and seekability are
                // checked in, and the errno for an offset that leaves `int64`.
                // PawPrint answers Linux's. Everything portable — which is most
                // of the syscall, and all of `SystemNative_Read` — is in
                // `ReadSeekSeeded.cs`, the differential half.
                FileName = "LSeekRawSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            Map.ofList
                                [
                                    name "f",
                                    SeedEntry.file (Text.Encoding.UTF8.GetBytes "hello" |> ImmutableArray.CreateRange)
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Pins `open(2)`'s lowest-free-descriptor rule against the
                // emulated kernel's own table. Impure because the *numbers*
                // are not cross-runtime: the oracle's process holds the
                // runtime's own descriptors, so its first open is not 3, and a
                // differential guest could assert only ">= 0" — which no wrong
                // allocator fails.
                FileName = "OpenFdNumbering.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            let file (contents : string) =
                                SeedEntry.file (Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange)

                            Map.ofList [ name "f", file "one" ; name "g", file "two" ; name "h", file "three" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `mkdir`'s flavour-dependent facts under a **Linux** kernel:
                // what a trailing separator costs, which mode bits survive, and
                // set-group-ID inheritance. Paired with the Darwin case below,
                // and neither alone can catch a handler that hardcodes one
                // platform's answers.
                //
                // The umask and the uid are set away from `KernelConfig`'s
                // defaults deliberately: a unit test hands the rules in by hand,
                // so only a guest can see that the handler reads
                // `Kernel.Umask` and `Kernel.UserId` rather than a constant.
                FileName = "MkDirWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        Umask = PermissionBits.parseOrFail "test" 0o027
                        UserId = Some 1000u
                        FileSystem = mkDirWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same checks in the same order under the Darwin flavour,
                // where a trailing separator reaches past the final component --
                // including the row that creates a dangling link's target.
                FileName = "MkDirWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        Umask = PermissionBits.parseOrFail "test" 0o027
                        UserId = Some 1000u
                        FileSystem = mkDirWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `link`'s flavour-dependent rows under a Linux-configured
                // kernel with protected_hardlinks on, as uid 1000.
                FileName = "LinkWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        GroupId = Some 1000u
                        ProtectedFiles =
                            { ProtectedFiles.off with
                                Hardlinks = HardlinkProtection.NonOwnersNeedReadAndWrite
                            }
                        FileSystem = linkWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same checks under the Darwin flavour.
                FileName = "LinkWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        UserId = Some 1000u
                        GroupId = Some 1000u
                        FileSystem = linkWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `symlink`'s flavour-dependent rows under a Linux-configured
                // kernel, with the umask, uid and gid away from their defaults
                // so that only a handler reading the process's own can pass.
                FileName = "SymLinkWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        Umask = PermissionBits.parseOrFail "test" 0o027
                        UserId = Some 1000u
                        GroupId = Some 1000u
                        FileSystem = symLinkWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same checks under the Darwin flavour.
                FileName = "SymLinkWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        Umask = PermissionBits.parseOrFail "test" 0o027
                        UserId = Some 1000u
                        GroupId = Some 1000u
                        FileSystem = symLinkWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `access` called directly, with what the BCL never passes: a
                // mode word with high bits, X_OK, and an unreadable path. Linux
                // as root, so that the execute rule root is not exempt from is
                // the one asked, and the mode word's EINVAL comes before the
                // path; Darwin as uid 1000, which ignores the high bits.
                FileName = "AccessWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                        UserId = Some 0u
                        FileSystem = accessWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "AccessWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig = accessWiringDarwinConfig
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // File.Copy on a Linux kernel with a umask and uid away from
                // the defaults, onto files and links whose answer the oracle's
                // host cannot be made to give, and SystemNative_CopyFile called
                // directly for the errno each copy leaves.
                FileName = "CopyFileWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        Umask = PermissionBits.parseOrFail "test" 0o077
                        UserId = Some 1000u
                        FileSystem = copyFileWiringLinuxSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // clonefile on a Darwin kernel, through the guest's own libc
                // P/Invoke, with a umask a clone must not apply.
                FileName = "CopyFileWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        Umask = PermissionBits.parseOrFail "test" 0o077
                        UserId = Some 501u
                        FileSystem = copyFileWiringDarwinSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `chmod` and `fchmod` called directly, with what the BCL never
                // passes: bits above 0o7777, set-group-ID, the empty path, and
                // closed descriptors. Every row answers the same on both
                // flavours, so one guest runs under each; the umask and the uid
                // are away from the defaults, so a handler that applied the
                // umask or assumed privilege fails.
                FileName = "ChModWiringSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        Umask = PermissionBits.parseOrFail "test" 0o027
                        UserId = Some 1000u
                        FileSystem = chModWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "ChModWiringSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        Umask = PermissionBits.parseOrFail "test" 0o027
                        UserId = Some 1000u
                        FileSystem = chModWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Binding a name that is not UTF-8 under a **Darwin** kernel is
                // EILSEQ, in the raw numbering and the PAL's. Paired with the
                // Linux case below, where the same bindings succeed; neither
                // alone catches a handler that ignored the configured flavour.
                // Not uid 0, so that the unwritable-parent row is a real refusal.
                FileName = "BindNonUtf8WiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        UserId = Some 1000u
                        FileSystem = bindNonUtf8WiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "BindNonUtf8WiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                        UserId = Some 1000u
                        FileSystem = bindNonUtf8WiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `unlink`'s flavour-dependent facts under a **Linux** kernel:
                // which errno each refusal carries, and whether a trailing
                // separator reaches past a final symlink. Paired with the Darwin
                // case below, and neither alone can catch a handler that
                // hardcodes one platform's answers.
                //
                // The uid is set away from privileged deliberately: the two
                // orderings only differ on a directory whose parent the caller
                // may not write, so a privileged guest could not tell them apart.
                FileName = "UnlinkWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        FileSystem = unlinkWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same checks in the same order under the Darwin flavour,
                // where a trailing separator resolves the final symlink --
                // including the row that follows a link to the root and answers
                // EISDIR where Linux says ENOTDIR.
                FileName = "UnlinkWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        UserId = Some 1000u
                        FileSystem = unlinkWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // What becomes of an inode whose last name has gone: freed if
                // nothing holds it, kept if something does. Not a fact any guest
                // can read, so the assertion is on the terminal state.
                FileName = "UnlinkReapSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem = unlinkReapSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertUnlinkReapedExactlyOne
            }
            {
                // The interpreter's own bookkeeping after a guest closed its
                // stream's descriptor behind its back. PawPrint-only: `closedir`
                // on a stream whose fd has gone is undefined behaviour, so there
                // is no oracle and running it for real is unwise.
                FileName = "EnumerateClosedFdSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        FileSystem = enumerateClosedFdSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertClosedFdLeftNoOrphan
            }
            {
                // `DirectoryEntry.NameLength`: -1 under the Linux flavour,
                // paired with the Darwin case below. Neither alone can catch a
                // handler that hardcodes one platform's answer, and no
                // differential test can reach this at all -- the real runtime
                // answers for the machine it is on, not for the flavour this
                // kernel claims.
                FileName = "EnumerateWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        FileSystem = enumerateWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertEnumerationClosedEverything
            }
            {
                // The same field under the Darwin flavour, where it is the
                // name's length in bytes.
                FileName = "EnumerateWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        FileSystem = enumerateWiringSeed
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertEnumerationClosedEverything
            }
            {
                // `rmdir`'s flavour-dependent facts under a **Linux** kernel,
                // paired with the Darwin case below. Neither alone can catch a
                // handler that hardcodes one platform's answers -- and here that
                // would not merely answer wrongly, it would destroy a different
                // object.
                FileName = "RmDirWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        FileSystem = rmDirWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertRmDirLeftNoOrphan
            }
            {
                // The same checks under the Darwin flavour, whose walk resolves
                // a trailing separator -- including the row that follows `ld` to
                // an empty directory and removes *that*, where Linux answers
                // ENOTDIR and removes nothing.
                FileName = "RmDirWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        UserId = Some 1000u
                        FileSystem = rmDirWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertRmDirLeftNoOrphan
            }
            {
                // Standing in a directory that has been removed: what still
                // works there, what does not, and -- on the terminal state --
                // that its ancestors stay alive while it does.
                FileName = "RmDirOrphanLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem = rmDirOrphanSeed
                        CurrentDirectory = rmDirOrphanCurrentDirectory
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertRmDirOrphanChainSurvives
            }
            {
                // The same, under Darwin -- whose `getcwd` reports a too-small
                // buffer where Linux reports the removed directory. Everything
                // else about an orphan is measured identical on the two.
                FileName = "RmDirOrphanDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem = rmDirOrphanSeed
                        CurrentDirectory = rmDirOrphanCurrentDirectory
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertRmDirOrphanChainSurvives
            }
            {
                // The directory search bit at an unprivileged uid, and its uid-0
                // twin below. Between them the handler's privilege argument is
                // falsifiable in both directions; a unit test hands the walk its
                // privilege directly and so cannot see the wiring at all.
                FileName = "SearchPermissionSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        FileSystem = searchPermissionSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "SearchPermissionRootSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 0u
                        FileSystem = searchPermissionSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // How a *relative* path is resolved: from the cwd's inode, not
                // by re-walking the cwd's own path under the guest's privilege.
                // Only a guest can see this; remove the exemption and the
                // interpreter fails loudly rather than answering differently.
                FileName = "SearchPermissionCwdSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 1000u
                        CurrentDirectory = AbsoluteUnixPath.parseOrFail "test" "/outer/inner"
                        FileSystem = searchPermissionCwdSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `mkdir`'s permission rule from the other side: uid 0, where
                // the 0o555 directory the two wiring guests are refused by lets
                // root bind a name. Between them the three cases make the
                // `privileged` argument falsifiable in both directions.
                FileName = "MkDirPrivilegedSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UserId = Some 0u
                        FileSystem = mkDirWiringSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The twelve-bit modes the differential oracle refuses, because
                // a host `chmod` may drop them. Pins that the model itself
                // carries them.
                FileName = "SpecialModeBitsSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            let mode (raw : int) =
                                PermissionBits.parseOrFail "test seed" raw

                            let bytes (contents : string) =
                                Text.Encoding.UTF8.GetBytes contents |> ImmutableArray.CreateRange

                            Map.ofList
                                [
                                    name "setuid", SeedEntry.File (bytes "x", mode 0o4755, None)
                                    name "setgid", SeedEntry.File (bytes "x", mode 0o2755, None)
                                    name "sticky", SeedEntry.Directory (Map.empty, mode 0o1777, None)
                                    name "plain", SeedEntry.file (bytes "x")
                                ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Pins the emulated kernel's MAXSYMLINKS end to end, which is
                // the one part of `pathLimits` that unit tests cannot reach:
                // they call the resolver directly, so a `resolveGuestPath` that
                // hardcoded a platform would satisfy every one of them.
                //
                // Impure because its subject is a 33-link chain — precisely the
                // length Linux resolves and macOS refuses — so it is not a
                // cross-runtime fact and must not be handed to the oracle.
                FileName = "SymlinkLimitSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        FileSystem =
                            let name (s : string) =
                                DirectoryEntryName.parseOrFail "test seed" s

                            let target (s : string) = SymlinkTarget.parseOrFail "test seed" s

                            /// A chain of `length` links under `prefix`, ending
                            /// at a regular file, so resolving its head performs
                            /// exactly `length` traversals.
                            let chain (prefix : string) (length : int) =
                                [
                                    for i in 1..length do
                                        let next =
                                            if i = length then
                                                $"%s{prefix}target"
                                            else
                                                $"%s{prefix}%d{i + 1}"

                                        yield name $"%s{prefix}%d{i}", SeedEntry.Symlink (target next, None)

                                    yield name $"%s{prefix}target", SeedEntry.file ImmutableArray<byte>.Empty
                                ]

                            // 32 is below every platform's limit, 41 above every
                            // platform's limit, and 33 is the disputed band.
                            // Written as literals rather than derived from
                            // `pathLimits`, so that this test disagrees with a
                            // wrong `pathLimits` instead of agreeing with it.
                            [ chain "a" 32 ; chain "b" 33 ; chain "c" 41 ] |> List.concat |> Map.ofList
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Truncation's set-ID rule, one guest per flavour. The pair is
                // what closes the wiring: a handler that hardcoded either answer
                // instead of reading
                // `SimulatedUnixPlatform.setIdBitsOnTruncation` would still
                // satisfy every unit test (they pass the rule in by hand), the
                // host oracle (it compares the pure function) *and* one of these
                // two.
                FileName = "TruncateWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        // The default already, stated explicitly because this
                        // case's whole subject is which flavour is configured.
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                        FileSystem = truncationModeSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "TruncateWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem = truncationModeSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `posix_fadvise`'s one flavour-dependent fact: whether the
                // platform has the call at all. A handler that hardcoded either
                // answer instead of reading
                // `SimulatedUnixPlatform.providesPosixFadvise` would satisfy
                // `TestPosixFadvise` (it passes the platform in by hand),
                // `TestFileAdvicePal` (it covers the advice screen alone) *and*
                // one of these two.
                FileName = "PosixFAdviseWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        // The default already, stated explicitly because this
                        // case's whole subject is which flavour is configured.
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                        FileSystem = fadviseSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "PosixFAdviseWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem = fadviseSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A content-changing write's set-ID rule, one guest per flavour,
                // and the same pairing argument the truncation guests above make:
                // a `UnixReadWrite.write` that hardcoded either answer instead of
                // reading `SimulatedUnixPlatform.setGroupIdOnWrite` would satisfy
                // every unit test (they pass the rule in by hand), the host
                // oracle (it compares the pure function) *and* one of these two.
                FileName = "WriteModeWiringLinuxSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        // The default already, stated explicitly because this
                        // case's whole subject is which flavour is configured.
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                        FileSystem = writeModeSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                FileName = "WriteModeWiringDarwinSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem = writeModeSeed
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Pins the *wiring* of the creating open: that the handler reads
                // `Kernel.Umask` and `Kernel.UnixPlatform` rather than
                // hardcoding the defaults. The unit tests pass
                // `CreatingOpenRules` in by hand, so only a guest can see this.
                //
                // Both knobs are set away from their defaults on purpose: macOS
                // because Linux gives the opposite answer for every directory
                // row, and umask 0o077 because 0o022 is what
                // `SeedEntry.defaultPermsForRegularFile` already bakes in.
                FileName = "CreateWiringSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        Umask = PermissionBits.parseOrFail "test seed" 0o077
                        FileSystem =
                            [
                                DirectoryEntryName.parseOrFail "test seed" "f",
                                SeedEntry.file (
                                    Text.Encoding.UTF8.GetBytes "hello"
                                    |> System.Collections.Immutable.ImmutableArray.CreateRange
                                )
                                DirectoryEntryName.parseOrFail "test seed" "d", SeedEntry.directory Map.empty
                            ]
                            |> Map.ofList
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Pins Darwin's symlink-splice length re-check end to end. The
                // unit tests call the resolver directly, so a `resolveGuestPath`
                // passing hardcoded limits would satisfy all of them; only a
                // guest sees that the configured platform reaches the syscall
                // boundary.
                //
                // Configured as **macOS**, unusually for these tests, because
                // Linux performs no such check at any length — on the default
                // kernel every path in this guest would simply resolve. That
                // also makes the raw errno Darwin's 63.
                FileName = "SpliceLengthSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        FileSystem =
                            /// An absolute path of exactly `bytes` bytes naming
                            /// nothing, in components of 200 so that NAME_MAX
                            /// cannot be what refuses it.
                            let dangling (bytes : int) : SymlinkTarget =
                                let component_ = "/" + String.replicate 200 "z"

                                String.replicate (bytes / component_.Length + 1) component_
                                |> fun s -> s.Substring (0, bytes)
                                |> SymlinkTarget.parseOrFail "test seed"

                            // Written as literals rather than derived from
                            // `pathLimits`, so that this test disagrees with a
                            // wrong PATH_MAX instead of agreeing with it.
                            [
                                DirectoryEntryName.parseOrFail "test seed" "atMax",
                                SeedEntry.Symlink (dangling 1021, None)
                                DirectoryEntryName.parseOrFail "test seed" "overMax",
                                SeedEntry.Symlink (dangling 1022, None)
                            ]
                            |> Map.ofList
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Pins PATH_MAX and NAME_MAX end to end. Needs no seed: every
                // path it passes is refused before anything is looked up, and
                // the controls are ENOENT in an empty filesystem.
                //
                // Impure because the raw errno it reads is the *Linux* one, and
                // ENAMETOOLONG is numbered differently on Darwin (63) — so this
                // is a claim about the kernel PawPrint is configured to be, not
                // a cross-runtime fact.
                FileName = "PathLengthLimitsSeeded.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The motivating case for host-seeded AppContext: a BCL feature switch,
                // declared in `runtimeconfig.json` and latched by `EventSource` on first
                // read. Impure for the same reason as the case below.
                FileName = "EventSourceDisabled.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList [ "System.Diagnostics.Tracing.EventSource.IsSupported", "false" ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Host-seeded AppContext properties, as `hostpolicy` installs them from
                // `runtimeconfig.json`. Impure because the differential oracle loads the
                // guest in-process on the host runtime, whose AppContext was seeded before
                // this test process started and cannot be reseeded; "what the host put in
                // AppContext" is therefore a PawPrint-only fact.
                FileName = "AppContextConfigProperties.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "Test.String", "hello world"
                                "Test.Astral", "p\U0001F436w"
                                "Test.Empty", ""
                                "Test.True", "true"
                                "Test.False", "false"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Seeding must precede the entry type's `.cctor` pump, not merely precede
                // Main: BCL feature switches latch into `static readonly` fields on first
                // read. The guest latches a seeded property the same way, so this fails if
                // the seed ever moves later in `Program.prepare`.
                FileName = "AppContextSeededBeforeCctor.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.ofMap (Map.ofList [ "Test.Latched", "latched" ])
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // PawPrint declares that it does not support dynamic code, which is a fact
                // about this runtime rather than about any guest: it has no JIT and no
                // Reflection.Emit. The BCL routes around Emit when the switch is off, so
                // this turns a class of "unimplemented native primitive" crashes into the
                // documented `PlatformNotSupportedException` a real host raises in the same
                // configuration. Impure because the differential oracle runs on the host
                // runtime, which does support dynamic code.
                //
                // This case declares *no* AppContext properties: the baseline is
                // supplied by the library itself, so a host that expresses no preference
                // still gets it.
                FileName = "DynamicCodeUnsupportedByDefault.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The other half of the same contract: the baseline sits *beneath* the
                // host's properties, so a guest whose `runtimeconfig.json` declares the
                // switch true observes true. Pins the precedence direction, which is the
                // part a future edit could silently reverse.
                FileName = "DynamicCodeSupportedOverride.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Exception-handling regions in a dynamic method's body: the clauses come off the
                // resolver's `m_exceptions`, and each `catch` clause's type is a `DynamicScope`
                // index resolved when the method is first prepared. Every clause kind is here, and
                // each cleanup kind is exercised on both the normal and the exceptional path --
                // "decoded the regions and then unwound straight past the frame" passes the normal
                // half of both.
                FileName = "DynamicMethodExceptionRegions.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The other side of clause resolution: a clause naming a type that cannot be one.
                // `BeginCatchBlock` accepts any `RuntimeType`, so this is emittable, and real .NET
                // refuses it when it compiles the method -- at the first invocation, and whether or
                // not anything ever throws. That last part is what rules out resolving clause types
                // lazily during dispatch, which would let the quiet case run.
                FileName = "DynamicMethodInvalidCatchClause.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `RuntimeHelpers.CompileMethod`, which `CreateDelegate` calls for an ownerless
                // method built with `restrictedSkipVisibility: true`: the method's `catch` clause
                // types and `InitLocals` are latched there, and a clause the JIT refuses is raised
                // from `CreateDelegate`, each check paired with the unrestricted control. Measured to
                // exit 0 on real .NET 10 and 11, with four controls exiting 7, 7, 13 and 15 on both.
                FileName = "DynamicMethodCompiledAtCreateDelegate.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Expression.Compile()` with dynamic code supported, which emits the lambda as a
                // restricted-skip-visibility `DynamicMethod` and so reaches
                // `RuntimeHelpers.CompileMethod`. Measured to exit 3 on real .NET 10 and 11, and a
                // control compiling a lambda that returns 4 exits 4 on both.
                FileName = "ExpressionLambdaCompileEmitted.cs"
                ExpectedReturnCode = 3
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // C# `dynamic` with dynamic code supported, as real .NET runs it: the runtime binder
                // builds its symbol table and binds a property read, a conversion, an overload
                // resolution and a type inference, and `System.Linq.Expressions` compiles the rules.
                // With the switch false the first call site stops before the binder runs (#2349).
                // Measured to exit 0 on real .NET 10 and 11, and each check's perturbed expectation
                // exits with its number.
                FileName = "DynamicMemberAccess.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ModuleHandle_GetDynamicMethod`, the QCall behind
                // `DynamicMethod.GetMethodDescriptor()`. Registered with the switch overridden to
                // true, which is the only way to ask PawPrint to exercise a dynamic-code path --
                // exactly the escape hatch `DynamicCodeSupportedOverride.cs` pins the existence of.
                // The guest's comment explains why the QCall's effect is observable without
                // executing the dynamic method, and what each non-zero exit code means.
                FileName = "DynamicMethodStubFromModule.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The `MethodBase` of a `Reflection.Emit` method's captured frame is the
                // `DynamicMethod` itself, recovered through `RuntimeMethodHandle.GetResolver`.
                // Verified to exit 0 on real .NET 10 and 11.
                FileName = "DynamicMethodFrameMethodBase.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Exception.TargetSite` of an exception thrown in a `Reflection.Emit` method is
                // the `DynamicMethod` itself, and `Exception.Source` names its module's assembly.
                // Verified to exit 0 on real .NET 10 and 11.
                FileName = "DynamicMethodTargetSite.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // What a `Reflection.Emit` method's frame looks like in a rendered stack trace:
                // no qualifying type name, because it has no declaring type. The guest-visible
                // consequence of #988's representation choice, and the one thing that would have
                // caught a fabricated owner.
                FileName = "DynamicMethodStackTrace.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `MethodInfo.Invoke` from its second call onwards, which runs through the
                // `InvokeStub_` dynamic method CoreLib emits. Registered with the dynamic-code
                // switch overridden, like its siblings; real .NET 10, whose default is true, returns
                // 0 from it.
                FileName = "ReflectionInvokeThroughEmittedStub.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `StackTrace.GetStackFramesInternal` reached through an emitted invoke stub, whose
                // frame has CoreLib for its assembly and no declaring type.
                FileName = "StackFrameHelperThroughEmittedStub.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `MethodBase.GetCurrentMethod()` called from a `Reflection.Emit` method is the
                // `DynamicMethod` itself. Verified to exit 0 on real .NET 10 and 11.
                FileName = "DynamicMethodGetCurrentMethod.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `MethodBase.GetCurrentMethod()` invoked through `MethodInfo.Invoke` with the
                // invoker forced to emit from the first call: the caller is CoreLib's emitted
                // `InvokeStub_` dynamic method. Verified to exit 0 on real .NET 10 and 11.
                FileName = "GetCurrentMethodThroughForcedEmitInvoke.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                "Switch.System.Reflection.ForceEmitInvoke", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `MethodInfo.Invoke` of runtime-async methods through the `InvokeStub_` dynamic
                // method, which binds their task-returning thunks. Registered with the dynamic-code
                // switch overridden, like its siblings; verified to exit 0 on real .NET 10 and 11,
                // whose default is true.
                FileName = "RuntimeAsyncReflectionInvokeEmittedStub.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Executing the body of a `Reflection.Emit` method: the first slice that runs the
                // IL rather than only minting, describing or binding it. Registered with the
                // dynamic-code switch overridden, like its siblings.
                FileName = "DynamicMethodInvoke.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // When `DynamicMethod.InitLocals` is read (after minting) and when it stops being
                // read (after the first execution). Registered with the dynamic-code switch
                // overridden, like its siblings.
                FileName = "DynamicMethodInitLocals.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ldstr` whose operand names a `DynamicScope` entry rather than a UserString row,
                // and the object identity that comes with it: interning by value, with the
                // emitting guest's own string as the candidate on a miss, decided at first
                // execution rather than at mint. Registered with the dynamic-code switch
                // overridden, like its siblings. Every expectation was measured against the host's
                // real .NET, which returns 0 for this program.
                FileName = "DynamicMethodStringLiteral.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Type-shaped operands resolved against a `DynamicScope` rather than against
                // metadata: `newarr`, `sizeof`, `isinst`, `castclass`, `box`/`unbox`/`unbox.any`,
                // `initobj`, `ldobj`/`stobj` and `ldelema`, plus the `InvalidProgramException` an
                // operand that does not name a closed type produces. Registered with the
                // dynamic-code switch overridden, like its siblings. Every expectation was measured
                // against the host's real .NET, which returns 0 for this program.
                FileName = "DynamicMethodTypeToken.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `XmlSerializer` over a plain class, down the path that asks the binder for a
                // pregenerated `*.XmlSerializers` assembly. It takes that path only with the
                // dynamic-code switch on; with it off, it interprets the type by reflection.
                FileName = "XmlSerializerRoundTrip.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ldelem <type>` and `stelem <type>` with an operand resolved against a
                // `DynamicScope`: element types of every kind, arrays whose element type is not
                // the operand's, the operands the JIT refuses, scope entries rewritten after
                // `CreateDelegate`, and the `System.Linq.Expressions` compiler, which emits both.
                // Registered with the dynamic-code switch overridden, like its siblings. Measured
                // to exit 0 on real .NET 10 and 11, and each check, perturbed on its own, to exit
                // with its own number on both.
                FileName = "DynamicMethodArrayElementToken.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ldtoken` with a type-shaped operand resolved against a `DynamicScope`. Unlike
                // every other type-shaped opcode, `ldtoken` accepts a type of any shape, so the
                // guest pins an open generic definition, a bare generic parameter and `System.Void`
                // — all three of which `DynamicScopeOperand.closedType` refuses on behalf of the
                // opcodes that do demand a closed type. Registered with the dynamic-code switch
                // overridden, like its siblings. Every expectation was measured against the host's
                // real .NET, which returns 0 for this program.
                FileName = "DynamicMethodLdtoken.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Field-shaped operands resolved against a `DynamicScope` rather than against
                // metadata: all six of `ldfld`/`ldflda`/`stfld`/`ldsfld`/`ldsflda`/`stsfld`, over
                // static and instance fields, a corelib field, a closed generic instantiation, and
                // the two `InvalidProgramException`s an operand that names an open generic
                // definition or the wrong staticness produces. Registered with the dynamic-code
                // switch overridden, like its siblings. Every expectation was measured against the
                // host's real .NET, which returns 0 for this program.
                FileName = "DynamicMethodFieldToken.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ldflda`/`ldfld`/`stfld` of a primitive's own backing field (`System.Int32::m_value`)
                // through a reference to the primitive, which C# never emits: the field is its
                // container, so each acts on the primitive itself. Registered with the dynamic-code
                // switch overridden, like its siblings. Every expectation was measured against the
                // host's real .NET, which returns 0 for this program.
                FileName = "DynamicMethodPrimitiveBackingField.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Method-shaped operands resolved against a `DynamicScope` rather than against
                // metadata: `call` naming a scope entry that is itself a `DynamicMethod`, including
                // a method naming *itself*. Registered with the dynamic-code switch overridden, like
                // its siblings. Every expectation was measured against the host's real .NET, which
                // returns 0 for this program.
                FileName = "DynamicMethodMethodToken.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A `call` naming a `DynamicMethod` the guest never minted itself, which real .NET
                // mints from inside `ResolveToken` by running the guest's `GetMethodDescriptor`.
                // Registered with the dynamic-code switch overridden, like its siblings. Every
                // expectation was measured against the host's real .NET, which returns 0 for this
                // program.
                FileName = "DynamicMethodMintOnDemand.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // PawPrint's side of a recorded divergence -- `Delegate::GetInvokeMethod` answers
                // per exact instantiation where CoreCLR answers per canonical form, so two
                // reference-type instantiations of one generic delegate definition get two
                // handles here and one there. Impure because the differential oracle disagrees by
                // construction: the guest's check 3 returns 3 on real .NET. The pairs both
                // runtimes agree on are asserted in `sourcesPure/DelegateDynamicInvoke.cs`.
                FileName = "DelegateInvokeHandlePerInstantiation.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                // Measured: the guest exits 3 on real .NET and 0 here, which is the divergence
                // itself rather than a PawPrint bug.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A dynamic method whose signature and locals name nominal types: a struct, a
                // class, two enums, constructed generics over a class and a struct definition, a
                // struct array and a byref. `SignatureHelper` spells each with
                // ELEMENT_TYPE_INTERNAL runs naming type handles, which `DynamicSignatureDecoding`
                // reads back. Dynamic-code switch overridden to true like its siblings; verified by
                // hand to exit 0 on real .NET.
                FileName = "DynamicMethodNominalSignature.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Dynamic methods whose `call` and `callvirt` name reflected methods, stored as a
                // bare RuntimeMethodHandle or as a GenericMethodInfo: dispatch, value-type and
                // generic receivers, the three refusals real .NET makes, and the expression
                // interpreter's three-parameter thunk. Dynamic-code switch overridden to true like
                // its siblings; verified by hand to exit 0 on real .NET.
                FileName = "DynamicMethodReflectedCalls.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Stack crawls (GetExecutingAssembly, GetCallingAssembly) whose walk passes a
                // dynamic method's frame: stepped over exactly when it is scoped to CoreLib and
                // named InvokeStub_*, as MethodBase.Invoke's emitted stubs are. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET, in
                // Release and Debug and with tiered compilation off.
                FileName = "StackCrawlThroughDynamicMethod.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A dynamic module's version ID is the runtime's own draw of sixteen
                // secure random bytes, which must move the kernel's pool on, or the
                // next `Guid.NewGuid` would repeat bytes a version ID already used.
                // Nothing else in the guest asks for random bytes.
                FileName = "DynamicModuleVersionIdEntropy.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                // The pool is PawPrint's; a real runtime has no pool to compare.
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        let _, expected =
                            MinipalRandom.coreClrSecureRandomBytes
                                "test"
                                (ThreadId 0)
                                16
                                (KernelConfig.toKernel KernelConfig.Default)

                        (UnixSystem.entropyPool state.Kernel.System)
                        |> shouldEqual (UnixSystem.entropyPool expected.System)
                    )
            }
            {
                // `AppDomain_CreateDynamicAssembly`: the assembly that anonymously hosts every
                // ownerless `DynamicMethod`, and one a guest defines by name. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET.
                FileName = "DynamicAssemblyHosting.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                // PawPrint runs with invariant globalization, which admits no culture
                                // but the invariant one unless this is off; the guest names `fr-FR`.
                                "System.Globalization.PredefinedCulturesOnly", "false"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ModuleBuilder_GetTypeRef`, through `ModuleBuilder.GetTypeMetadataToken`: the
                // TypeRef and AssemblyRef rows a dynamic module gains for types of other
                // assemblies, each deduplicated as CoreCLR's emitter does. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderTypeReferences.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder_DefineType`, through `ModuleBuilder.DefineType`: the TypeDef and
                // InterfaceImpl rows a dynamic module gains, and the emitter's own duplicate check,
                // before any type is created; `assertDefinedTypeRows` checks the rows no guest can
                // read yet. Dynamic-code switch overridden to true like its
                // siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderDefineType.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertDefinedTypeRows
            }
            {
                // `RuntimeTypeHandle_ConstructName` and `RuntimeMethodHandle_ConstructInstantiation`
                // over created types whose names hold characters a type name reserves, which
                // `TypeNameBuilder::EscapeName` escapes. Dynamic-code switch overridden to true like
                // its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeNameReservedCharacters.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `AssemblyNative_GetExportedTypes` on a dynamic assembly, through a created type's
                // `Assembly`, with a type defined and never created, which the QCall must not load.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit
                // 0 on real .NET 10 and 11, and a control making the uncreated type public throws
                // `TypeLoadException` on both.
                FileName = "TypeBuilderGetExportedTypes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `RuntimeModule_GetFullyQualifiedName` on a Reflection.Emit module, through
                // `ModuleBuilder.Name`: `<In Memory Module>`. Dynamic-code switch overridden to
                // true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderNameInMemory.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder_DefineMethod` and `TypeBuilder_SetMethodImpl`, through
                // `MethodBuilder.MetadataToken`: the MethodDef rows a dynamic module gains, before any
                // type is created; `assertDefinedMethodRows` checks the rows no guest can read yet.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit
                // 0 on real .NET 10.
                FileName = "TypeBuilderDefineMethod.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertDefinedMethodRows
            }
            {
                // `ModuleBuilder_GetMemberRefOfMethodInfo`, through
                // `ModuleBuilder.GetMethodMetadataToken`: the MemberRef rows a dynamic module gains for
                // methods of other assemblies, found again rather than added a second time;
                // `assertMemberRefRows` checks the rows no guest can read. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefOfMethodInfo.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMemberRefRows
            }
            {
                // `TypeBuilder_DefineMethodImpl`, through `TypeBuilder.DefineMethodOverride`: the
                // MethodImpl rows a dynamic module gains, one for each call, duplicates included;
                // `assertMethodImplRows` checks the rows no guest can read. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderDefineMethodImpl.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMethodImplRows
            }
            {
                // `TypeBuilder_TermCreateClass`, through `TypeBuilder.CreateType`, for three interfaces
                // without methods, one defined after the others are created; none reaches
                // `SetParentType` or `SetMethodIL`. `assertInterfacesCreated` checks the runtime
                // recorded each as created. Dynamic-code switch overridden to true like its siblings;
                // verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderCreateInterface.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertInterfacesCreated
            }
            {
                // `TypeBuilder_SetMethodIL`, which `TypeBuilder.CreateType` calls for every method, an
                // abstract one included: the bodies run, and `assertMethodBodies` checks the bytes each
                // method's row holds and the local signatures they name. Dynamic-code switch overridden
                // to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderSetMethodIL.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMethodBodies
            }
            {
                // `TypeBuilder_SetMethodIL` for bodies with exception handlers: a typed catch, a
                // finally, a filter, a fault and a catch too long for a small clause, each invoked;
                // `assertExceptionSections` reads the bodies back from the module's image. Dynamic-code
                // switch overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderSetMethodILExceptions.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertExceptionSections
            }
            {
                // `TypeBuilder_DefineField`, through `TypeBuilder.DefineField`: static and instance
                // fields read and written by emitted IL, and a value type's fields; `assertFieldRows`
                // checks the flags the emitter keeps. Dynamic-code switch overridden to true like its
                // siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderDefineField.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertFieldRows
            }
            {
                // `RuntimeTypeHandle_IsVisible` of a dynamic module's created types, and the managed
                // walk of their `TypeBuilder`s. Dynamic-code switch overridden to true like its siblings;
                // measured to exit 0 on real .NET 10 and 11.
                FileName = "TypeBuilderIsVisible.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A `newobj` in a `TypeBuilder` method's body, naming a static method, an abstract
                // method and an abstract class's constructor, each of which the JIT refuses, beside a
                // constructor. Dynamic-code switch overridden to true like its siblings; measured to
                // exit 0 on real .NET 10 and 11.
                FileName = "TypeBuilderNewobjRefusals.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ConstructorInfo.Invoke` of one constructor twice, so that the second runs the
                // `InvokeStub_` dynamic method CoreLib emits, whose body is `newobj` of the reflected
                // constructor. Dynamic-code switch overridden to true like its siblings; measured to exit 0
                // on real .NET 10 and 11.
                FileName = "ReflectionConstructorInvokeTwice.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Each shape of constructor reflection invokes through that stub, three times each.
                // Dynamic-code switch overridden to true like its siblings; measured to exit 0 on real
                // .NET 10 and 11.
                FileName = "ReflectionConstructorInvokeShapes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Each route to the `RefArgs` invoke stub, which reads its arguments as by-ref fields
                // through an `IntPtr*`: property setters, an attribute's named properties, by-ref
                // parameters of a method of few and of many arguments, and of a constructor; each
                // invoked three times. Dynamic-code switch overridden to true like its siblings;
                // measured to exit 0 on real .NET 10 and 11, and a control expecting a wrong
                // written-back `ref` value exits 63 on both.
                FileName = "ReflectionInvokeStubByRefArgs.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A `newobj` in a `DynamicMethod`'s body naming a scope entry: reflected constructors,
                // and each method the JIT refuses to construct with. Dynamic-code switch overridden to
                // true like its siblings; measured to exit 0 on real .NET 10 and 11.
                FileName = "DynamicMethodNewobj.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `DispatchProxy.Create` over an interface with a property, twice: the second `Create`
                // invokes the proxy type's constructor through the invoke stub. Dynamic-code switch
                // overridden to true like its siblings; measured to exit 0 on real .NET 10 and 11.
                FileName = "DispatchProxyPropertyInterface.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `RuntimeTypeHandle_IsVisible` of the dynamic-methods class, reached through CoreLib's
                // internals by name, and of its array type. Dynamic-code switch overridden to true like the
                // other `DynamicMethod` guests; measured to exit 0 on real .NET 10 and 11.
                FileName = "DynamicMethodsClassIsVisible.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `RuntimeTypeHandle_VerifyInterfaceIsImplemented` over a created `TypeBuilder` type
                // and over the dynamic-methods class, on either side. Dynamic-code switch overridden
                // to true like the other `DynamicMethod` guests; measured to exit 0 on real .NET 10
                // and 11.
                FileName = "TypeBuilderVerifyInterfaceIsImplemented.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `RuntimeTypeHandle_GetNumVirtualsAndStaticVirtuals` over created `TypeBuilder` types: an
                // interface counted through the QCall's wrapper, and a class through `GetInterfaceMap`.
                // Dynamic-code switch overridden to true like the other `TypeBuilder` guests; measured to
                // exit 0 on real .NET 10 and 11.
                FileName = "TypeBuilderGetNumVirtualsAndStaticVirtuals.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `MetadataImport.Enum` of a dynamic module's TypeDef, which has no Event rows, then of
                // its compiled base's, through `GetEvents` of a dynamic type deriving from a class with
                // events. Dynamic-code switch overridden to true like its siblings; measured to exit 0
                // on real .NET 10 and 11.
                FileName = "TypeBuilderInheritedEvents.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `DispatchProxy.Create` over an interface with methods only: `ProxyBuilder` asks the
                // interface's events, of which there are none, then emits the proxy type. Dynamic-code
                // switch overridden to true like its siblings; measured to exit 0 on real .NET 10 and 11.
                FileName = "DispatchProxyMethodInterface.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder_DefineProperty` and `TypeBuilder_DefineMethodSemantics`: properties of several
                // types, their accessors, and modules either side of the 25 MethodSemantics rows from which
                // CoreCLR finds a property's accessors in reverse; `assertPropertyRows` reads `Props`' rows.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0 on
                // real .NET 10.
                FileName = "TypeBuilderDefineProperty.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertPropertyRows
            }
            {
                // `DispatchProxy.Create` over an interface with an event of its own, extending an interface
                // with a second: `ProxyBuilder` defines an event on the proxy type for each. Dynamic-code
                // switch overridden to true like its siblings; measured to exit 0 on real .NET 10 and 11 (a
                // control with check 3 inverted exits 3 on both).
                FileName = "DispatchProxyEventInterface.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder_DefineEvent` and the Event association of `TypeBuilder_DefineMethodSemantics`:
                // events of several types, their accessors interleaved with a property's, modules either side
                // of 25 MethodSemantics rows, and what reflection reads back; `assertEventRows` reads the rows
                // no guest can see. Dynamic-code switch overridden
                // to true like its siblings; measured to exit 0 on real .NET 10 and 11 (a control with check
                // 3 inverted exits 3 on both).
                FileName = "TypeBuilderDefineEvent.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertEventRows
            }
            {
                // A property whose accessor is a method of another type of the module: reflection throws
                // ArgumentException for an unrelated type, and resolves a base type's method. Dynamic-code
                // switch overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderPropertyForeignAccessor.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder_DefineCustomAttribute`, through every builder's `SetCustomAttribute`, read back through
                // reflection; `assertCustomAttributeRows` reads the rows of two of its modules. Dynamic-code switch overridden to true like its siblings; measured on real .NET 10 and 11
                // to exit 0, and a control expecting `B`'s seventeenth and eighteenth attributes swapped exits 83 on both.
                FileName = "TypeBuilderCustomAttributes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertCustomAttributeRows
            }
            {
                // The seven pseudo-attributes that set a flag in their owner's row, through every builder's
                // `SetCustomAttribute`; `assertPseudoAttributeFlagRows` reads the rows of three of its modules.
                // Measured on real .NET 10 and 11 to exit 0, and a control expecting `Out` refused on a return
                // parameter exits 47 on both.
                FileName = "TypeBuilderPseudoAttributeFlags.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertPseudoAttributeFlagRows
            }
            {
                // The six pseudo-attributes that the emitter validates and keeps, through `SetCustomAttribute`;
                // `assertValidatedPseudoAttributeRows` reads the rows of its modules. Measured on real .NET 10 and 11 to
                // exit 0, and a control expecting `ClassInterface` with the four-byte enum 0x10001 accepted exits 124
                // on both.
                FileName = "TypeBuilderValidatedPseudoAttributes.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertValidatedPseudoAttributeRows
            }
            {
                // `TypeBuilder_SetConstantValue` through every builder: each element type on each owner, the managed
                // caller's conversions and refusals, second constants and the old blob an empty string keeps, enums,
                // owners out of RID order, accessors, created types, and Castle DynamicProxy's copy of default values;
                // `assertSetConstantRows` reads the rows of `Values` and `Second`. Measured on real .NET 10 and 11 to
                // exit 0, and a control expecting `"abc"` then `""` to read `""` exits 107 on both.
                FileName = "TypeBuilderSetConstant.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertSetConstantRows
            }
            {
                // A string constant of 32768 characters, read back. Measured on real .NET 10 and 11 to exit 0, and a
                // control inverting the equality exits 2 on both.
                FileName = "TypeBuilderSetConstantLongString.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // An emitted attribute's named fields of type `Type`, `int[]` and an enum. Dynamic-code switch overridden
                // to true like its siblings; measured on real .NET 10 and 11 to exit 0, and a control expecting another
                // type exits 1 on both.
                FileName = "TypeBuilderCustomAttributeNamedArguments.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Emitted blobs no compiler writes: booleans of bytes other than 0 and 1, and type names with an embedded
                // NUL or naming no type. Dynamic-code switch overridden to true like its siblings; measured on real .NET
                // 10 and 11 to exit 0.
                FileName = "TypeBuilderCustomAttributeRawArguments.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // An emitted attribute whose constructor takes `object`, instantiated through `GetCustomAttributes`.
                // Dynamic-code switch overridden to true like its siblings; measured on real .NET 10 and 11 to exit 0,
                // and a control expecting 6 exits 1 on both.
                FileName = "TypeBuilderCustomAttributeTaggedObject.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // An emitted attribute whose type is `GenAttribute<int>`, instantiated through `GetCustomAttributes`.
                // Dynamic-code switch overridden to true like its siblings; measured on real .NET 10 and 11 to exit 0,
                // and a control expecting 5 exits 1 on both.
                FileName = "TypeBuilderCustomAttributeGenericInstance.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // An emitted attribute whose constructor is one of the open `GenAttribute<>`, which fails every read of
                // its owner's attributes (#2257). Dynamic-code switch overridden to true like its siblings; measured on
                // real .NET 10 and 11 to exit 0, and controls expecting the first read's exception unwrapped and the
                // last's wrapped exit 1 and 8 on both.
                FileName = "TypeBuilderCustomAttributeOpenGenericIsDefined.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `DispatchProxy.Create` over an internal interface, which applies `IgnoresAccessChecksToAttribute` to
                // the proxy's assembly; check 4 reads it. Dynamic-code switch overridden to true like its siblings;
                // measured on real .NET 10 and 11 to exit 0, and a control with the interface made public exits 4 on both.
                FileName = "DispatchProxyInternalInterface.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `MethodBuilder.DefineParameter` and `ConstructorBuilder.DefineParameter`, read back through
                // reflection; `assertParamRows` reads the Param rows of three of its modules. Dynamic-code switch
                // overridden to true like its siblings; measured on real .NET 10 and 11 to exit 0, and a control
                // naming `Slide`'s first row the winner exits 80 on both.
                FileName = "TypeBuilderDefineParameter.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertParamRows
            }
            {
                // A static virtual call over a type with several matching MethodImpl rows, in modules either
                // side of the 25 MethodImpl rows from which CoreCLR finds a type's rows in reverse;
                // `assertStaticVirtualOverrideModules` checks each module's row count. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10 and 11.
                FileName = "TypeBuilderStaticVirtualOverrideOrder.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertStaticVirtualOverrideModules
            }
            {
                // `ModuleBuilder_GetStringConstant`, through `ldstr` and `GetStringMetadataToken`: the
                // tokens are `#US` offsets, the same string is one entry, and emitted methods load the
                // strings; `assertUserStrings` reads the heap's entries. Dynamic-code switch overridden
                // to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderStringConstant.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertUserStrings
            }
            {
                // `TypeBuilder_AddInterfaceImpl`, through `TypeBuilder.AddInterfaceImplementation`: an
                // interface of another assembly and one of the module added after `DefineType`, one of
                // them twice; `assertInterfaceImplRows` checks the duplicates the emitter skips. Dynamic-
                // code switch overridden to true like its siblings; verified by hand to exit 0 on real
                // .NET 10.
                FileName = "TypeBuilderAddInterfaceImpl.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertInterfaceImplRows
            }
            {
                // `Type.GetInterfaces()` on a generic definition `TypeBuilder` made, whose two
                // InterfaceImpl rows leave `IC<T>`'s parents to expansion, and on an instantiation of
                // it. Dynamic-code switch overridden to true like its siblings; verified by hand to exit
                // 0 on real .NET 10 and 11.
                FileName = "TypeBuilderGenericGetInterfaces.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Type.GetInterfaceMap` over created types: a proxy-shaped MethodImpl naming a private
                // method, an implicit implementation by name, and an abstract class implementing nothing,
                // whose row has no target. Dynamic-code switch overridden to true like its siblings;
                // verified by hand to exit 0 on real .NET 10 and 11.
                FileName = "TypeBuilderGetInterfaceMap.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `ModuleBuilder_GetTokenFromTypeSpec`, through `castclass` and `isinst` naming generic
                // instantiations: each signature one TypeSpec row, found before it is added;
                // `assertTypeSpecRows` reads the rows. Dynamic-code switch overridden to true like its
                // siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderTypeSpec.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertTypeSpecRows
            }
            {
                // `ModuleBuilder_GetMemberRefFromSignature`, through calls to members of `List<int>`:
                // each a MemberRef whose parent is the instantiation's TypeSpec, found before it is
                // added; `assertMemberRefsOfTypeSpec` reads the rows. Dynamic-code switch overridden to
                // true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefFromSignature.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMemberRefsOfTypeSpec
            }
            {
                // `TypeBuilder_DefineMethodSpec`, through calls to instantiations of generic methods: a
                // MemberRef to each definition, whose parent is a TypeRef or a TypeSpec, then a MethodSpec
                // for each instantiation, found before it is added; `assertMethodSpecRows` reads the
                // rows. Dynamic-code switch overridden to true like its siblings; verified by hand to exit
                // 0 on real .NET 10.
                FileName = "ModuleBuilderDefineMethodSpec.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMethodSpecRows
            }
            {
                // `ModuleBuilder_GetMemberRefFromSignature` and `TypeBuilder_DefineMethodSpec`, through calls to
                // methods of an instantiation of the module's own generic type, before and after the type is
                // created: each a MemberRef under the instantiation's TypeSpec, found again after;
                // `assertOwnGenericTypeMemberRefRows` reads the rows and operands. Dynamic-code switch overridden
                // to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefOfOwnGenericType.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertOwnGenericTypeMemberRefRows
            }
            {
                // `ModuleBuilder_GetMemberRefOfMethodInfo` for signatures that name CoreLib types by
                // TypeDef, which the emitter translates into TypeRefs of the dynamic module;
                // `assertTranslatedSignatureRows` reads the rows. Dynamic-code switch overridden to true
                // like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefTranslatedSignature.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertTranslatedSignatureRows
            }
            {
                // `ModuleBuilder_GetMemberRefOfMethodInfo` for signatures that name types of other
                // assemblies by TypeRef, which the emitter translates by copying each TypeRef's
                // AssemblyRef; `assertTranslatedTypeRefRows` reads the rows. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefTranslatedTypeRef.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertTranslatedTypeRefRows
            }
            {
                // `ModuleBuilder_GetMemberRefOfFieldInfo`, through `ldsfld` and `GetFieldMetadataToken`:
                // each field's signature translated into the dynamic module, and a field of an
                // instantiation a member of its TypeSpec; `assertFieldRefRows` reads the rows. Dynamic-code switch overridden to true like its
                // siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefOfFieldInfo.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertFieldRefRows
            }
            {
                // A dynamic module's references to its own created types: the type's TypeDef found by
                // name, and its method's and field's own tokens, through which a second type's method
                // then runs; `assertOwnTypeRefRows` reads the rows. Dynamic-code switch overridden to true
                // like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderOwnTypeReferences.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertOwnTypeRefRows
            }
            {
                // One dynamic module's references to another's FieldBuilders, MethodBuilder and
                // ConstructorBuilder (`ModuleBuilder_GetMemberRef`), which the created type's members find
                // again and through which a method of the referring module then runs, and to members of an
                // instantiation of the other's generic TypeBuilder; `assertMemberRefOfBuilderRows` reads
                // the rows. Dynamic-code switch overridden to true like its siblings; verified by hand
                // to exit 0 on real .NET 10.
                FileName = "ModuleBuilderMemberRefOfBuilder.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMemberRefOfBuilderRows
            }
            {
                // A dynamic module's references to members of instantiations of its own generic type, before
                // and after it is created, through which a second type's methods then run, and to another
                // module's generic FieldBuilder; `assertSelfReferenceRows` reads the rows. Dynamic-code
                // switch overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "ModuleBuilderSelfReferences.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertSelfReferenceRows
            }
            {
                // A dynamic module's references to members of its own created types under the types' TypeDefs:
                // instantiations of a created type's generic methods through its `MethodInfo`s, and a method, a
                // field and a constructor through user-derived members, each found again, through which a
                // third type's methods then run; `assertOwnTypeDefMemberRefRows` reads the rows and operands.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0 on real
                // .NET 10.
                FileName = "ModuleBuilderMemberRefOfOwnTypeDef.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertOwnTypeDefMemberRefRows
            }
            {
                // `RuntimeMethodHandle_GetMethodBody` for the methods of a created type: a body with
                // locals, one pinned, a catch and a finally, and an abstract method's absence of one.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10 and 11.
                FileName = "TypeBuilderGetMethodBody.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder.CreateType` called again after it threw partway, once `SetMethodIL` has
                // given the earlier methods their bodies: the retry refuses to bake a released body
                // again, and gives an abstract method its empty one again, which sets none. Dynamic-code
                // switch overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderCreateTypeRetry.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A generic TypeBuilder's parameters, which `TypeBuilder_DefineGenericParam` adds when
                // `CreateType` runs, the created generic type definition, and an instantiation of it;
                // `assertGenericParamRows` reads the rows. Dynamic-code switch overridden to true like its
                // siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderDefineGenericParam.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertGenericParamRows
            }
            {
                // A generic TypeBuilder's parameters' constraints, which `TypeBuilder_DefineGenericParam`
                // adds as GenericParamConstraint rows, naming a TypeDef, TypeRefs and TypeSpecs; the
                // created type reports them, an instantiation satisfying them runs, and a method calls
                // through `T : IComparable<T>`. `assertGenericParamConstraintRows` reads the rows.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10.
                FileName = "TypeBuilderGenericParamConstraints.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertGenericParamConstraintRows
            }
            {
                // A generic MethodBuilder's parameters, which `TypeBuilder_DefineGenericParam` adds when
                // the method is given its token, and `TypeBuilder_DefineMethodSpec` with a MethodDef
                // parent for calls to its instantiations; `assertGenericMethodRows` reads the rows.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10.
                FileName = "TypeBuilderGenericMethod.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertGenericMethodRows
            }
            {
                // A generic method of a generic type that `CreateType` gives its token: its parameter's
                // GenericParam row follows the type's, out of owner order, and an instantiation runs.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10.
                FileName = "TypeBuilderMixedParamsMethodAfterType.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMixedParamsMethodAfterType
            }
            {
                // A generic method of a generic type given its token before `CreateType`: its
                // parameter's GenericParam row precedes the type's, out of owner order, and an
                // instantiation runs.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10.
                FileName = "TypeBuilderMixedParamsMethodBeforeType.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMixedParamsMethodBeforeType
            }
            {
                // A generic method of a generic type, and a generic type created after it whose
                // parameter's GenericParam row is out of owner order; an instantiation of each runs.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10.
                FileName = "TypeBuilderMixedParamsLaterGenericType.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMixedParamsLaterGenericType
            }
            {
                // A generic method of a type that is not generic, and a generic type created after it
                // whose parameter's GenericParam row is out of owner order, calling the method with its
                // own parameter as the argument; both run.
                // Dynamic-code switch overridden to true like its siblings; verified by hand to exit 0
                // on real .NET 10.
                FileName = "TypeBuilderMixedParamsGenericMethodThenType.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = Some assertMixedParamsGenericMethodThenType
            }
            {
                // `MakeGenericType` refuses an instantiation of a created dynamic type whose arguments
                // break its parameters' constraints, as for any other type. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderGenericParamConstraintViolated.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Issue #2091's guest, the acceptance case of `docs/plans/2026-11-04-type-builder.md`: it
                // defines a type with `TypeBuilder`, creates it, instantiates it with
                // `Activator.CreateInstance` and calls it through an interface. Dynamic-code switch
                // overridden to true like its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderInterfaceOverride.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `TypeBuilder_SetParentType`, which `TypeBuilder.CreateType` calls for a type with a
                // parent: two static classes, one of them reparented after `DefineType`, and a value
                // type, none of which reaches `SetMethodIL`. Dynamic-code switch overridden to true like
                // its siblings; verified by hand to exit 0 on real .NET 10.
                FileName = "TypeBuilderSetParent.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Scope entries rewritten through private reflection after CreateDelegate: null,
                // truncated and wrong-kind entries in method, field and type position, and the
                // null and open contexts of GenericMethodInfo and GenericFieldInfo, each with the
                // exception and message real .NET raises. Dynamic-code switch overridden to true
                // like its siblings; verified by hand to exit 0 on real .NET.
                FileName = "DynamicScopeRewrittenEntries.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same rewrites made *before* CreateDelegate, which compiles nothing: method,
                // field, type, type-tagged ldtoken, ldstr and catch-clause slots, each broken
                // before minting (raised at the first invocation) or broken and then repaired
                // (runs), and the signature slot, which CreateDelegate itself reads. Dynamic-code
                // switch overridden to true like its siblings; verified by hand to exit 0 on real
                // .NET.
                FileName = "DynamicScopeRewrittenBeforeMint.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Delegate_BindToMethodInfo`, the QCall behind `DynamicMethod.CreateDelegate`.
                // Registered with the dynamic-code switch overridden to true, like its
                // `ModuleHandle_GetDynamicMethod` sibling above. The guest walks every binding
                // shape a dynamic method can produce and names what each non-zero exit code means.
                FileName = "DynamicMethodDelegateBinding.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The other half of the same QCall: that the `_methodPtr` it writes is the *bound
                // method's* identity rather than a constant or a per-binding one. Separate from
                // the case above because nothing there compares two delegates, so nothing there
                // can observe `_methodPtr` at all.
                FileName = "DynamicMethodDelegateIdentity.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Delegate.Method` on a delegate bound to a dynamic method. It is the one route
                // to `Delegate_FindMethodHandle` that does *not* reach that QCall: the MethodInfo
                // is cached in `_methodBase` by `DynamicMethod.CreateDelegate`, so
                // `Delegate.GetMethodImpl` answers from there. Registered so that the handler's
                // `FunctionPointerTarget.Dynamic` refusal stays unreachable — the short-circuit
                // lives in interpreted CoreLib IL, which nothing in PawPrint enforces.
                FileName = "DelegateMethodOnDynamicMethod.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext =
                    AppContextProperties.ofMap (
                        Map.ofList
                            [
                                "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                            ]
                    )
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `SystemNative_GetCwd` must classify its error returns before
                // resolving the caller's buffer to storage, because the C
                // decides them without dereferencing it. Impure because the
                // guest passes a pointer that addresses nothing: safe under
                // PawPrint by construction, but not something to hand the
                // in-process real runtime in the differential harness.
                FileName = "GetCwdNoDereferenceErrors.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Console.WriteLine("Hello, world!")` exercises the full
                // BCL stdio stack end-to-end: `Console::get_Out` descends
                // `ConsolePal::OpenStandardOutput → Interop.Sys.Dup`, then
                // the `StreamWriter` flush descends `Interop.Sys.Write`.
                // Both shims are intercepted by PawPrint's
                // FileDescriptorRegistry / EmulatedKernel. We assert on
                // the bytes the guest actually appended to the stdout
                // log, not just the exit code — a regression in the
                // encoder, the StreamWriter buffer, or the SystemNative
                // pointer decode would not change the exit code (the
                // `return 1;` runs unconditionally) but would corrupt
                // these bytes.
                FileName = "WriteLine.cs"
                ExpectedReturnCode = 1
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                        |> Seq.toArray
                        |> shouldEqual (System.Text.Encoding.UTF8.GetBytes "Hello, world!\n")

                        OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                        |> Seq.length
                        |> shouldEqual 0
                    )
            }
            {
                // A host-configured `KernelConfig.ProcessorCount` must actually
                // reach the guest, and must do so before the entry type's
                // `.cctor` runs — CoreLib latches `Environment.ProcessorCount`
                // into a static on first read, so applying the configuration any
                // later than `Program.prepare` does would leave a guest that
                // reads it during static initialisation observing the default.
                // 4 rather than 1 so that a regression to "always the default"
                // is a failure rather than a coincidence.
                FileName = "ProcessorCountConfigured.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 4
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The wall clock the guest observes through `DateTime.UtcNow`
                // boots at the Unix epoch by default. That is a replay-contract
                // value rather than an implementation detail, and the pure test
                // cannot pin it: pure cases are cross-checked against the real
                // runtime, which reports today's date.
                FileName = "DateTimeUtcNowEpochDefault.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // PawPrint places guest threads round-robin over the simulated
                // cores, so with four of them the entry thread and its workers
                // observe distinct `Thread.GetCurrentProcessorId()` values. The
                // pure `ThreadGetCurrentProcessorId.cs` cannot pin any of this:
                // it is cross-checked against the real runtime, where the value
                // comes from the host's `sched_getcpu` (or, on macOS, from a
                // managed-thread-id fallback that is not bounded by the core
                // count at all). 4 rather than 1 so that a regression to
                // "always core 0" is a failure rather than a coincidence.
                // `TestCpuPlacement` covers the placement policy itself.
                FileName = "SchedGetCpuPlacement.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 4
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The kernel answers `sched_getcpu` only for a thread it records as
                // running, and a park takes a thread off its processor, so this
                // checks that the driver reports a thread again after it parks:
                // once with another thread stepping before the wake, and once
                // with none. Two processors, so the threads are not all on one.
                FileName = "ProcessorIdAfterPark.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 2
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `DOTNET_PROCESSOR_COUNT` above the machine's count: the guest
                // reads 8 from `Environment.ProcessorCount`, but every thread is
                // placed on one of the machine's two processors, because a real
                // kernel never reports a processor the machine lacks. CoreLib
                // reduces every processor ID modulo its own count, so
                // `ArrayPool<byte>.Shared`'s per-core partitions still
                // round-trip. Exit code 8 * 10 + 1: the knob's count, and the
                // largest processor ID any of nine threads saw.
                FileName = "ProcessorIdWithinMachine.cs"
                ExpectedReturnCode = 81
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 2
                        Environment = [ "DOTNET_PROCESSOR_COUNT=8" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The other way round: a knob below the machine's count lowers
                // `Environment.ProcessorCount` to 2, and nine threads still
                // spread over all eight of the machine's processors, so IDs up
                // to 7 appear. Exit code 2 * 10 + 7.
                FileName = "ProcessorIdWithinMachine.cs"
                ExpectedReturnCode = 27
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 8
                        Environment = [ "DOTNET_PROCESSOR_COUNT=2" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same entry point under the Darwin flavour, whose libc has
                // no `sched_getcpu`: the shim answers -1, and CoreLib falls back
                // to the managed thread id. Four processors, as above, so that a
                // placement leaking through is a processor index the guest can
                // tell apart from a managed thread id. Compared against the real
                // runtime on a Darwin host, which asserts the fallback too.
                FileName = "SchedGetCpuDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                        ProcessorCount = 4
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The monotonic clock the guest observes through `Stopwatch`
                // boots at zero, and is the same clock `Environment.TickCount64`
                // reads. It moves in whole milliseconds at the current
                // instruction cost — a property of the rate rather than of the
                // clock's 100 ns unit; see the guest for what that means for
                // these assertions. Those are
                // replay-contract facts the pure `StopwatchElapsed.cs` cannot
                // pin: it is cross-checked against the real runtime, whose
                // CLOCK_MONOTONIC counts from an unspecified origin at
                // nanosecond resolution. `TestMonotonicTimestamp` covers the
                // scaling arithmetic itself; this covers the chain from
                // `SystemNative_GetTimestamp` out to guest-visible `Stopwatch`.
                FileName = "StopwatchTimestampGranularity.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Same guest observation, but with the host moving the boot
                // instant to 2023-11-14T00:00:00Z. Covers the whole chain
                // (`KernelConfig.WallClockEpochMs` -> `withWallClockEpochMs` ->
                // `systemTimeAsTicks` -> `SystemNative_GetSystemTimeAsTicks`),
                // where `TestSystemTimeAsTicks` covers the tick arithmetic
                // itself.
                FileName = "DateTimeUtcNowEpochConfigured.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        WallClockEpochMs = 1_699_920_000_000L
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Same guest, reached the other way: the count comes from the
                // guest-visible `DOTNET_PROCESSOR_COUNT` knob rather than from
                // `KernelConfig.ProcessorCount`, which stays at its default.
                // Covers the whole chain (env overlay -> kernel table ->
                // `effectiveProcessorCount` -> the native handler), where
                // `TestEffectiveProcessorCount` covers the resolution rules
                // themselves.
                FileName = "ProcessorCountConfigured.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        Environment = [ "DOTNET_PROCESSOR_COUNT=4" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A knob set after an empty environment entry: CLRConfig's
                // startup walk of the environment block stopped at the empty
                // entry, so the knob reads as unset and the configured count of
                // 3 stands, though the PAL lookup still sees the variable.
                FileName = "ClrConfigCacheStopsAtEmptyEntry.cs"
                ExpectedReturnCode = 3
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 3
                        Environment = [ "" ; "DOTNET_PROCESSOR_COUNT=5" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `DOTNET_DisableConfigCache` switches that walk off, so every
                // knob is looked up in full and the variable is seen.
                FileName = "ClrConfigCacheStopsAtEmptyEntry.cs"
                ExpectedReturnCode = 5
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 3
                        Environment = [ "DOTNET_DisableConfigCache=1" ; "" ; "DOTNET_PROCESSOR_COUNT=5" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The walk's record of knob names is a 256-bit Bloom filter,
                // and `XR` shares `PROCESSOR_COUNT`'s bit, so recording `XR`
                // makes CLRConfig look `PROCESSOR_COUNT` up in full too.
                FileName = "ClrConfigCacheStopsAtEmptyEntry.cs"
                ExpectedReturnCode = 5
                KernelConfig =
                    { KernelConfig.Default with
                        ProcessorCount = 3
                        Environment = [ "DOTNET_XR=1" ; "" ; "DOTNET_PROCESSOR_COUNT=5" ]
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Environment.Exit` from the entry thread. Exercises the same
                // `ProcessExit` path as `ExitFromWorker.cs` below, but with the
                // caller being the thread whose return would otherwise have
                // supplied the exit code: `Main` goes on to `return 100`, so a
                // regression that let the guest keep running past `_Exit` would
                // surface as exit code 100 instead of 1.
                FileName = "InstaQuit.cs"
                ExpectedReturnCode = 1
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Exercises Environment.Exit called from a worker thread: the whole process
                // must terminate with the worker's exit code, not just that worker thread.
                FileName = "ExitFromWorker.cs"
                ExpectedReturnCode = 7
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Exercises the SystemNative_Write success path: a guest that
                // DllImports SystemNative_Write directly and pushes a few
                // bytes at stdout. The pure-source test only covers the
                // error paths (negative size, bad fd, zero size); the
                // success path is impure because it appends to the
                // interpreter's `OutputLog` and we want to assert directly
                // on those bytes rather than try to capture the test
                // runner's real stdout. The guest returns 0 on success
                // (positive return from `Write`), so a regression in the
                // handler's return value or pointer decoding also surfaces
                // as a wrong exit code.
                FileName = "SystemNativeWriteSuccess.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        // The guest writes the literal "hi\n" (3 bytes) to
                        // fd 1. If the handler decoded the pointer wrong,
                        // we'd see garbage or fewer bytes here.
                        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                        |> Seq.toArray
                        |> shouldEqual [| 0x68uy ; 0x69uy ; 0x0Auy |]

                        OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                        |> fun bytes -> bytes.Length
                        |> shouldEqual 0
                    )
            }
            {
                // Exercises the SystemNative_Close / SystemNative_Dup handler
                // pair end-to-end against the PawPrint FileDescriptorRegistry:
                // close of an invalid fd, close of a freshly-duped fd, the
                // double-close EBADF path, and the lowest-free gap-fill after
                // a close. Impure because the real CLR's multi-threaded fd
                // activity races the close + dup window in the NUnit test
                // process; the interpreter's deterministic single-threaded fd
                // table makes the assertions stable. The registry-level
                // invariants are independently covered by
                // TestFileDescriptorRegistry's property tests; this test
                // verifies the wiring from the P/Invoke handler through to the
                // registry.
                FileName = "SystemNativeClose.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Writes through descriptors produced by `dup(2)` and asserts
                // the bytes land under the role of the *shared* open file
                // description, not under some default. A wiring regression
                // that lost the role on the dup path — routing every duped
                // descriptor to stdout, say — is invisible to the registry's
                // own property tests, which never reach the Write handler.
                //
                // PawPrint-only because OutputLog has no real-runtime
                // counterpart; the cross-runtime half of this contract is
                // sourcesPure/SystemNativeDupWrite.cs, which asserts the same
                // routing through return values without emitting bytes.
                FileName = "SystemNativeDupWriteRole.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput state.Kernel.OutputLog
                        |> Seq.toArray
                        |> shouldEqual [| 0x61uy ; 0x62uy |]

                        OutputLogEntry.bytesFor FileDescriptorRole.StandardError state.Kernel.OutputLog
                        |> Seq.toArray
                        |> shouldEqual [| 0x7Auy |]
                    )
            }
            {
                // Exercises SystemNative_ConvertErrorPlatformToPal, the point
                // at which PawPrint's raw errno vocabulary becomes the
                // platform-independent `Interop.Error` CoreLib branches on.
                // Impure because the PAL values
                // are platform-independent but the *mapping* is not, because
                // the real shim is compiled against one platform's <errno.h>
                // (raw 39 is ENOTEMPTY on Linux, EDESTADDRREQ on Darwin). A
                // cross-runtime oracle would therefore be asserting a
                // host-specific fact. Covers both arms of the handler's
                // return-type match: the enum CoreLib declares and the plain
                // `int` a hand-rolled P/Invoke would use.
                FileName = "SystemNativeConvertErrorPlatformToPal.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The signo table under the Darwin flavour: the three
                // `PosixSignal` members whose number differs from Linux's,
                // and the ceiling (NSIG = 32, since Darwin has no SIGRTMAX).
                // Impure because the answer is a fact about the configured
                // kernel, not the host; the agreeing rows are in
                // `sourcesPure/SystemNativeGetPlatformSignalNumber.cs`.
                FileName = "SystemNativeGetPlatformSignalNumberDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // The same entry point under the Linux flavour, set
                // explicitly rather than inherited from the default so that
                // the registration says which column it pins.
                FileName = "SystemNativeGetPlatformSignalNumberLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Enable/Disable/HandleNonCanceled under the Darwin flavour,
                // on the signos whose identity differs from Linux's: 17 is
                // SIGSTOP there (uncatchable), 19 is SIGCONT, 29 is SIGINFO
                // and 23 is SIGIO (both discarded by default, and neither
                // named by the PAL's switch), and 32 passes the PAL's
                // ceiling without being a signal Darwin has.
                FileName = "SystemNativePosixSignalHandlingDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        // SIGINFO and SIGIO took the PAL's default arm, which
                        // restored SIG_DFL: no later occurrence reaches
                        // managed code. SIGURG has an explicit arm and keeps
                        // System.Native's handler.
                        caughtBySystemNative state |> shouldEqual (Set.ofList [ Signal.SIGURG ])
                    )
            }
            {
                // The Linux column of the same rows, including glibc's
                // refusal to install a handler for its reserved 32 and 33.
                FileName = "SystemNativePosixSignalHandlingLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        // SIGCHLD and SIGURG both have explicit arms in the
                        // PAL's switch, so handling them leaves their
                        // handlers installed; SIGRTMAX was disabled by the
                        // guest itself.
                        caughtBySystemNative state
                        |> shouldEqual (Set.ofList [ Signal.SIGCHLD ; Signal.SIGURG ])
                    )
            }
            {
                // libc's kill(2) to the process itself under the Darwin
                // flavour, on numbers that would end the run under Linux's
                // numbering: the handler must read the signal under the
                // configured platform's.
                FileName = "LibcKillDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        // Discarded when they were sent, not left for a
                        // handler to be registered for.
                        SignalState.pending state.Kernel.Signals |> shouldEqual []
                    )
            }
            {
                // libc's pthread_sigmask, sigprocmask and sigpending under the
                // Linux flavour: a raised SIGTERM held back by the main
                // thread's mask, pending, and delivered once unblocked.
                FileName = "LibcSignalMaskLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        SignalState.pending state.Kernel.Signals |> shouldEqual []

                        SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                        |> shouldEqual SignalMask.empty
                    )
            }
            {
                // The Darwin column of the same: its numbering of `how`, its
                // 32-bit set, and the bit 31 it keeps, which the main thread
                // still blocks at the end.
                FileName = "LibcSignalMaskDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        SignalState.pending state.Kernel.Signals |> shouldEqual []

                        SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                        |> SignalMask.toWord
                        |> shouldEqual 0x80000000UL
                    )
            }
            {
                // libc's kill(2) sending SIGCONT, at its default, to the
                // process itself under the Linux flavour, and raise(3) raising
                // it at the main thread while that blocks it, which then
                // unblocks it: the process is not stopped, so the signal is
                // consumed as it is taken, and the process carries on to its
                // own exit code.
                FileName = "LibcKillDefaultContinueLinux.cs"
                ExpectedReturnCode = 42
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        SignalState.pending state.Kernel.Signals |> shouldEqual []

                        SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                        |> shouldEqual SignalMask.empty
                    )
            }
            {
                // The Darwin column of the same, where SIGCONT is 19, which
                // is SIGSTOP under Linux's numbering.
                FileName = "LibcKillDefaultContinueDarwin.cs"
                ExpectedReturnCode = 42
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        SignalState.pending state.Kernel.Signals |> shouldEqual []

                        SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                        |> shouldEqual SignalMask.empty
                    )
            }
            {
                // libc's sigsuspend and pause under the Linux flavour: a
                // SIGTERM pending as sigsuspend is called, one sent during it,
                // and one ending a pause. Each call fails with EINTR once the
                // handler has run, and the mask is then what it was before.
                FileName = "LibcSigsuspendLinux.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.linuxX64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        SignalState.pending state.Kernel.Signals |> shouldEqual []

                        SignalState.threadsWithMasksToRestore state.Kernel.Signals
                        |> shouldEqual Set.empty

                        SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                        |> SignalMask.toWord
                        |> shouldEqual 0x1UL
                    )
            }
            {
                // The Darwin column of the same: its numbering of `how` and
                // its 32-bit set.
                FileName = "LibcSigsuspendDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        SignalState.pending state.Kernel.Signals |> shouldEqual []

                        SignalState.threadsWithMasksToRestore state.Kernel.Signals
                        |> shouldEqual Set.empty

                        SignalState.maskOf state.Kernel.Leader state.Kernel.Signals
                        |> SignalMask.toWord
                        |> shouldEqual 0x1UL
                    )
            }
            {
                // libc's raise(3) under the Darwin flavour, from the main
                // thread and another, on numbers that would end the run under
                // Linux's numbering: the handler must read the signal under
                // the configured platform's.
                FileName = "LibcRaiseDarwin.cs"
                ExpectedReturnCode = 0
                KernelConfig =
                    { KernelConfig.Default with
                        UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    }
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.WhenHostMatchesEmulatedFlavour
                ExpectsUnhandledException = false
                AssertTerminalState =
                    Some (fun state ->
                        // Discarded when they were raised.
                        SignalState.pending state.Kernel.Signals |> shouldEqual []
                    )
            }
            {
                // Exercises the SystemNative_IsATty PawPrint handler against
                // standard fds, a freshly-duped fd, and a closed fd. Lives in
                // sourcesImpure because the real CLR's IsATty answer depends
                // on whether the test process happens to have a TTY attached
                // to its standard streams, which races with how a developer
                // happens to run NUnit; PawPrint's headless-process model
                // makes the answer stable by construction.
                FileName = "SystemNativeIsATty.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // PawPrint reports every GCMemoryInfo field as zero, for every GCKind,
                // because the interpreter never collects. That is emphatically not a
                // property of the real runtime, so it cannot be asserted in a
                // sourcesPure case (which is diffed against the real runtime's exit
                // code); it belongs here, where the expected code is PawPrint's alone.
                // sourcesPure/GCGetMemoryInfo.cs carries the cross-runtime half.
                FileName = "GCMemoryInfoAllZero.cs"
                ExpectedReturnCode = 42
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A byref to a `[ThreadStatic]` field taken on thread A still addresses A's
                // slot when dereferenced on thread B, because `ldsflda` bakes the owning thread
                // into the pointer rather than re-resolving it at each access. That is a real
                // CLI fact, but it cannot be a differential case: the only way to move a byref
                // across a thread boundary in C# is through a raw pointer, and a .NET 9+
                // thread-static lives in a movable GC-heap block, so on the real runtime the
                // program is undefined behaviour - and it really does misbehave in-process
                // under the suite's allocation pressure. PawPrint's byrefs are symbolic and
                // never move. See the file's own comment, plus the unit property in
                // `TestThreadStatics.fs`; `sourcesPure/ThreadStaticIsolation.cs` carries the
                // cross-runtime half of the thread-static contract.
                FileName = "ThreadStaticByrefAcrossThreads.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Assembly.Location` is empty for every assembly, because under
                // PawPrint no assembly has a file the guest could reach — the
                // same state CoreCLR reports for a byte-array load or a
                // single-file-published app. Deliberately not a differential
                // case: the real runtime is launched from a real .dll and
                // reports its path, so there is no cross-runtime fact here.
                // Recorded in docs/divergences.md.
                FileName = "AssemblyLocationEmpty.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // A module's fully qualified name and its `Name` are both `<Unknown>`, CoreCLR's
                // answer for an image with no path, for the same reason an assembly's location
                // is empty above; the real runtime reports the .dll's path, so there is no
                // cross-runtime fact here. Recorded in docs/divergences.md.
                FileName = "ModuleFullyQualifiedNameUnknown.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // Which message a negative-length `newarr` reports. CoreCLR has two answers,
                // picked by the allocation helper the JIT emitted for the element type, and
                // for `string[]` on a 64-bit target it picks the one PawPrint does *not*
                // reproduce — so there is no cross-runtime fact here, only PawPrint's own
                // choice of the `AllocateSzArray` message. The exception *type*, which both
                // runtimes agree on, is asserted differentially in
                // `sourcesPure/NewarrLengthValidation.cs`. Recorded in docs/divergences.md.
                FileName = "NewarrNegativeLengthMessage.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
            {
                // `Unsafe.ByteOffset` between byrefs more than 2^31 bytes apart, which is the
                // guest-visible face of the projection walk's byte-offset accumulation.
                //
                // Impure not because the two runtimes disagree — they agree exactly, and the
                // expected values were measured on real .NET — but because displacing a byref
                // that far past a stack local is undefined behaviour, so the *oracle* is
                // non-deterministic: measured, this guest died with an AccessViolationException
                // roughly one run in ten on real .NET while never returning a different answer.
                // A differential registration would be flaky for a reason unrelated to the code
                // under test. The guest's own comment carries the measurement.
                FileName = "UnsafeByteOffsetInt32Overflow.cs"
                ExpectedReturnCode = 0
                KernelConfig = KernelConfig.Default
                AppContext = AppContextProperties.empty
                Oracle = OraclePolicy.Never
                ExpectsUnhandledException = false
                AssertTerminalState = None
            }
        ]

    /// The registered cases on one runtime. Each case carries its own expected ending, so a case
    /// that ends differently on two runtimes is registered once in each runtime's arm.
    type ImpureCasesOnRuntime =
        {
            /// The cases that run under PawPrint on this runtime.
            Run : EndToEndTestCase list
            /// The cases PawPrint is not expected to run correctly on this runtime, each with why
            /// it is parked, what would un-park it, and how it was verified to behave on real .NET.
            Parked : (EndToEndTestCase * string) list
        }

    /// The cases of `registeredEverywhere` parked on .NET 11, by file name, each with why it is parked
    /// there and what would un-park it.
    let parkedOnNet11 : Map<string, string> = Map.empty

    /// The cases of `registeredEverywhere` parked on .NET 11 only in their registration for a Linux
    /// kernel, by file name: each Darwin registration ends before it reaches the blocker.
    let parkedOnNet11OnLinux : Map<string, string> = Map.empty

    /// Why `case` is parked on .NET 11, if it is.
    let private net11Park (case : EndToEndTestCase) : string option =
        match Map.tryFind case.FileName parkedOnNet11 with
        | Some reason -> Some reason
        | None ->
            match SimulatedUnixPlatform.flavour case.KernelConfig.UnixPlatform with
            | SimulatedUnixFlavour.Linux -> Map.tryFind case.FileName parkedOnNet11OnLinux
            | SimulatedUnixFlavour.Darwin -> None

    /// Which cases run on `runtime`, and which are parked there.
    let onRuntime (runtime : EmulatedRuntime) : ImpureCasesOnRuntime =
        match runtime with
        | EmulatedRuntime.Net10 ->
            {
                Run = registeredEverywhere
                Parked = parkedEverywhere
            }
        | EmulatedRuntime.Net11 ->
            let unparked =
                Seq.append (Map.keys parkedOnNet11) (Map.keys parkedOnNet11OnLinux)
                |> Seq.filter (fun name ->
                    not (
                        registeredEverywhere
                        |> List.exists (fun case -> case.FileName = name && (net11Park case).IsSome)
                    )
                )
                |> List.ofSeq

            if not unparked.IsEmpty then
                failwith $"Net11 parks name cases that park no registration in registeredEverywhere: %A{unparked}"

            {
                Run = registeredEverywhere |> List.filter (fun case -> (net11Park case).IsNone)
                Parked =
                    parkedEverywhere
                    @ (registeredEverywhere
                       |> List.choose (fun case -> net11Park case |> Option.map (fun reason -> case, reason)))
            }

    /// The cases that run on the runtime under test.
    let cases () : EndToEndTestCase list =
        (onRuntime (FrameworkUnderTest.runtime ())).Run

    /// The cases parked on the runtime under test.
    let unimplemented () : EndToEndTestCase list =
        (onRuntime (FrameworkUnderTest.runtime ())).Parked |> List.map fst

    /// Run `case` under PawPrint with its framework assemblies bound from `dotnetRuntimes`, the
    /// first directory holding an assembly's name winning, and on the real runtime too where the
    /// case's `Oracle` compares on this host. The real run binds from the host's own framework
    /// whatever `dotnetRuntimes` says.
    let private runTestOn (dotnetRuntimes : ImmutableArray<string>) (case : EndToEndTestCase) : unit =
        // This fixture ends by reading an exit code off the terminating thread's
        // evaluation stack, which a guest that died of an escaping exception never
        // reaches -- so `ExpectsUnhandledException` has no meaning here, and a case
        // that set it would fail below whatever the oracle thought. Refused rather
        // than quietly ignored, because the field *is* consulted a few lines down
        // when the oracle runs, and a case could otherwise be compared as though the
        // declaration were honoured throughout.
        if case.ExpectsUnhandledException then
            failwith
                $"%s{case.FileName} sets ExpectsUnhandledException, which the impure harness cannot honour: it asserts an exit code, and a guest that threw has none. A case whose point is the escaping exception belongs in sourcesPure, whose fixture compares the two runtimes' exceptions instead."

        // Asked before the guest runs, so that a case which cannot be compared at all
        // fails on its declaration rather than after a full interpreted run.
        let comparesHere = OraclePolicy.comparesHere case

        if comparesHere then
            DifferentialOracle.assertComparable case

        let source = Assembly.getEmbeddedResourceAsString case.FileName assy
        let image = Roslyn.compile [ source ]

        let messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", case.FileName ]

        use _loggerFactoryResource = loggerFactory

        use peImage = new MemoryStream (image)

        let skipped : string option ref = ref None

        try
            let interpretGuest () =
                BoundedRun.run
                    loggerFactory
                    case.FileName
                    (Some case.FileName)
                    peImage
                    { HostConfig.Default dotnetRuntimes with
                        Guest =
                            { GuestConfig.Default dotnetRuntimes with
                                Kernel = case.KernelConfig
                                AppContext = case.AppContext
                            }
                    }

            // A case that is compared runs its oracle alongside the interpreted guest
            // rather than after it (see `DifferentialOracle.alongsideInterpreted`); one
            // that is not compared starts no second run at all.
            let realResult, pawPrintResult =
                if comparesHere then
                    // The case's own seed, environment overlay and standard streams
                    // drive the oracle too, exactly as they do for a `sourcesPure`
                    // case, so both runtimes see one description of a filesystem, of
                    // the variables the case names, and of the standard streams.
                    let realResult, pawPrintResult =
                        DifferentialOracle.alongsideInterpreted
                            (fun () ->
                                HostSocketFilter.runOracle
                                    case.FileName
                                    (fun () ->
                                        RealRuntime.executeWithSeed
                                            case.KernelConfig.FileSystem
                                            case.KernelConfig.Environment
                                            case.KernelConfig.StandardStreams
                                            [||]
                                            image
                                    )
                            )
                            interpretGuest

                    match realResult with
                    | Ok realResult -> Some realResult, pawPrintResult
                    | Error reason ->
                        skipped.Value <- Some reason
                        None, pawPrintResult
                else
                    None, interpretGuest ()

            // Compared only once both runtimes have answered: a divergence is then
            // reported by `DifferentialOracle` with both answers side by side, which is
            // more use than this fixture's own one-sided failure on the PawPrint half.
            match realResult with
            | Some realResult ->
                DifferentialOracle.compareOutcomes
                    case.FileName
                    case.ExpectedReturnCode
                    case.ExpectsUnhandledException
                    realResult
                    pawPrintResult
            | None -> ()

            let terminalState =
                match ExpectRun.ended pawPrintResult with
                | RunOutcome.GuestUnhandledException (finalState, _, exn, _) ->
                    failwith $"Guest threw unhandled exception:\n%s{UnhandledExceptionReport.describe finalState exn}"
                | RunOutcome.Aborted (_, _, fatal, _) ->
                    let m = fatal.Message |> Option.defaultValue "<no message>"
                    failwith $"Guest aborted (%O{fatal.Code}): %s{m}"
                | RunOutcome.SignalTerminated (_, signal, _) ->
                    failwith $"Guest was terminated by POSIX signal %O{signal}"
                | RunOutcome.NormalExit (state, _, _) -> state
                | RunOutcome.ProcessExit (state, _, _) -> state

            terminalState.LatchedExitCode |> shouldEqual case.ExpectedReturnCode

            match case.AssertTerminalState with
            | None -> ()
            | Some assertion -> assertion terminalState
        with _ ->
            LoggerFactory.writeToTestOutput messages

            reraise ()

        // Last, so that a skip says PawPrint's own run passed everything above.
        match skipped.Value with
        | None -> ()
        | Some reason -> Assert.Ignore reason

    let runTest (case : EndToEndTestCase) : unit =
        runTestOn
            (FrameworkUnderTest.assembliesFor
                (GuestFramework.PinnedPackOf case.KernelConfig.UnixPlatform)
                GuestApplication.InMemory)
            case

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

        runTest case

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
                                        FileSystem = copyFileWiringLinuxSeed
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

        runTestOn
            (LinuxCoreLibFlavour.runtimeDirsPreferringLinux frameworkDir)
            (fileSystemWatcherLinuxCase frameworkDir)

    [<TestCaseSource(nameof unimplemented)>]
    [<Explicit>]
    let ``Can evaluate C# files, unimplemented`` (case : EndToEndTestCase) = runTest case

    [<TestCaseSource(nameof cases)>]
    let ``Can evaluate C# files`` (case : EndToEndTestCase) = runTest case
