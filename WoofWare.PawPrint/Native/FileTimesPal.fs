namespace WoofWare.PawPrint

open System
open System.Buffers.Binary
open WoofWare.PosixKernel

/// The two `TimeSpec`s (`pal_time.h`) which `SystemNative_UTimensat` and
/// `SystemNative_FUTimens` take their times in, and the flag word the first
/// hands `utimensat(2)`.
[<RequireQualifiedAccess>]
module FileTimesPal =

    /// How many bytes the shim reads through its `times` argument.
    [<Literal>]
    let TimesByteCount = 32

    /// The times the shim hands the kernel for the `TimesByteCount` bytes at
    /// its `times` argument: the access time, then the modification time.
    ///
    /// Each nanosecond field crosses as the guest stored it, so `UTIME_NOW` and
    /// `UTIME_OMIT` are the platform's own numbers rather than a PAL
    /// translation of them.
    let decode (bytes : ReadOnlySpan<byte>) : TimesArgument =
        if bytes.Length <> TimesByteCount then
            failwith
                $"FileTimesPal.decode: expected the %d{TimesByteCount} bytes of two TimeSpecs, got %d{bytes.Length} (this is an interpreter bug)."

        // `int64_t tv_sec; int64_t tv_nsec;`, twice.
        let access : TimespecFields =
            {
                Seconds = BinaryPrimitives.ReadInt64LittleEndian (bytes.Slice (0, 8))
                Nanoseconds = BinaryPrimitives.ReadInt64LittleEndian (bytes.Slice (8, 8))
            }

        let modification : TimespecFields =
            {
                Seconds = BinaryPrimitives.ReadInt64LittleEndian (bytes.Slice (16, 8))
                Nanoseconds = BinaryPrimitives.ReadInt64LittleEndian (bytes.Slice (24, 8))
            }

        TimesArgument.Fields (access, modification)

    /// The flag word `SystemNative_UTimensat` hands `utimensat(2)`:
    /// `AT_SYMLINK_NOFOLLOW`, in `flavour`'s `<fcntl.h>` numbering.
    let utimensatFlags (flavour : SimulatedUnixFlavour) : int =
        match flavour with
        | SimulatedUnixFlavour.Linux -> 0x100
        | SimulatedUnixFlavour.Darwin -> 0x20
