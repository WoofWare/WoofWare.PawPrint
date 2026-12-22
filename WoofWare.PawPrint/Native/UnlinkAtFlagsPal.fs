namespace WoofWare.PawPrint

open WoofWare.PosixKernel

/// The flags argument of .NET 11's `SystemNative_UnlinkAt`, in the shim's own
/// numbering (`pal_io.h`), the screen the shim applies to it, and the flag word
/// it hands `unlinkat(2)` in its place.
[<RequireQualifiedAccess>]
module UnlinkAtFlagsPal =

    /// `PAL_AT_REMOVEDIR`, which CoreLib's `Interop.Sys.UnlinkAtFlags` restates.
    [<Literal>]
    let RemoveDirectory = 1

    /// What the shim's `switch` makes of this flags argument, in `platform`'s own
    /// `<fcntl.h>` numbering, or `None` for the `default` arm, which answers
    /// EINVAL without reaching the kernel.
    let decode (platform : SimulatedUnixPlatform) (flags : int) : int option =
        match flags with
        | 0 -> Some 0
        | RemoveDirectory -> Some (UnlinkAtRules.atRemoveDir (SimulatedUnixPlatform.flavour platform))
        | _ -> None
