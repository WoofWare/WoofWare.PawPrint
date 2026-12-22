namespace WoofWare.PawPrint

open WoofWare.PosixKernel

/// The split of a `dev_t` into a major and a minor number that `SystemNative_GetDeviceIdentifiers`
/// reports, which is the C library's `major` and `minor`.
[<RequireQualifiedAccess>]
module DeviceNumberPal =

    /// The major and minor numbers of the device `dev`, which the shim takes as 64 bits on every
    /// platform and converts to the platform's own `dev_t`.
    let majorAndMinor (platform : SimulatedUnixPlatform) (dev : uint64) : uint32 * uint32 =
        match SimulatedUnixPlatform.flavour platform with
        | SimulatedUnixFlavour.Linux ->
            // glibc's `gnu_dev_major` and `gnu_dev_minor` (<bits/sysmacros.h>): each number is in two
            // pieces, because `dev_t` was widened around the 16 bits it used to have.
            let major = ((dev >>> 8) &&& 0xFFFUL) ||| ((dev >>> 32) &&& 0xFFFFF000UL)
            let minor = (dev &&& 0xFFUL) ||| ((dev >>> 12) &&& 0xFFFFFF00UL)
            uint32<uint64> major, uint32<uint64> minor
        | SimulatedUnixFlavour.Darwin ->
            // `dev_t` is 32 bits (<sys/types.h>), so the conversion drops the upper half.
            let dev = uint32<uint64> (dev &&& 0xFFFFFFFFUL)
            dev >>> 24, dev &&& 0xFFFFFFu
