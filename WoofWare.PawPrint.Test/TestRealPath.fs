namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.IO
open System.Runtime.InteropServices
open System.Text
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// What a directory of the trees `TestRealPath` builds holds.
type RealPathEntry =
    | File
    | Link of target : string
    | Dir of (string * RealPathEntry) list

/// `RealPath` against this host's own `realpath`, over the same tree made in both, at the same
/// absolute path. So macOS checks the walk of Darwin's library, and Linux glibc's.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRealPath =

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_RealPath", SetLastError = true)>]
    extern nativeint private hostRealPath([<MarshalAs(UnmanagedType.LPUTF8Str)>] string path)

    [<DllImport("libSystem.Native", EntryPoint = "SystemNative_Free")>]
    extern void private hostFree(nativeint block)

    /// The path or nothing, and the errno the call leaves, or 0 where it leaves it alone.
    let private onHost (path : string) : string option * int =
        let resolved = hostRealPath path
        let errno = Marshal.GetLastPInvokeError ()

        if resolved = 0n then
            None, errno
        else
            let text = Marshal.PtrToStringUTF8 resolved
            hostFree resolved
            Some text, errno

    let private withErrno (errno : int) (kernel : EmulatedKernel) : EmulatedKernel =
        EmulatedKernel.withLastSystemError kernel.Leader errno kernel

    /// `RealPath`'s answer, and the kernel after it, where errno held `errno` before.
    let private resolveFrom (errno : int) (path : string) (kernel : EmulatedKernel) : RealPathAnswer * EmulatedKernel =
        withErrno errno kernel
        |> RealPath.resolve "test" "" kernel.Leader (ImmutableArray.CreateRange (Encoding.UTF8.GetBytes path))

    /// As `resolveFrom`, from an errno that shows whether the call cleared it.
    let private resolve (path : string) (kernel : EmulatedKernel) : RealPathAnswer * EmulatedKernel =
        resolveFrom 77 path kernel

    /// As `onHost`. The host's errno is 0 before the call, so this too is 0 both where the call leaves
    /// errno alone and where it clears it.
    let private inModel (path : string) (kernel : EmulatedKernel) : string option * int =
        let number (error : UnixError) : int =
            UnixError.toRawErrnoUnder (SimulatedUnixPlatform.rawErrnoNumbering kernel.UnixPlatform) error

        match fst (resolve path kernel) with
        | RealPathAnswer.Failed error -> None, number error
        | RealPathAnswer.Resolved (path, errno) ->
            let errno =
                match errno with
                | ErrnoOnSuccess.Untouched
                | ErrnoOnSuccess.Cleared -> 0
                | ErrnoOnSuccess.Left error -> number error

            Some (Encoding.UTF8.GetString (Seq.toArray path)), errno

    let rec private makeOnHost (directory : string) (entries : (string * RealPathEntry) list) : unit =
        for name, entry in entries do
            let path = Path.Combine (directory, name)

            match entry with
            | RealPathEntry.File -> File.WriteAllBytes (path, [||])
            | RealPathEntry.Link target -> File.CreateSymbolicLink (path, target) |> ignore<FileSystemInfo>
            | RealPathEntry.Dir entries ->
                Directory.CreateDirectory path |> ignore<DirectoryInfo>
                makeOnHost path entries

    let rec private seed (entries : (string * RealPathEntry) list) : Map<DirectoryEntryName, SeedEntry> =
        entries
        |> List.map (fun (name, entry) ->
            let entry =
                match entry with
                | RealPathEntry.File -> SeedEntry.file ImmutableArray.Empty
                | RealPathEntry.Link target -> SeedEntry.Symlink (SymlinkTarget.parseOrFail "test seed" target, None)
                | RealPathEntry.Dir entries -> SeedEntry.directory (seed entries)

            DirectoryEntryName.parseOrFail "test seed" name, entry
        )
        |> Map.ofList

    /// A process whose current directory is `directory`, on a machine holding `entries` there.
    let private kernelHolding
        (flavour : SimulatedUnixFlavour)
        (directory : string)
        (entries : (string * RealPathEntry) list)
        : EmulatedKernel
        =
        let nested =
            (directory.Split ('/', StringSplitOptions.RemoveEmptyEntries), entries)
            ||> Array.foldBack (fun name entries -> [ name, RealPathEntry.Dir entries ])

        let owner = InodeOwner.ofProcess (UnixSystem.defaultCredentials flavour)

        EmulatedKernel.image (HostPlatform.platformOf flavour) StandardStreamsConfig.piped
        |> EmulatedKernel.withFileSystemAndCurrentDirectory
            UnixTimestamp.epoch
            owner
            (seed nested)
            (AbsoluteUnixPath.parseOrFail "test" directory)
        |> EmulatedKernel.boot

    /// Make the tree on this host and in the model, and give both to `check`, with its path.
    let private withTree
        (tree : string -> (string * RealPathEntry) list)
        (check : string -> SimulatedUnixFlavour -> EmulatedKernel -> unit)
        : unit
        =
        HostPlatform.onUnixHost (fun flavour ->
            let made = Directory.CreateTempSubdirectory "pawprint-realpath-"

            try
                // The model holds only real directories above the tree.
                let directory =
                    match onHost made.FullName with
                    | Some directory, _ -> directory
                    | None, errno -> failwith $"realpath of %s{made.FullName}: errno %d{errno}"

                let entries = tree directory
                makeOnHost directory entries
                check directory flavour (kernelHolding flavour directory entries)
            finally
                made.Delete true
        )

    let private agree (kernel : EmulatedKernel) (path : string) : unit =
        let expected = onHost path
        let actual = inModel path kernel

        if actual <> expected then
            failwith
                $"realpath \"%s{path}\" (%d{path.Length} characters): this host answers %A{expected}, the model %A{actual}"

    // Few enough names that a path often finds something. A path can climb out of the tree, and the
    // model holds nothing beside it, so none of them may be a name that this host holds elsewhere.
    let private names : string list =
        let unique = Guid.NewGuid().ToString "N"
        [ $"pawA%s{unique}" ; $"pawB%s{unique}" ; $"pawC%s{unique}" ]

    /// A path of a few components, from the tree's root if it is absolute.
    let private genPath (root : string) (absolute : Gen<bool>) : Gen<string> =
        gen {
            let! absolute = absolute
            let! length = Gen.choose (1, 5)

            let! parts =
                Gen.listOfLength
                    length
                    (Gen.frequency [ 6, Gen.elements names ; 2, Gen.constant ".." ; 1, Gen.elements [ "." ; "" ] ])

            let! trailing = Gen.elements [ "" ; "" ; "/" ; "/." ; "//" ]
            let path = String.concat "/" parts + trailing

            return
                if absolute then $"%s{root}/%s{path}"
                // An empty first part would make the path absolute, and no path is empty.
                elif path = "" || path.[0] = '/' then $".%s{path}"
                else path
        }

    let rec private genEntries (root : string) (depth : int) : Gen<(string * RealPathEntry) list> =
        let link =
            Gen.map RealPathEntry.Link (genPath root (Gen.frequency [ 3, Gen.constant false ; 1, Gen.constant true ]))

        let entry =
            if depth = 0 then
                Gen.oneof [ Gen.constant RealPathEntry.File ; link ]
            else
                Gen.frequency
                    [
                        1, Gen.constant RealPathEntry.File
                        3, link
                        3, Gen.map RealPathEntry.Dir (genEntries root (depth - 1))
                    ]

        gen {
            let! held = Gen.subListOf names
            let! entries = Gen.listOfLength (List.length held) entry
            return List.zip (Seq.toList held) entries
        }

    [<Test>]
    let ``generated paths through generated trees resolve as they do on this host`` () : unit =
        let resolved = ref 0
        let mutable errnos : Set<int> = Set.empty
        let trees = 150

        for i in 1..trees do
            // Sampled here rather than by a property, since the tree names its own host directory.
            let sample (generator : Gen<'a>) : 'a = (Gen.sample 1 generator).[0]

            withTree
                (fun root -> sample (genEntries root 3))
                (fun root _ kernel ->
                    for path in Gen.sample 20 (genPath root (Gen.constant true)) do
                        agree kernel path

                        match inModel path kernel with
                        | Some _, _ -> resolved.Value <- resolved.Value + 1
                        | None, errno -> errnos <- Set.add errno errnos

                    // The walk of a relative path starts from the current directory, which this
                    // process cannot change for one test, so it is held to the absolute one.
                    for path in Gen.sample 20 (genPath root (Gen.constant false)) do
                        fst (inModel path kernel)
                        |> shouldEqual (fst (inModel $"%s{root}/%s{path}" kernel))
                )

        // Otherwise the trees and the paths would have little to do with each other.
        resolved.Value |> shouldBeGreaterThan (trees * 20 / 20)
        errnos.Count |> shouldBeGreaterThan 2

    [<Test>]
    let ``links resolve up to this host's limit on them`` () : unit =
        let links = 60
        let name (i : int) : string = $"paw%d{i}"

        withTree
            (fun _ ->
                (name 0, RealPathEntry.Dir [])
                :: [ for i in 1..links -> name i, RealPathEntry.Link (name (i - 1)) ]
            )
            (fun root _ kernel ->
                for i in 0..links do
                    agree kernel $"%s{root}/%s{name i}"
                    // Two chains in one path share the limit.
                    agree kernel $"%s{root}/%s{name i}/../%s{name (links - i)}"
            )

    [<Test>]
    let ``paths near this host's limits on length resolve as they do there`` () : unit =
        // `length` characters which lead to the directory `name` beside them.
        let padded (length : int) (name : string) : string =
            let padding = length - name.Length
            String.replicate (padding / 2) "./" + String.replicate (padding % 2) "/" + name

        let long (letter : char) : string = System.String (letter, 255)

        let limitOf (flavour : SimulatedUnixFlavour) : int =
            PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits (HostPlatform.platformOf flavour))

        // Near the limit only on Darwin, which bounds what a link's target and the rest of the path
        // come to. glibc does not, and XFS, for one, holds no target longer than 1024 bytes.
        let targets =
            match HostPlatform.flavour () with
            | None -> []
            | Some SimulatedUnixFlavour.Linux -> [ 300 ; 700 ; 1022 ; 1023 ]
            | Some SimulatedUnixFlavour.Darwin ->
                let limit = limitOf SimulatedUnixFlavour.Darwin
                [ 300 ; 700 ; limit - 2 ; limit - 1 ]

        withTree
            (fun _ ->
                [
                    "pawD", RealPathEntry.Dir [ "pawE", RealPathEntry.Dir [] ]
                    // Three directories deep, so that a short path reaches a long one.
                    long 'x', RealPathEntry.Dir [ long 'y', RealPathEntry.Dir [ long 'z', RealPathEntry.Dir [] ] ]
                    "pawS", RealPathEntry.Link $"%s{long 'x'}/%s{long 'y'}/%s{long 'z'}"
                    for length in targets do
                        $"pawT%d{length}", RealPathEntry.Link (padded length "pawD")
                        $"pawU%d{length}", RealPathEntry.Link (padded (length - 1) "pawD" + "/")
                ]
            )
            (fun root flavour kernel ->
                let limit = limitOf flavour

                for length in limit - 4 .. limit + 4 do
                    agree kernel (root + "/" + padded (length - root.Length - 1) "pawD")
                    agree kernel (String.replicate length "/")
                    agree kernel ("/" + padded (length - 1) "pawNone")

                // Nothing is there, which the walk finds out only if the path it has built fits.
                for length in 1..255 do
                    agree kernel $"%s{root}/pawS/%s{System.String ('n', length)}"

                for target in targets do
                    for link in [ $"pawT%d{target}" ; $"pawU%d{target}" ] do
                        agree kernel $"%s{root}/%s{link}"
                        agree kernel $"%s{root}/%s{link}/"

                        // What is left of the path after the link, around where the two of them
                        // together reach the limit.
                        for rest in max 4 (limit - target - 4) .. max 8 (limit - target + 4) do
                            if root.Length + link.Length + rest + 2 < limit then
                                agree kernel (root + "/" + link + "/" + padded rest "pawE")

                agree kernel $"%s{root}/%s{System.String ('m', 255)}"
                agree kernel $"%s{root}/%s{System.String ('m', 256)}"
            )

    [<Test>]
    let ``an entry looked up by another spelling is refused`` () : unit =
        // U+212A KELVIN SIGN decomposes to K, so Darwin finds each of these by the other and
        // `realpath` answers the spelling of the entry, which `RealPath` does not do.
        let kernel =
            kernelHolding
                SimulatedUnixFlavour.Darwin
                "/paw"
                [ "pawK", RealPathEntry.File ; "waw\u212A", RealPathEntry.File ]

        inModel "/paw/pawK" kernel |> shouldEqual (Some "/paw/pawK", 0)

        for path in [ "/paw/paw\u212A" ; "/paw/wawK" ] do
            let refused =
                Assert.Throws<exn> (fun () -> inModel path kernel |> ignore<string option * int>)

            refused.Message |> shouldContainText "canonically equivalent"

    [<Test>]
    let ``another filesystem's entries resolve as they do on this host`` () : unit =
        withTree
            (fun _ -> [ "pawN", RealPathEntry.Link "/dev/null" ; "pawR", RealPathEntry.Link "/dev" ])
            (fun root _ kernel ->
                for path in
                    [
                        "/"
                        "/dev"
                        "/dev/null"
                        "/dev/null/"
                        "/dev/../dev/./urandom"
                        "/dev/pawNone"
                        $"%s{root}/pawN"
                        $"%s{root}/pawR/null"
                        $"%s{root}/pawR/../dev"
                    ] do
                    agree kernel path
            )

    /// A process of an ordinary user whose current directory is `/pawG/pawP/pawC`, where those three
    /// directories have the modes `grandparent`, `parent` and `current`, and the last holds `held`.
    let private inDirectoryOfMode
        (flavour : SimulatedUnixFlavour)
        (grandparent : int, parent : int, current : int)
        (held : Map<DirectoryEntryName, SeedEntry>)
        : EmulatedKernel
        =
        let directory (mode : int) (name : string) (held : Map<DirectoryEntryName, SeedEntry>) =
            Map.ofList
                [
                    DirectoryEntryName.parseOrFail "test seed" name,
                    SeedEntry.Directory (held, PermissionBits.parseOrFail "test seed" mode, None)
                ]

        let config =
            { KernelConfig.Default with
                UnixPlatform = HostPlatform.platformOf flavour
                UserId = Some 1000u
                CurrentDirectory = AbsoluteUnixPath.parseOrFail "test" "/pawG/pawP/pawC"
                FileSystem =
                    held
                    |> directory current "pawC"
                    |> directory parent "pawP"
                    |> directory grandparent "pawG"
            }

        KernelConfig.toKernel config

    // EACCES is 13 on both.
    let private barred : string option * int = None, 13

    let private shouldRefuse (reason : string) (call : unit -> string option * int) : unit =
        let refused = Assert.Throws<exn> (fun () -> call () |> ignore<string option * int>)

        refused.Message |> shouldContainText reason

    // Measured with a C program on Darwin 27.3, and on Linux 6.18.5 with glibc 2.36, whose `realpath`
    // is 2.41's. Where Darwin's library may not read the current directory, it finds it by reading each
    // one above it, and leaves 0 in errno.

    let private answered (path : string) (errno : ErrnoOnSuccess) : RealPathAnswer =
        RealPathAnswer.Resolved (ImmutableArray.CreateRange (Encoding.UTF8.GetBytes path), errno)

    [<Test>]
    let ``the current directory's permissions fail a relative path as measured`` () : unit =
        for mode in 0o000..0o100..0o700 do
            let searchable = mode &&& 0o100 <> 0

            for path, resolved, looksInside in
                [
                    ".", "/pawG/pawP/pawC", false
                    "..", "/pawG/pawP", false
                    "../pawC", "/pawG/pawP/pawC", false
                    "pawK", "/pawG/pawP/pawC/pawK", true
                    "pawK/..", "/pawG/pawP/pawC", true
                ] do
                let kernel (flavour : SimulatedUnixFlavour) : EmulatedKernel =
                    inDirectoryOfMode flavour (0o755, 0o755, mode) (seed [ "pawK", RealPathEntry.Dir [] ])

                let answer (flavour : SimulatedUnixFlavour) : string option * int = inModel path (kernel flavour)

                let linux = answer SimulatedUnixFlavour.Linux

                if searchable || not looksInside then
                    fst linux |> shouldEqual (Some resolved)
                else
                    linux |> shouldEqual barred

                if not searchable then
                    answer SimulatedUnixFlavour.Darwin |> shouldEqual barred
                else
                    let errno =
                        if mode &&& 0o400 = 0 then
                            ErrnoOnSuccess.Cleared
                        else
                            ErrnoOnSuccess.Untouched

                    fst (resolve path (kernel SimulatedUnixFlavour.Darwin))
                    |> shouldEqual (answered resolved errno)

    [<Test>]
    let ``the permissions of the directories above fail the current one as measured`` () : unit =
        let modes = [ 0o000 ; 0o100 ; 0o400 ; 0o500 ]
        let resolved : string option * int = Some "/pawG/pawP/pawC", 0

        for grandparent in modes do
            for parent in modes do
                for current in [ 0o000 ; 0o100 ; 0o300 ; 0o400 ; 0o500 ] do
                    let directories = grandparent, parent, current

                    inModel "." (inDirectoryOfMode SimulatedUnixFlavour.Linux directories Map.empty)
                    |> shouldEqual resolved

                    let expected =
                        if current = 0o500 && parent &&& 0o100 <> 0 && grandparent &&& 0o100 <> 0 then
                            answered "/pawG/pawP/pawC" ErrnoOnSuccess.Untouched
                        elif current &&& 0o100 <> 0 && parent = 0o500 && grandparent = 0o500 then
                            answered "/pawG/pawP/pawC" ErrnoOnSuccess.Cleared
                        else
                            RealPathAnswer.Failed UnixError.EACCES

                    fst (resolve "." (inDirectoryOfMode SimulatedUnixFlavour.Darwin directories Map.empty))
                    |> shouldEqual expected

    [<Test>]
    let ``finding the current directory by reading those above it moves their access times`` () : unit =
        let argument (path : string) : PathArgumentBytes =
            match UnixByteString.ofString path with
            | Ok bytes -> PathArgumentBytes.Bytes bytes
            | Error defect -> failwith $"%A{defect}"

        let accessTimes (kernel : EmulatedKernel) : UnixTimestamp list =
            [ "/pawG" ; "/pawG/pawP" ; "/pawG/pawP/pawC" ]
            |> List.map (fun directory ->
                match
                    UnixPathResolution.stat
                        (kernel.Caller kernel.Leader)
                        SymlinkPolicy.Follow
                        (argument directory)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        kernel.System
                with
                | FileStatusAnswer.Reported status -> status.AccessTime
                | FileStatusAnswer.Failed error -> failwith $"stat: %O{error}"
            )

        /// Darwin moves an access time only if it is before the modification time, which making a
        /// directory there puts it.
        let modifying (path : string) (kernel : EmulatedKernel) : EmulatedKernel =
            let kernel =
                EmulatedKernel.withUnix (UnixSystem.advanceClock 1_000_000L kernel.System) kernel

            match UnixNamespace.mkdir (kernel.Caller kernel.Leader) (argument path) 0o755 kernel.System with
            | SyscallAnswer.Completed _, system -> EmulatedKernel.withUnix system kernel
            | SyscallAnswer.Failed error, _ -> failwith $"mkdir: %O{error}"

        for current, moved in [ 0o300, [ true ; true ; false ] ; 0o700, [ false ; false ; false ] ] do
            let before =
                inDirectoryOfMode SimulatedUnixFlavour.Darwin (0o755, 0o755, current) Map.empty
                |> modifying "/pawG/new"
                |> modifying "/pawG/pawP/new"
                |> modifying "/pawG/pawP/pawC/new"

            let _, after = resolve "." before

            List.map2 (<>) (accessTimes before) (accessTimes after) |> shouldEqual moved

    [<Test>]
    let ``what a successful getcwd leaves in errno is known on an NFS root`` () : unit =
        // The kernel has no size to give for a directory there.
        let kernel =
            KernelConfig.toKernel
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                    Mount = Some EmulatedMount.Nfs
                }

        withErrno 77 kernel
        |> GetCwdErrno.onSuccess "test" kernel.Leader (ImmutableArray.Create<byte> (byte '/'))
        |> shouldEqual ErrnoOnSuccess.Untouched

    [<Test>]
    let ``what a successful getcwd leaves in errno turns on whether a descriptor is free`` () : unit =
        // At the root the climb opens nothing, so `getcwd` succeeds with every descriptor taken. But then
        // the kernel could not be asked, and Darwin 27.3 leaves 0. Whether they are all taken is not
        // known at the kernel library's bound, which is below the limit a process may have.
        let kernel =
            KernelConfig.toKernel
                { KernelConfig.Default with
                    UnixPlatform = SimulatedUnixPlatform.macOsArm64
                }

        let full =
            (kernel, seq { 3 .. SimulatedUnixPlatform.descriptorBound kernel.UnixPlatform - 1 })
            ||> Seq.fold (fun kernel _ ->
                match UnixDescriptor.dup (kernel.Caller kernel.Leader) 0 kernel.System with
                | DescriptorAnswer.Returned _, system -> EmulatedKernel.withUnix system kernel
                | DescriptorAnswer.Failed error, _ -> failwith $"dup: %O{error}"
            )

        // Otherwise there would be nothing to tell apart.
        Assert.Throws<UnmodelledException> (fun () ->
            UnixDescriptor.dup (full.Caller full.Leader) 0 full.System
            |> ignore<DescriptorAnswer * _>
        )
        |> ignore<UnmodelledException>

        let answers (kernel : EmulatedKernel) : ErrnoOnSuccess =
            GetCwdErrno.onSuccess "test" kernel.Leader (ImmutableArray.Create<byte> (byte '/')) kernel

        answers (withErrno 77 kernel) |> shouldEqual ErrnoOnSuccess.Untouched

        // Either way, 0.
        answers (withErrno 0 full) |> shouldEqual ErrnoOnSuccess.Untouched

        fst (resolveFrom 0 "." full)
        |> shouldEqual (answered "/" ErrnoOnSuccess.Untouched)

        shouldRefuse
            "whether it left 0 in errno"
            (fun () ->
                answers (withErrno 77 full) |> ignore<ErrnoOnSuccess>
                None, 0
            )

    [<Test>]
    let ``a current directory near Darwin's limit on length answers as measured`` () : unit =
        let answer (length : int) : string * (string option * int) =
            let directory = "/paw/" + String.replicate 4 (String.replicate 249 "d" + "/")
            let directory = directory + String.replicate (length - directory.Length) "e"
            directory, inModel "." (kernelHolding SimulatedUnixFlavour.Darwin directory [])

        for length in [ 1021 ; 1022 ] do
            let directory, answer = answer length
            answer |> shouldEqual (Some directory, 0)

        // `getcwd` answers it, and `realpath` then has no room for a slash.
        snd (answer 1023) |> shouldEqual (None, 63)

        // Nor has `getcwd` room for these. ERANGE is 34.
        for length in [ 1024 ; 1025 ] do
            snd (answer length) |> shouldEqual (None, 34)

    [<Test>]
    let ``a removed current directory fails a relative path as measured`` () : unit =
        let answer (flavour : SimulatedUnixFlavour) (mode : int) : string option * int =
            let kernel = inDirectoryOfMode flavour (0o755, 0o755, mode) Map.empty

            let directory =
                match UnixByteString.ofString "/pawG/pawP/pawC" with
                | Ok bytes -> PathArgumentBytes.Bytes bytes
                | Error defect -> failwith $"%A{defect}"

            match UnixNamespace.rmdir (kernel.Caller kernel.Leader) directory kernel.System with
            | SyscallAnswer.Completed _, system -> inModel "." (EmulatedKernel.withUnix system kernel)
            | SyscallAnswer.Failed error, _ -> failwith $"rmdir: %O{error}"

        // ENOENT is 2.
        answer SimulatedUnixFlavour.Linux 0o700 |> shouldEqual (None, 2)

        for mode in [ 0o000 ; 0o400 ] do
            answer SimulatedUnixFlavour.Darwin mode |> shouldEqual barred

        for mode in [ 0o100 ; 0o300 ; 0o500 ; 0o700 ] do
            answer SimulatedUnixFlavour.Darwin mode |> shouldEqual (None, 2)

    [<Test>]
    let ``a current directory longer than Linux will report is refused`` () : unit =
        let directory (length : int) : string =
            // At least one character is left for the last name.
            let names = String.replicate ((length - 2) / 256) ("/" + String.replicate 255 "d")

            names + "/" + String.replicate (length - names.Length - 1) "e"

        // PATH_MAX, less the terminator.
        for length in [ 1022 ; 1023 ; 1024 ; 4095 ] do
            let directory = directory length
            directory.Length |> shouldEqual length

            inModel "." (kernelHolding SimulatedUnixFlavour.Linux directory [])
            // glibc's first buffer is 1024 bytes, and a second one leaves ERANGE behind.
            |> shouldEqual (Some directory, (if length < 1024 then 0 else 34))

        shouldRefuse
            "more than Linux's PATH_MAX"
            (fun () -> inModel "." (kernelHolding SimulatedUnixFlavour.Linux (directory 4096) []))

    [<Test>]
    let ``a long path of short components allocates in proportion to its length`` () : unit =
        let kernel = kernelHolding SimulatedUnixFlavour.Linux "/paw" []

        let allocated (components : int) : int64 =
            let path =
                ImmutableArray.CreateRange (Encoding.UTF8.GetBytes ("/" + String.replicate components "./"))

            let before = GC.GetAllocatedBytesForCurrentThread ()

            RealPath.resolve "test" "" kernel.Leader path kernel
            |> fst
            |> shouldEqual (RealPathAnswer.Resolved (ImmutableArray.Create<byte> (byte '/'), ErrnoOnSuccess.Untouched))

            GC.GetAllocatedBytesForCurrentThread () - before

        allocated 100 |> ignore<int64>
        // Copying what is left at each component would take about 16 times as much for four times
        // the length.
        allocated 8000 |> shouldBeSmallerThan (6L * allocated 2000)

    [<Test>]
    let ``Darwin leaves the errno of a failed statfs on coming back from another device`` () : unit =
        // Measured on Darwin 27.3 with a disk image mounted beside these entries. Real macOS has the
        // same only where it can have links beside `/dev`.
        let entries =
            [
                "pawF", RealPathEntry.File
                "pawD", RealPathEntry.Dir []
                "pawL", RealPathEntry.Link "pawD"
                // `realpath` takes the file's name off again, and `statfs` answers ENOTDIR.
                "pawP", RealPathEntry.Link "pawF/.."
            ]

        // ENOTDIR is 20.
        for path, resolved, errno in
            [
                "/dev/../pawP", "/", 20
                "/dev/../pawP/pawD", "/pawD", 20
                "/dev/../pawL", "/pawD", 0
                "/dev/../pawF", "/pawF", 0
                // The device is already the root's again by the time of the link.
                "/dev/../pawD/../pawP", "/", 0
                "/pawP", "/", 0
                "/dev", "/dev", 0
            ] do
            inModel path (kernelHolding SimulatedUnixFlavour.Darwin "/" entries)
            |> shouldEqual (Some resolved, errno)

    [<Test>]
    let ``an NFS root resolves the paths that ask nothing about a directory of its`` () : unit =
        // The kernel has no size to report for a directory there, so it refuses to `stat` one.
        for flavour in [ SimulatedUnixFlavour.Linux ; SimulatedUnixFlavour.Darwin ] do
            let kernel =
                KernelConfig.toKernel
                    { KernelConfig.Default with
                        UnixPlatform = HostPlatform.platformOf flavour
                        Mount = Some EmulatedMount.Nfs
                        FileSystem = seed [ "pawF", RealPathEntry.File ; "pawL", RealPathEntry.Link "pawF" ]
                    }

            for path, expected in
                [
                    "/", Some "/"
                    "/pawF", Some "/pawF"
                    "/pawL", Some "/pawF"
                    "/dev/null", Some "/dev/null"
                    "/dev/../pawL", Some "/pawF"
                    "/pawNone", None
                ] do
                fst (inModel path kernel) |> shouldEqual expected
