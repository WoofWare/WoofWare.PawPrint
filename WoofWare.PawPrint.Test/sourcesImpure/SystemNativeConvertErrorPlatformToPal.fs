namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SystemNativeConvertErrorPlatformToPal.cs`.
[<ImpureGuests>]
module SystemNativeConvertErrorPlatformToPal =

    let registrations () : ImpureRegistration list =
        [
            // Exercises SystemNative_ConvertErrorPlatformToPal, the point
            // at which PawPrint's raw errno vocabulary becomes the
            // platform-independent `Interop.Error` CoreLib branches on.
            // Impure because the PAL values
            // are platform-independent but the *mapping* is not, because
            // the real shim is compiled against one platform's <errno.h>
            // (raw 39 is ENOTEMPTY on Linux, EDESTADDRREQ on Darwin). A
            // cross-runtime oracle would therefore be asserting a
            // host-specific fact. Covers both arms of the handler's
            // return-type match: the enum CoreLib declares and the plain
            // `int` a hand-rolled P/Invoke would use.
            ImpureRegistration.runs (ImpureCase.make "SystemNativeConvertErrorPlatformToPal.cs" OraclePolicy.Never)
        ]
