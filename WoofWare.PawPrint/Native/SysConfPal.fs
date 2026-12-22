namespace WoofWare.PawPrint

/// What the C library's `sysconf(3)` reports, where the kernel library does not state it.
[<RequireQualifiedAccess>]
module SysConfPal =

    /// `sysconf(_SC_CLK_TCK)`: how many of the ticks that a process's CPU times are counted in make
    /// a second. The same on Linux and Darwin, whatever rate the kernel's own timer runs at.
    let clockTicksPerSecond : int = 100
