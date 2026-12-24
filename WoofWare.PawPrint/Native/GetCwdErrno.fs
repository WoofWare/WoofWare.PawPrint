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
        let asked =
            try
                let caller = kernel.Caller thread

                let argument (bytes : ImmutableArray<byte>) : PathArgumentBytes =
                    match UnixByteString.ofBytes bytes with
                    | Ok bytes -> PathArgumentBytes.Bytes bytes
                    | Error defect ->
                        failwith
                            $"%s{operation}: a current directory's path is not a C string: %A{defect} (this is a bug in PawPrint)."

                let opened, _ =
                    UnixNamespace.openPath
                        caller
                        (argument (ImmutableArray.Create<byte> '.'B))
                        (OpenFlagsPal.directoryStream kernel.UnixPlatform)
                        0
                        kernel.System

                match opened with
                | OpenOutcome.Answered (DescriptorAnswer.Failed _) -> false
                | OpenOutcome.WouldBlock condition ->
                    failwith
                        $"%s{operation}: opening a directory would sleep until %A{condition} (this is a bug in the kernel library)."
                | OpenOutcome.Answered (DescriptorAnswer.Returned _) ->

                // A path the kernel would not report, for being as long as PATH_MAX, fails here too. The
                // kernel reads no more than that of an argument.
                let pathMax =
                    PathLimits.pathMaxBytes (SimulatedUnixPlatform.pathLimits kernel.UnixPlatform)

                match
                    UnixPathResolution.stat
                        caller
                        SymlinkPolicy.Follow
                        (argument (ImmutableArray.Create (path, 0, min path.Length pathMax)))
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        kernel.System
                with
                | FileStatusAnswer.Reported _ -> true
                | FileStatusAnswer.Failed _ -> false
            with :? UnmodelledException as e ->
                KernelRefusal.fail $"%s{operation}: whether getcwd climbed to the root" e

        if asked then
            ErrnoOnSuccess.Untouched
        else
            ErrnoOnSuccess.Cleared
