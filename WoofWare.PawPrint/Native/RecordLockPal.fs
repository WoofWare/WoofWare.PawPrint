namespace WoofWare.PawPrint

open WoofWare.PosixKernel

/// `Interop.Sys.LockType`, the type of a record lock as `SystemNative_LockFileRegion` takes it,
/// and the `l_type` of a `struct flock` that the shim makes of it.
[<RequireQualifiedAccess>]
module RecordLockPal =

    /// `ConvertLockType` (pal_io.c). The shim takes any type but a read lock's and a write lock's
    /// to be an unlock.
    let toPlatform (flavour : SimulatedUnixFlavour) (palType : int16) : int16 =
        // An unknown type fails an assertion in the C, which the shipped release build compiles out.
        // The numbers are each platform's <fcntl.h>'s F_RDLCK, F_WRLCK and F_UNLCK.
        match flavour, palType with
        | SimulatedUnixFlavour.Linux, 0s -> 0s
        | SimulatedUnixFlavour.Linux, 1s -> 1s
        | SimulatedUnixFlavour.Linux, _ -> 2s
        | SimulatedUnixFlavour.Darwin, 0s -> 1s
        | SimulatedUnixFlavour.Darwin, 1s -> 3s
        | SimulatedUnixFlavour.Darwin, _ -> 2s
