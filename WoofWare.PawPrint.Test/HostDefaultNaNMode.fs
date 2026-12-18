namespace WoofWare.PawPrint.Test

open System
open System.Runtime.InteropServices

/// Runs host code with *this test process's* calling thread in arm64's default-NaN mode (FPCR.DN set),
/// where every NaN the floating-point unit produces, a converted one included, is the default NaN, of
/// positive sign and empty payload. .NET runs with the mode clear, so a host conversion that gives
/// CoreCLR's NaN bits there gives other bits here: code that is meant to build its NaNs from bits
/// rather than convert them can be checked against a host that would convert them differently.
[<RequireQualifiedAccess>]
module HostDefaultNaNMode =

    // macOS arm64's `fenv_t` is `{ unsigned long long __fpsr; unsigned long long __fpcr; }`.
    [<DllImport("libSystem.dylib", EntryPoint = "fegetenv")>]
    extern int private darwinGetEnvironment(uint64[] environment)

    [<DllImport("libSystem.dylib", EntryPoint = "fesetenv")>]
    extern int private darwinSetEnvironment(uint64[] environment)

    let private defaultNaNBit : uint64 = 1UL <<< 25

    /// `Some (f ())`, with `f` run on the calling thread in default-NaN mode, and the thread's floating-point
    /// environment restored afterwards whatever `f` does; or `None` on a host where this is not supported
    /// (anything but macOS on arm64). `f` should only call code that is already compiled, and keep to
    /// what it needs the mode for: the JIT compiles on the thread that first calls a method, and a NaN it
    /// folds into the code it compiles then would carry the mode into every later call, on every thread.
    let tryRun<'a> (f : unit -> 'a) : 'a option =
        if
            not (OperatingSystem.IsMacOS ())
            || RuntimeInformation.ProcessArchitecture <> Architecture.Arm64
        then
            None
        else

        let saved = Array.zeroCreate<uint64> 2

        if darwinGetEnvironment saved <> 0 then
            failwith "fegetenv failed"

        let defaultNaN = Array.copy saved
        defaultNaN.[1] <- defaultNaN.[1] ||| defaultNaNBit

        if darwinSetEnvironment defaultNaN <> 0 then
            failwith "fesetenv failed to enter default-NaN mode"

        try
            Some (f ())
        finally
            if darwinSetEnvironment saved <> 0 then
                failwith "fesetenv failed to restore the floating-point environment"
