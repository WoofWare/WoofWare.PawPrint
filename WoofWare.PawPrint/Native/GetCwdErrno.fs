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
    /// `kernel` is as it was when the call was made. Where Darwin's answer cannot be told from what the
    /// kernel knows, this refuses, unless errno was 0 already.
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
        // The two answers are then the same, and whether there is a descriptor to spare may be unknown.
        // CoreLib zeroes errno before it calls.
        | SimulatedUnixFlavour.Darwin when EmulatedKernel.lastSystemErrorFor thread kernel = 0 ->
            ErrnoOnSuccess.Untouched
        | SimulatedUnixFlavour.Darwin ->

        // Apple's `Libc/gen/FreeBSD/getcwd.c` opens ".", asks where the descriptor is, and checks that
        // the path still leads there. If any of that fails it climbs to the root instead, setting
        // errno to 0 before it starts. Measured with a C program on Darwin 27.3, over the owner's
        // permissions of the current directory and the two above it: errno was 0 after each success
        // that climbed, and as it had been after every other.
        //
        // Opening the path itself asks all of that at once: whether there is a descriptor to spare,
        // whether the process may read the directory, whether it may search each one above, and whether
        // the path is short enough.
        let pathMax =
            PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits kernel.UnixPlatform)

        let argument =
            // The kernel reads no more of an argument than this.
            match UnixByteString.ofBytes (ImmutableArray.Create (path, 0, min path.Length pathMax)) with
            | Ok bytes -> PathArgumentBytes.Bytes bytes
            | Error defect ->
                failwith
                    $"%s{operation}: a current directory's path is not a C string: %A{defect} (this is a bug in PawPrint)."

        let opened, _ =
            try
                UnixNamespace.openPath
                    (kernel.Caller thread)
                    argument
                    (OpenFlagsPal.directoryStream kernel.UnixPlatform)
                    0
                    kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.fail
                    $"%s{operation}: whether getcwd climbed to the root, and so whether it left 0 in errno, is unknown"
                    e

        match opened with
        | OpenOutcome.Answered (DescriptorAnswer.Returned _) -> ErrnoOnSuccess.Untouched
        | OpenOutcome.Answered (DescriptorAnswer.Failed _) -> ErrnoOnSuccess.Cleared
        | OpenOutcome.WouldBlock condition ->
            failwith
                $"%s{operation}: opening a directory would sleep until %A{condition} (this is a bug in the kernel library)."
