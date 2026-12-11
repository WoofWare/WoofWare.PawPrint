namespace WoofWare.PawPrint

/// The address PawPrint gives the emulated kernel for real storage
/// (`UserBuffer.Mapped`): the kernel never interprets it, and hands it back
/// when a call it parked copies from that storage.
[<RequireQualifiedAccess>]
type KernelAddress =
    /// Guest storage, which the guest named by this byref.
    | Guest of AddressedByref
    /// Memory whose bytes PawPrint supplies or stores itself during the call
    /// that names it, rather than guest storage the kernel can name again later:
    /// a local of the native code's own, such as the `int` an `ioctl` writes or
    /// the `struct stat` a `stat` fills, or a buffer the native code fills from
    /// the call's answer. A call that sleeps may hold one, so long as it
    /// writes there or copies nothing on waking: no resumed call copies from
    /// it.
    | ByValue
