namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SystemNativeClose.cs`.
[<ImpureGuests>]
module SystemNativeClose =

    let registrations () : ImpureRegistration list =
        [
            // Exercises the SystemNative_Close / SystemNative_Dup handler
            // pair end-to-end against the PawPrint FileDescriptorRegistry:
            // close of an invalid fd, close of a freshly-duped fd, the
            // double-close EBADF path, and the lowest-free gap-fill after
            // a close. Impure because the real CLR's multi-threaded fd
            // activity races the close + dup window in the NUnit test
            // process; the interpreter's deterministic single-threaded fd
            // table makes the assertions stable. The registry-level
            // invariants are independently covered by
            // TestFileDescriptorRegistry's property tests; this test
            // verifies the wiring from the P/Invoke handler through to the
            // registry.
            ImpureRegistration.runs (ImpureCase.make "SystemNativeClose.cs" OraclePolicy.Never)
        ]
