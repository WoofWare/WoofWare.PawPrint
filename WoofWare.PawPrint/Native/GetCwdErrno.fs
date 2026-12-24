namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.PosixKernel

/// What a C library function that succeeded leaves in errno.
[<RequireQualifiedAccess>]
type ErrnoOnSuccess =
    /// Whatever was there before the call.
    | Untouched
    /// Zero.
    | Cleared
    /// The error of a system call which failed on the way, and which the function got over.
    | Left of error : UnixError

/// What a successful `getcwd(3)` leaves in errno.
[<RequireQualifiedAccess>]
module GetCwdErrno =

    /// What `getcwd(3)` on `thread` left in errno, having answered `path`, which has no terminator.
    /// `kernel` is as it was when the call was made.
    ///
    /// `operation` names the entry point that asked, for diagnostics.
    let onSuccess
        (operation : string)
        (thread : ThreadId)
        (path : ImmutableArray<byte>)
        (kernel : EmulatedKernel)
        : ErrnoOnSuccess
        =
        match SimulatedUnixPlatform.flavour kernel.UnixPlatform with
        | SimulatedUnixFlavour.Linux -> ErrnoOnSuccess.Untouched
        | SimulatedUnixFlavour.Darwin ->

        // Apple's `Libc/gen/FreeBSD/getcwd.c` opens ".", asks where the descriptor is, and checks that
        // the path still leads there. If any of that fails it climbs to the root instead, setting
        // errno to 0 before it starts. Measured with a C program on Darwin 27.3, over the owner's
        // permissions of the current directory and the two above it: errno was 0 after each success
        // that climbed, and as it had been after every other.
        //
        // Asking whether the path is there and may be read asks all of that at once: whether the process
        // may read the directory, whether it may search each one above, and whether the path is short
        // enough. `access` decides by the real IDs, which on Darwin are the effective ones: the kernel
        // holds no process there whose IDs differ. It needs no descriptor, which `getcwd` does not
        // either at the root.
        let pathMax =
            PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits kernel.UnixPlatform)

        let argument =
            // The kernel reads no more of an argument than this.
            match UnixByteString.ofBytes (ImmutableArray.Create (path, 0, min path.Length pathMax)) with
            | Ok bytes -> PathArgumentBytes.Bytes bytes
            | Error defect ->
                failwith
                    $"%s{operation}: a current directory's path is not a C string: %A{defect} (this is a bug in PawPrint)."

        let readable =
            try
                // R_OK.
                match UnixPathResolution.access (kernel.Caller thread) 4 kernel.System with
                | CallProgress.Answered answer -> answer
                | CallProgress.NeedsCopyIn paused -> UnixPathResolution.accessWithPath argument paused
            with :? UnmodelledException as e ->
                KernelRefusal.fail $"%s{operation}: whether getcwd climbed to the root" e

        match readable with
        | SyscallAnswer.Completed _ -> ErrnoOnSuccess.Untouched
        | SyscallAnswer.Failed _ -> ErrnoOnSuccess.Cleared
