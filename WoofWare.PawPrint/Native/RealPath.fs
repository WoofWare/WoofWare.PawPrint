namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.PosixKernel

/// How a call of `realpath(3)` ended.
[<RequireQualifiedAccess>]
type RealPathAnswer =
    /// The canonical path, without a terminator, and what the call leaves in errno although it
    /// succeeded.
    | Resolved of path : ImmutableArray<byte> * errno : ErrnoOnSuccess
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

    /// `getcwd(buffer, size)`, without the terminator, and the kernel after it.
    let private getcwd (calls : Calls) (size : int) : Result<byte[], UnixError> * EmulatedKernel =
        let answer, system =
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

        let path =
            match answer with
            | GetCwdAnswer.Failed error -> Error error
            | GetCwdAnswer.Reported terminated -> Ok (Seq.toArray terminated |> Array.takeWhile (fun b -> b <> 0uy))

        path, EmulatedKernel.withUnix system calls.Kernel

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
            (errno : ErrnoOnSuccess)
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
                    | Ok () -> walk candidate path past links (ErrnoOnSuccess.Left error)
                    | Error error -> RealPathAnswer.Failed error
                elif error = UnixError.EINVAL then
                    // It is there, and is not a link.
                    walk candidate path past links (ErrnoOnSuccess.Left error)
                else
                    RealPathAnswer.Failed error

        if path.Length = 0 then
            RealPathAnswer.Failed UnixError.ENOENT
        elif path.[0] = slash then
            walk [| slash |] path 0 0 ErrnoOnSuccess.Untouched
        else

        // The buffer is 1024 bytes, and doubles while the answer does not fit. The kernel refuses a path
        // longer than PATH_MAX, so it comes to fit. Linux's `getcwd` changes nothing in the kernel.
        let rec currentDirectory (size : int) (errno : ErrnoOnSuccess) : RealPathAnswer =
            match fst (getcwd calls size) with
            | Ok directory -> walk directory path 0 0 errno
            | Error UnixError.ERANGE -> currentDirectory (2 * size) (ErrnoOnSuccess.Left UnixError.ERANGE)
            | Error error -> RealPathAnswer.Failed error

        currentDirectory 1024 ErrnoOnSuccess.Untouched

    // ------------------------------------------------------------------ Darwin

    /// What `statfs(path)` leaves in errno, if it fails.
    let private statfsErrno (calls : Calls) (path : byte[]) : UnixError option =
        let answer =
            refusing
                calls
                "statfs"
                (fun () ->
                    UnixPathResolution.statfs
                        (calls.Kernel.Caller calls.Thread)
                        (pathArgument calls path)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        calls.Kernel.System
                )

        match answer with
        | FileSystemStatisticsAnswer.Reported _ -> None
        | FileSystemStatisticsAnswer.Failed error -> Some error

    /// Darwin's `realpath$DARWIN_EXTSN`, which is the variant the shim links, and the kernel after it.
    let private darwin (calls : Calls) (path : byte[]) : RealPathAnswer * EmulatedKernel =
        // Every buffer in the C is this long, and holds a terminator.
        let pathMax = pathMax calls

        let maxLinks = 32

        let tooLong = RealPathAnswer.Failed UnixError.ENAMETOOLONG

        // The C asks `stat("/")` for this, which the kernel refuses to answer on an NFS root, having
        // no size to give for a directory there.
        let rootDevice = VirtualFileSystem.deviceId

        // `device` is the one the last component looked up was on, and `errno` what the calls so far
        // have left there.
        let rec walk
            (device : int64)
            (errno : ErrnoOnSuccess)
            (resolved : byte[])
            (left : byte[])
            (links : int)
            : RealPathAnswer
            =
            if left.Length = 0 then
                RealPathAnswer.Resolved (ImmutableArray.CreateRange (trimmed resolved), errno)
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
            | [| '.'B |] -> walk device errno resolved left links
            | [| '.'B ; '.'B |] ->
                let resolved =
                    if resolved.Length > 1 then
                        directoryOf (trimmed resolved)
                    else
                        resolved

                walk device errno resolved left links
            | _ ->

            let candidate = Array.append resolved part

            if candidate.Length >= pathMax then
                tooLong
            else

            match stat calls SymlinkPolicy.NoFollowFinal candidate with
            | Error error -> RealPathAnswer.Failed error
            | Ok status ->

            // On reaching another device the C asks `statfs` for the mount point, and takes its path
            // as the answer so far. The path walked here to reach a mount point is that same path, so
            // all that is left of this is the errno of a `statfs` that fails, which the C ignores. It
            // follows a link that the walk may yet resolve in its own way.
            let errno =
                if status.DeviceId = device then
                    errno
                else
                    match statfsErrno calls candidate with
                    | Some error -> ErrnoOnSuccess.Left error
                    | None -> errno

            let device = status.DeviceId

            if status.Mode &&& 0o170000 <> 0o120000 then
                // The C answers the entry's own spelling, which `getattrlist` gives it, since a lookup
                // there can find an entry by another. The kernel refuses such a lookup.
                walk device errno candidate left links
            elif links > maxLinks then
                RealPathAnswer.Failed UnixError.ELOOP
            else

            match readlink calls candidate with
            | Error error -> RealPathAnswer.Failed error
            | Ok [||] -> RealPathAnswer.Failed UnixError.ENOENT
            | Ok target ->

            let resolved, device =
                if target.[0] = slash then
                    [| slash |], rootDevice
                else
                    resolved, device

            if not hadSlash then
                walk device errno resolved target (links + 1)
            elif Array.last target <> slash && target.Length + 1 >= pathMax then
                tooLong
            else

            let left = Array.append (append target [||]) left

            if left.Length >= pathMax then
                tooLong
            else
                walk device errno resolved left (links + 1)

        if path.Length = 0 then
            RealPathAnswer.Failed UnixError.ENOENT, calls.Kernel
        elif path.[0] = slash then
            let answer =
                if path.Length - 1 >= pathMax then
                    tooLong
                else
                    walk rootDevice ErrnoOnSuccess.Untouched [| slash |] path.[1..] 0

            answer, calls.Kernel
        else

        // The walk below reads nothing that `getcwd` changes, which is directories' access times.
        let directory, kernel = getcwd calls pathMax

        let answer =
            match directory with
            | Error error -> RealPathAnswer.Failed error
            | Ok _ when path.Length >= pathMax -> tooLong
            | Ok directory ->

            let device =
                if directory.Length > 1 then
                    stat calls SymlinkPolicy.Follow directory
                    |> Result.map (fun status -> status.DeviceId)
                else
                    Ok rootDevice

            match device with
            | Error error -> RealPathAnswer.Failed error
            | Ok device ->

            let errno =
                GetCwdErrno.onSuccess calls.Operation calls.Thread (ImmutableArray.CreateRange directory) calls.Kernel

            walk device errno directory path 0

        answer, kernel

    /// `realpath(path, NULL)` on `thread`, where `path` is the C string's bytes without its
    /// terminator. Beside the answer is the kernel after the call.
    ///
    /// `operation` names the entry point that asked, for diagnostics, and `advice` says what would
    /// lift a refusal of a system call it makes, or is empty.
    let resolve
        (operation : string)
        (advice : string)
        (thread : ThreadId)
        (path : ImmutableArray<byte>)
        (kernel : EmulatedKernel)
        : RealPathAnswer * EmulatedKernel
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
        | SimulatedUnixFlavour.Linux -> glibc calls path, kernel
        | SimulatedUnixFlavour.Darwin -> darwin calls path
