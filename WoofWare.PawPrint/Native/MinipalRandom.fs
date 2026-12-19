namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.PosixKernel

/// What System.Native's `minipal_get_cryptographically_secure_random_bytes`
/// did with a request.
[<RequireQualifiedAccess>]
type SecureRandomFill =
    /// Every byte asked for; the call returns 0.
    | Filled of bytes : ImmutableArray<byte>
    /// The call returns -1 with errno `error`, having written `written`, a
    /// prefix of the request, into the caller's buffer. The rest of the buffer
    /// keeps what it held.
    | Failed of written : ImmutableArray<byte> * error : UnixError
    /// Minipal would have written `moved` bytes in all, more than the room the
    /// caller gave for its buffer, so past that buffer's end. None of them was
    /// built.
    | Overran of moved : int

/// What System.Native's `minipal_get_non_cryptographically_secure_random_bytes`
/// does to the caller's buffer, which returns nothing.
[<RequireQualifiedAccess>]
type NonSecureRandomFill =
    /// The buffer becomes `bytes`.
    | Filled of bytes : ImmutableArray<byte>
    /// The secure read under it failed with `error` after writing `written`, a
    /// prefix; the rest of the buffer keeps what it held, and then `mask` is
    /// XORed over the whole buffer. errno is left as `error`.
    | OverExisting of written : ImmutableArray<byte> * mask : ImmutableArray<byte> * error : UnixError
    /// Minipal would have written `moved` bytes in all, more than the room the
    /// caller gave for its buffer, so past that buffer's end: the secure read's,
    /// or the mask's over the whole buffer once that read returned. None of them
    /// was built.
    | Overran of moved : int

/// Where CoreCLR's two copies of minipal get random bytes, each asked of the
/// simulated kernel through its syscalls.
///
/// - **System.Native's copy** answers `SystemNative_GetCryptographicallySecureRandomBytes`
///   (behind `Guid.NewGuid`) and `SystemNative_GetNonCryptographicallySecureRandomBytes`
///   (behind `new Random()`, `HashCode`'s seed and Marvin's). Its state is
///   `EmulatedKernel.ProcessRandom`.
/// - **CoreCLR's own copy** answers `minipal_guid_v4_create`, behind a dynamic
///   module's version ID. On Linux it holds a descriptor of its own, opened
///   before `Main`, which is not modelled: its bytes are asked of `getrandom(2)`
///   instead, which hands out what a read of that descriptor would.
///
/// The bytes are not cryptographically secure: anyone who knows the kernel's
/// seed knows them, as nothing inside a deterministic interpreter can be.
[<RequireQualifiedAccess>]
module MinipalRandom =

    let private urandomPath : PathArgumentBytes =
        match UnixByteString.ofString "/dev/urandom" with
        | Ok bytes -> PathArgumentBytes.Bytes bytes
        | Error defect -> failwith $"MinipalRandom: /dev/urandom is not a path: %A{defect}"

    let private libSystemDraw
        (length : int)
        (kernel : EmulatedKernel)
        (generator : LibSystemRandom)
        : ImmutableArray<byte> * EmulatedKernel
        =
        let bytes, generator = LibSystemRandom.draw length generator

        bytes,
        { kernel with
            ProcessRandom = ProcessRandom.LibSystem generator
        }

    /// Refuse a fill of `length` bytes, which PawPrint builds in one host array
    /// before writing it, when that is longer than a host array can be.
    let private requireHostArrayHolds (operation : string) (length : int) : unit =
        if length > System.Array.MaxLength then
            failwith
                $"%s{operation}: asked for %d{length} random bytes, more than the %d{System.Array.MaxLength} one host array holds, so PawPrint cannot hold the draw."

    /// `length` bytes for CoreCLR's own copy of minipal, and the kernel after
    /// handing them out. `operation` names the entry point that asked, for
    /// diagnostics, and `thread` the thread that called it.
    ///
    /// On Linux, `getrandom(GRND_INSECURE)` in place of CoreCLR's unmodelled
    /// descriptor: the same bytes from the same pool. On Darwin,
    /// `CCRandomGenerateBytes`, from libSystem's generator.
    let coreClrSecureRandomBytes
        (operation : string)
        (thread : ThreadId)
        (length : int)
        (kernel : EmulatedKernel)
        : ImmutableArray<byte> * EmulatedKernel
        =
        if length < 0 then
            failwith $"%s{operation}: asked for %d{length} random bytes, a negative count"

        match kernel.ProcessRandom with
        | ProcessRandom.LibSystem generator -> libSystemDraw length kernel generator
        | ProcessRandom.Minipal _ ->

        LinuxGetRandom.fill operation thread length GetRandomFlags.Insecure kernel

    /// Linux's `CLOCK_REALTIME_COARSE`, which glibc's `time` reads.
    let private clockRealtimeCoarse : int = 5

    /// Linux minipal's descriptor, opening it if it is not open yet. `Error` is
    /// the errno an `open` failed with, after which the next call tries again.
    let private urandomDescriptor
        (operation : string)
        (thread : ThreadId)
        (kernel : EmulatedKernel)
        : Result<int, UnixError> * EmulatedKernel
        =
        match kernel.ProcessRandom with
        | ProcessRandom.LibSystem _ ->
            failwith $"%s{operation}: a Darwin process has no minipal descriptor (this is a bug in PawPrint)."
        | ProcessRandom.Minipal (MinipalUrandom.Open fd, _) -> Ok fd, kernel
        | ProcessRandom.Minipal (MinipalUrandom.Unopened, lrand48) ->

        // `open("/dev/urandom", O_RDONLY | O_CLOEXEC)`, retried on EINTR, which
        // an open of a device never answers here.
        let opened =
            try
                UnixNamespace.openPath
                    (kernel.Caller thread)
                    urandomPath
                    (OpenFlagsPal.minipalUrandom kernel.UnixPlatform)
                    0
                    kernel.System
            with :? UnmodelledException as e ->
                KernelRefusal.fail $"%s{operation}: open(/dev/urandom) was refused" e

        match opened with
        | OpenOutcome.WouldBlock condition, _ ->
            failwith
                $"%s{operation}: open(/dev/urandom) on thread %O{thread} would sleep until %A{condition}, but only an open of a FIFO sleeps, and /dev/urandom is a device node (this is a bug in the kernel library)."
        | OpenOutcome.Answered (DescriptorAnswer.Returned fd), system ->
            let kernel = EmulatedKernel.withUnix system kernel

            Ok fd,
            { kernel with
                ProcessRandom = ProcessRandom.Minipal (MinipalUrandom.Open fd, lrand48)
            }
        | OpenOutcome.Answered (DescriptorAnswer.Failed UnixError.ENOENT), _ ->
            // minipal latches a missing `/dev/urandom` and never asks again. A
            // Linux machine here always has one, and nothing can remove it.
            failwith
                $"%s{operation}: open(/dev/urandom) answered ENOENT, which minipal latches for the process's life; this kernel's devtmpfs always holds the node, so the latch is not modelled (this is a bug in the kernel library)."
        | OpenOutcome.Answered (DescriptorAnswer.Failed error), system ->
            Error error, EmulatedKernel.withUnix system kernel

    /// `minipal_get_cryptographically_secure_random_bytes` in System.Native's
    /// copy, called on `thread`, for `length` bytes.
    ///
    /// On Linux: on first use, open `/dev/urandom` and keep the descriptor (the
    /// guest sees it: the next `open` lands one higher, and a guest that closes
    /// it makes later calls fail); then `read` it until the request is full.
    /// Refused where a real minipal would spin or sleep for ever: a read
    /// answering 0, as one does once something at end-of-file has been `dup2`'d
    /// over the descriptor, or one that would sleep, as a pipe's does.
    ///
    /// On Darwin: `CCRandomGenerateBytes`, from libSystem's generator, which
    /// never fails.
    ///
    /// `room` is how many bytes the caller's buffer holds, when that is fewer
    /// than `length`, and `None` otherwise. The answer is `Overran` as soon as
    /// the bytes moved would pass it, before they are built.
    ///
    /// Refused, by name, when the bytes it hands back would be more than one
    /// host array holds.
    let systemNativeSecureRandomBytes
        (operation : string)
        (thread : ThreadId)
        (length : int)
        (room : int option)
        (kernel : EmulatedKernel)
        : SecureRandomFill * EmulatedKernel
        =
        if length < 0 then
            failwith $"%s{operation}: asked for %d{length} random bytes, a negative count"

        match room with
        | Some room when room < 0 || room >= length ->
            failwith
                $"%s{operation}: a buffer with room for %d{room} bytes was given as too small for %d{length} (this is a bug in PawPrint)."
        | _ -> ()

        match kernel.ProcessRandom with
        | ProcessRandom.LibSystem generator ->
            match room with
            | Some _ -> SecureRandomFill.Overran length, kernel
            | None ->
                requireHostArrayHolds operation length
                let bytes, kernel = libSystemDraw length kernel generator
                SecureRandomFill.Filled bytes, kernel
        | ProcessRandom.Minipal _ ->

        match urandomDescriptor operation thread kernel with
        | Error error, kernel -> SecureRandomFill.Failed (ImmutableArray.Empty, error), kernel
        | Ok fd, kernel ->

        // The `moved` bytes the reads have moved so far, from `reads`, newest
        // first, built in one host array. Only now are any of them made.
        let build (moved : int) (reads : CopyOutBytes list) : ImmutableArray<byte> =
            requireHostArrayHolds operation moved
            let builder = ImmutableArray.CreateBuilder<byte> moved

            for read in List.rev reads do
                builder.AddRange (CopyOutBytes.bytes read)

            builder.MoveToImmutable ()

        // A `do ... while (offset != bufferLength)`: one read even of nothing,
        // which a descriptor the guest has closed answers EBADF.
        let rec fill
            (first : bool)
            (moved : int)
            (reads : CopyOutBytes list)
            (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : SecureRandomFill * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
            =
            let remaining = length - moved

            if remaining = 0 && not first then
                SecureRandomFill.Filled (build moved reads), system
            else

            // What a read that moved `read` leaves the fill to do next. Its
            // count builds none of its bytes.
            let took
                (read : CopyOutBytes)
                (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
                : SecureRandomFill * UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
                =
                let count = CopyOutBytes.count read

                if count = 0 && remaining > 0 then
                    failwith
                        $"%s{operation}: read of fd %d{fd}, minipal's /dev/urandom descriptor, answered 0 with %d{remaining} bytes still wanted, and minipal would read again for ever; the descriptor no longer names /dev/urandom."

                if count > remaining then
                    failwith
                        $"%s{operation}: read of %d{remaining} bytes from fd %d{fd} moved %d{count} (this is a bug in the kernel library)."

                // At most `length`, because a read moves at most what remains.
                let moved = moved + count

                match room with
                | Some room when moved > room -> SecureRandomFill.Overran moved, system
                | _ -> fill false moved (read :: reads) system

            let outcome =
                try
                    UnixReadWrite.read
                        (kernel.Caller thread)
                        fd
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        (uint64 remaining)
                        system
                with :? UnmodelledException as e ->
                    KernelRefusal.fail $"%s{operation}: read of fd %d{fd} was refused" e

            match outcome with
            | ReadOutcome.Answered (ReadAnswer.Completed bytes), system -> took bytes system
            // minipal reads again after EINTR.
            | ReadOutcome.Answered (ReadAnswer.Failed UnixError.EINTR), system -> fill first moved reads system
            | ReadOutcome.Answered (ReadAnswer.Failed error), system ->
                SecureRandomFill.Failed (build moved reads, error), system
            | ReadOutcome.WouldBlock condition, _ ->
                failwith
                    $"%s{operation}: read of fd %d{fd}, minipal's /dev/urandom descriptor, would sleep until %A{condition}; the descriptor no longer names /dev/urandom, and a sleep inside minipal is not modelled."
            | ReadOutcome.Interrupted, _ ->
                failwith
                    $"%s{operation}: read of fd %d{fd} was interrupted by a signal, though it never slept (this is a bug in the kernel library)."

        let answer, system = fill true 0 [] kernel.System
        answer, EmulatedKernel.withUnix system kernel

    /// `minipal_get_non_cryptographically_secure_random_bytes` in System.Native's
    /// copy, called on `thread`, for `length` bytes.
    ///
    /// On Linux the shipped build has no `arc4random_buf`, so this is the secure
    /// call (whose failure it ignores) and then glibc's `lrand48` XORed over the
    /// buffer, a fresh output at every fourth byte, low byte first. The first
    /// call seeds `lrand48` with `srand48(time(NULL))`, and glibc's `time` reads
    /// `CLOCK_REALTIME_COARSE`.
    ///
    /// On Darwin it is `arc4random_buf`, from the generator the secure call
    /// draws on too.
    ///
    /// `room` is how many bytes the caller's buffer holds, when that is fewer
    /// than `length`, and `None` otherwise. The answer is `Overran` once the
    /// bytes written would pass it, before they are built: on Linux, those of
    /// the secure read, or else the mask's, which spans the whole buffer, once
    /// that read has returned. A secure read that minipal would never finish is
    /// refused as the secure call's is, whatever the room.
    ///
    /// Refused, by name, when the buffer's bytes would be more than one host
    /// array holds.
    let systemNativeNonSecureRandomBytes
        (operation : string)
        (thread : ThreadId)
        (length : int)
        (room : int option)
        (kernel : EmulatedKernel)
        : NonSecureRandomFill * EmulatedKernel
        =
        if length < 0 then
            failwith $"%s{operation}: asked for %d{length} random bytes, a negative count"

        match kernel.ProcessRandom with
        | ProcessRandom.LibSystem generator ->
            match room with
            | Some _ -> NonSecureRandomFill.Overran length, kernel
            | None ->
                requireHostArrayHolds operation length
                let bytes, kernel = libSystemDraw length kernel generator
                NonSecureRandomFill.Filled bytes, kernel
        | ProcessRandom.Minipal _ ->

        match systemNativeSecureRandomBytes operation thread length room kernel with
        | SecureRandomFill.Overran moved, kernel -> NonSecureRandomFill.Overran moved, kernel
        | _, kernel when room.IsSome -> NonSecureRandomFill.Overran length, kernel
        | secure, kernel ->

        // The mask spans the whole buffer, whatever the secure read did.
        requireHostArrayHolds operation length

        let urandom, lrand48 =
            match kernel.ProcessRandom with
            | ProcessRandom.Minipal (urandom, lrand48) -> urandom, lrand48
            | ProcessRandom.LibSystem _ ->
                failwith $"%s{operation}: a Linux process's random state became Darwin's (this is a bug in PawPrint)."

        let lrand48 =
            match lrand48 with
            | Some state -> state
            | None ->
                match UnixClock.clockGettime (kernel.Caller thread) clockRealtimeCoarse kernel.System with
                | ClockGettimeAnswer.Completed now -> Lrand48.seed (UnixTimestamp.seconds now)
                | ClockGettimeAnswer.Failed _ as other ->
                    failwith
                        $"%s{operation}: time(NULL), which glibc answers from CLOCK_REALTIME_COARSE, failed: %A{other} (this is a bug in the kernel library)."

        let mask = Array.zeroCreate<byte> length
        let mutable state = lrand48
        let mutable output = 0L

        for i in 0 .. length - 1 do
            if i % 4 = 0 then
                let next, advanced = Lrand48.next state
                output <- next
                state <- advanced

            mask.[i] <- byte output
            output <- output >>> 8

        let kernel =
            { kernel with
                ProcessRandom = ProcessRandom.Minipal (urandom, Some state)
            }

        match secure with
        | SecureRandomFill.Filled bytes ->
            NonSecureRandomFill.Filled (ImmutableArray.CreateRange (Seq.map2 (^^^) bytes mask)), kernel
        | SecureRandomFill.Failed (written, error) ->
            NonSecureRandomFill.OverExisting (written, ImmutableArray.CreateRange mask, error), kernel
        | SecureRandomFill.Overran moved ->
            failwith
                $"%s{operation}: the secure read under the non-secure fill overran its buffer after %d{moved} bytes, which was answered before the mask was built (this is a bug in PawPrint)."
