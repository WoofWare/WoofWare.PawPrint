namespace WoofWare.PawPrint

open System.Collections.Immutable
open WoofWare.PosixKernel

/// Linux's `getrandom(2)`, made on behalf of native code that fills a buffer of its own from
/// it and calls again after a short count until the buffer is full.
[<RequireQualifiedAccess>]
module LinuxGetRandom =

    /// `length` bytes from `getrandom(buf, remaining, flags)`, called on `thread` until it has
    /// moved them all, and the kernel after handing them out. `flags` is the raw argument.
    /// `operation` names the entry point that asked, for diagnostics.
    ///
    /// Refused under a kernel of the Darwin flavour, which has no `getrandom`, and for a
    /// `length` longer than a host array can be.
    let fill
        (operation : string)
        (thread : ThreadId)
        (length : int)
        (flags : uint32)
        (kernel : EmulatedKernel)
        : ImmutableArray<byte> * EmulatedKernel
        =
        if length < 0 then
            failwith $"%s{operation}: asked for %d{length} random bytes, a negative count"

        if length > System.Array.MaxLength then
            failwith
                $"%s{operation}: asked for %d{length} random bytes, more than the %d{System.Array.MaxLength} one host array holds, so PawPrint cannot hold the draw."

        let builder = ImmutableArray.CreateBuilder<byte> length

        let rec fill
            (system : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>)
            : UnixSystem<ThreadId, NativeSignalHandler, KernelAddress>
            =
            let remaining = length - builder.Count

            if remaining = 0 then
                system
            else

            let answer =
                try
                    UnixEntropy.getRandom
                        (kernel.Caller thread)
                        (UserBuffer.Mapped KernelAddress.ByValue)
                        (uint64 remaining)
                        flags
                        system
                with
                | :? UnmodelledException as e ->
                    KernelRefusal.fail
                        $"%s{operation}: getrandom of %d{remaining} bytes on thread %O{thread} was refused"
                        e
                | :? System.PlatformNotSupportedException as e ->
                    KernelRefusal.failAdvising
                        operation
                        "Only Linux has getrandom, so run this under a Linux KernelConfig.UnixPlatform."
                        e

            match answer with
            | GetRandomAnswer.Completed draw, system ->
                let moved = EntropyDraw.count draw

                if moved <= 0 || moved > remaining then
                    failwith
                        $"%s{operation}: getrandom of %d{remaining} bytes moved %d{moved}; it must move at least one and at most that many (this is a bug in the kernel library)."

                builder.AddRange (EntropyDraw.bytes draw)
                fill system
            | GetRandomAnswer.Failed error, _ ->
                failwith
                    $"%s{operation}: getrandom of %d{remaining} bytes into storage PawPrint owns answered %O{error} (this is a bug in the kernel library)."

        let system = fill kernel.System
        builder.MoveToImmutable (), EmulatedKernel.withUnix system kernel
