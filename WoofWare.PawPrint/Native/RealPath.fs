namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.PosixKernel

/// How a call of `realpath(3)` ended.
[<RequireQualifiedAccess>]
type RealPathAnswer =
    /// The canonical path, without a terminator. `errno` is what the call leaves there although it
    /// succeeded, or `None` where it leaves errno as it was.
    | Resolved of path : ImmutableArray<byte> * errno : UnixError option
    /// The call failed with `error`, which it leaves in errno.
    | Failed of error : UnixError

/// `realpath(path, NULL)`, which is the C library's: it walks the path itself, asking the kernel
/// about one component at a time.
///
/// The two libraries disagree. glibc refuses a path that goes through a file as if it were a
/// directory (`file/`, `file/..`), and Darwin's takes the file's name off again. Their limits on
/// links and on lengths differ too, and so does where they apply them.
///
/// Read from glibc 2.41's `stdlib/canonicalize.c` and Apple's `Libc/stdlib/FreeBSD/realpath.c`, and
/// held to the host's own by `TestRealPath`.
[<RequireQualifiedAccess>]
module RealPath =

    let private slash : byte = '/'B

    /// What each walk needs in order to make a system call.
    type private Calls =
        {
            Operation : string
            Advice : string
            Thread : ThreadId
            Kernel : EmulatedKernel
        }

    let private pathMax (calls : Calls) : int =
        PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits calls.Kernel.UnixPlatform)

    /// `path` as a system call's argument. The kernel reads no more than `PATH_MAX` bytes of one.
    let private pathArgument (calls : Calls) (path : byte[]) : PathArgumentBytes =
        match UnixByteString.ofBytes (ImmutableArray.CreateRange (Array.truncate (pathMax calls) path)) with
        | Ok bytes -> PathArgumentBytes.Bytes bytes
        | Error defect ->
            failwith $"%s{calls.Operation}: a path's bytes are not a C string: %A{defect} (this is a bug in PawPrint)."

    let private refusing (calls : Calls) (syscall : string) (call : unit -> 'a) : 'a =
        try
            call ()
        with :? UnmodelledException as e ->
            KernelRefusal.failAdvising $"%s{calls.Operation}: %s{syscall}" calls.Advice e

    let private stat (calls : Calls) (policy : SymlinkPolicy) (path : byte[]) : Result<FileStatus, UnixError> =
        let answer =
            refusing
                calls
                "stat"
                (fun () ->
                    UnixPathResolution.stat
                        (calls.Kernel.Caller calls.Thread)
                        policy
                        (pathArgument calls path)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        calls.Kernel.System
                )

        match answer with
        | FileStatusAnswer.Reported status -> Ok status
        | FileStatusAnswer.Failed error -> Error error

    /// The whole target of the link at `path`.
    let private readlink (calls : Calls) (path : byte[]) : Result<byte[], UnixError> =
        let answer =
            refusing
                calls
                "readlink"
                (fun () ->
                    UnixNamespace.readlink
                        (calls.Kernel.Caller calls.Thread)
                        (pathArgument calls path)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        // No target is this long: each is shorter than PATH_MAX.
                        (pathMax calls)
                        calls.Kernel.System
                )

        match answer with
        | ReadLinkAnswer.Reported target -> Ok (Seq.toArray target)
        | ReadLinkAnswer.Failed error -> Error error

    /// `getcwd(buffer, size)`, without the terminator.
    let private getcwd (calls : Calls) (size : int) : Result<byte[], UnixError> =
        let answer =
            refusing
                calls
                "getcwd"
                (fun () ->
                    UnixPathResolution.getcwd
                        (calls.Kernel.Caller calls.Thread)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        (uint64 size)
                        calls.Kernel.System
                )

        match answer with
        | GetCwdAnswer.Failed error -> Error error
        | GetCwdAnswer.Reported terminated -> Ok (Seq.toArray terminated |> Array.takeWhile (fun b -> b <> 0uy))

    /// `path` without its last component: up to and including the slash before it.
    let private directoryOf (path : byte[]) : byte[] =
        path.[.. System.Array.LastIndexOf (path, slash)]

    /// `path`, which ends in a slash unless it is a whole component short of one, with `component`
    /// on the end.
    let private append (path : byte[]) (part : byte[]) : byte[] =
        if Array.last path = slash then
            Array.append path part
        else
            Array.concat [ path ; [| slash |] ; part ]

    /// `path` without a trailing slash, unless it is the root.
    let private trimmed (path : byte[]) : byte[] =
        if path.Length > 1 && Array.last path = slash then
            path.[.. path.Length - 2]
        else
            path

    // ------------------------------------------------------------------ glibc

    // glibc puts no bound on the length of a path, so its walk moves an index along the path rather
    // than copying what is left of it at each component.

    /// The first index of `path` from `start` that is not a slash.
    let rec private afterSlashes (path : byte[]) (start : int) : int =
        if start < path.Length && path.[start] = slash then
            afterSlashes path (start + 1)
        else
            start

    /// The end of the component of `path` that starts at `start`.
    let rec private componentEnd (path : byte[]) (start : int) : int =
        if start < path.Length && path.[start] <> slash then
            componentEnd path (start + 1)
        else
            start

    /// glibc's `suffix_requires_dir_check`: whether the walk needs the component that ends at `at`
    /// to be a directory it can search, and will not find out by looking up a later component in it.
    let rec private needsDirectory (path : byte[]) (at : int) : bool =
        if at = path.Length then
            false
        else

        let start = afterSlashes path at
        let past = componentEnd path start

        match past - start with
        | 0 -> true
        | 1 when path.[start] = '.'B -> past = path.Length || needsDirectory path past
        | 2 when path.[start] = '.'B && path.[start + 1] = '.'B -> true
        | _ -> false

    /// Whether glibc's `faccessat(AT_FDCWD, path, F_OK, AT_EACCESS)` finds `path`.
    let private accessible (calls : Calls) (path : byte[]) : Result<unit, UnixError> =
        // `<fcntl.h>`'s, on Linux.
        let atEaccess = 0x200

        let answer =
            refusing
                calls
                "faccessat"
                (fun () ->
                    match
                        UnixPathResolution.faccessat
                            (calls.Kernel.Caller calls.Thread)
                            (AtDirectory.atFdCwd SimulatedUnixFlavour.Linux)
                            0
                            atEaccess
                            calls.Kernel.System
                    with
                    | CallProgress.Answered answer -> answer
                    | CallProgress.NeedsCopyIn paused ->
                        UnixPathResolution.accessWithPath (pathArgument calls path) paused
                )

        match answer with
        | SyscallAnswer.Completed _ -> Ok ()
        | SyscallAnswer.Failed error -> Error error

    /// glibc's `realpath_stk`.
    let private glibc (calls : Calls) (path : byte[]) : RealPathAnswer =
        /// `__eloop_threshold`.
        let maxLinks = 40

        // `resolved` is the answer so far, and what is left is `path` from `at`. `errno` is what the
        // failed system calls so far have left there.
        let rec walk
            (resolved : byte[])
            (path : byte[])
            (at : int)
            (links : int)
            (errno : UnixError option)
            : RealPathAnswer
            =
            let start = afterSlashes path at
            let past = componentEnd path start

            match path.[start .. past - 1] with
            | [||] -> RealPathAnswer.Resolved (ImmutableArray.CreateRange (trimmed resolved), errno)
            | [| '.'B |] -> walk resolved path past links errno
            | [| '.'B ; '.'B |] ->
                let resolved =
                    if resolved.Length > 1 then
                        directoryOf (trimmed resolved)
                    else
                        resolved

                walk resolved path past links errno
            | part ->

            let candidate = append resolved part

            match readlink calls candidate with
            | Ok _ when links = maxLinks -> RealPathAnswer.Failed UnixError.ELOOP
            | Ok target ->
                let resolved =
                    if Array.tryHead target = Some slash then
                        [| slash |]
                    else
                        directoryOf candidate

                walk resolved (Array.append target path.[past..]) 0 (links + 1) errno
            | Error error ->
                if needsDirectory path past then
                    match accessible calls (Array.append candidate [| slash |]) with
                    | Ok () -> walk candidate path past links (Some error)
                    | Error error -> RealPathAnswer.Failed error
                elif error = UnixError.EINVAL then
                    // It is there, and is not a link.
                    walk candidate path past links (Some error)
                else
                    RealPathAnswer.Failed error

        if path.Length = 0 then
            RealPathAnswer.Failed UnixError.ENOENT
        elif path.[0] = slash then
            walk [| slash |] path 0 0 None
        else

        // The buffer is 1024 bytes, and doubles while the answer does not fit.
        let rec currentDirectory (size : int) (errno : UnixError option) : RealPathAnswer =
            match getcwd calls size with
            | Ok directory -> walk directory path 0 0 errno
            | Error UnixError.ERANGE when size >= pathMax calls ->
                // Linux answers ENAMETOOLONG for such a directory, whatever the buffer's size.
                failwith
                    $"%s{calls.Operation}: the current directory's path is longer than the kernel will report, and glibc then finds it by reading each directory above it, which is not modelled."
            | Error UnixError.ERANGE -> currentDirectory (2 * size) (Some UnixError.ERANGE)
            | Error error -> RealPathAnswer.Failed error

        currentDirectory 1024 None

    // ------------------------------------------------------------------ Darwin

    /// Whether a directory can be opened for reading. The descriptor is not kept: the C closes it
    /// before it returns.
    let private readable (calls : Calls) (directory : byte[]) : Result<unit, UnixError> =
        let opened, _ =
            refusing
                calls
                "open"
                (fun () ->
                    UnixNamespace.openPath
                        (calls.Kernel.Caller calls.Thread)
                        (pathArgument calls directory)
                        (OpenFlagsPal.directoryStream calls.Kernel.UnixPlatform)
                        0
                        calls.Kernel.System
                )

        match opened with
        | OpenOutcome.Answered (DescriptorAnswer.Returned _) -> Ok ()
        | OpenOutcome.Answered (DescriptorAnswer.Failed error) -> Error error
        | OpenOutcome.WouldBlock condition ->
            failwith
                $"%s{calls.Operation}: opening a directory would sleep until %A{condition} (this is a bug in the kernel library)."

    /// Whether Darwin's `getcwd` can find out that the current directory is `directory`, which is
    /// where the kernel says it is. The kernel's `getcwd` does not look at permissions.
    ///
    /// The C opens the current directory and asks where the descriptor is. If it cannot open it, it
    /// climbs to the root instead, and looks in each directory above for the one it came from.
    let private currentDirectoryKnown (calls : Calls) (directory : byte[]) : Result<unit, UnixError> =
        // Measured on Darwin 27.3 as an ordinary user, over the owner's read and search permissions
        // of the current directory and the two above it: `TestRealPath` has the results. Every
        // directory above must be searchable, and so must the current one.
        match stat calls SymlinkPolicy.Follow [| '.'B |], stat calls SymlinkPolicy.Follow directory with
        | Error error, _
        | _, Error error -> Error error
        | Ok _, Ok _ ->

        match readable calls [| '.'B |] with
        | Ok () -> Ok ()
        | Error _ ->

        let rec climb (below : byte[]) : Result<unit, UnixError> =
            if below.Length = 1 then
                Ok ()
            else

            let above = trimmed (directoryOf below)
            readable calls above |> Result.bind (fun () -> climb above)

        climb directory

    /// Darwin's `realpath$DARWIN_EXTSN`, which is the variant the shim links.
    ///
    /// Not modelled is what the C does on reaching another device: it takes the mount point's path
    /// from `statfs`, for a volume whose own name differs from the directory it is mounted on. The
    /// path walked here to reach a mount point is that same path.
    let private darwin (calls : Calls) (path : byte[]) : RealPathAnswer =
        // Every buffer in the C is this long, and holds a terminator.
        let pathMax = pathMax calls

        let maxLinks = 32

        let tooLong = RealPathAnswer.Failed UnixError.ENAMETOOLONG

        let rec walk (resolved : byte[]) (left : byte[]) (links : int) : RealPathAnswer =
            if left.Length = 0 then
                RealPathAnswer.Resolved (ImmutableArray.CreateRange (trimmed resolved), None)
            else

            let part = Array.takeWhile (fun b -> b <> slash) left
            let hadSlash = part.Length < left.Length
            let left = Array.skip (min left.Length (part.Length + 1)) left

            if Array.last resolved <> slash && resolved.Length + 1 >= pathMax then
                tooLong
            else

            let resolved = append resolved [||]

            match part with
            | [||]
            | [| '.'B |] -> walk resolved left links
            | [| '.'B ; '.'B |] ->
                let resolved =
                    if resolved.Length > 1 then
                        directoryOf (trimmed resolved)
                    else
                        resolved

                walk resolved left links
            | _ ->

            let candidate = Array.append resolved part

            if candidate.Length >= pathMax then
                tooLong
            else

            match stat calls SymlinkPolicy.NoFollowFinal candidate with
            | Error error -> RealPathAnswer.Failed error
            // The C answers the entry's own spelling, which `getattrlist` gives it, since a lookup
            // there can find an entry by another. The kernel refuses such a lookup.
            | Ok status when status.Mode &&& 0o170000 <> 0o120000 -> walk candidate left links
            | Ok _ ->

            if links > maxLinks then
                RealPathAnswer.Failed UnixError.ELOOP
            else

            match readlink calls candidate with
            | Error error -> RealPathAnswer.Failed error
            | Ok [||] -> RealPathAnswer.Failed UnixError.ENOENT
            | Ok target ->

            let resolved = if target.[0] = slash then [| slash |] else resolved

            if not hadSlash then
                walk resolved target (links + 1)
            elif Array.last target <> slash && target.Length + 1 >= pathMax then
                tooLong
            else

            let left = Array.append (append target [||]) left

            if left.Length >= pathMax then
                tooLong
            else
                walk resolved left (links + 1)

        if path.Length = 0 then
            RealPathAnswer.Failed UnixError.ENOENT
        elif path.[0] = slash then
            if path.Length - 1 >= pathMax then
                tooLong
            else
                walk [| slash |] path.[1..] 0
        else

        match getcwd calls pathMax with
        | Error error -> RealPathAnswer.Failed error
        | Ok directory ->

        match currentDirectoryKnown calls directory with
        | Error error -> RealPathAnswer.Failed error
        | Ok () ->

        if path.Length >= pathMax then
            tooLong
        else
            walk directory path 0

    /// `realpath(path, NULL)` on `thread`, where `path` is the C string's bytes without its
    /// terminator.
    ///
    /// `operation` names the entry point that asked, for diagnostics, and `advice` says what would
    /// lift a refusal of a system call it makes, or is empty.
    let resolve
        (operation : string)
        (advice : string)
        (thread : ThreadId)
        (path : ImmutableArray<byte>)
        (kernel : EmulatedKernel)
        : RealPathAnswer
        =
        let calls =
            {
                Operation = operation
                Advice = advice
                Thread = thread
                Kernel = kernel
            }

        let path = Seq.toArray path

        match SimulatedUnixPlatform.flavour kernel.UnixPlatform with
        | SimulatedUnixFlavour.Linux -> glibc calls path
        | SimulatedUnixFlavour.Darwin -> darwin calls path
