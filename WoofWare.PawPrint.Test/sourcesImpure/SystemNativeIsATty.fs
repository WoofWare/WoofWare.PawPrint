namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `SystemNativeIsATty.cs`.
[<ImpureGuests>]
module SystemNativeIsATty =

    let registrations () : ImpureRegistration list =
        [
            // Exercises the SystemNative_IsATty PawPrint handler against
            // standard fds, a freshly-duped fd, and a closed fd. Lives in
            // sourcesImpure because the real CLR's IsATty answer depends
            // on whether the test process happens to have a TTY attached
            // to its standard streams, which races with how a developer
            // happens to run NUnit; PawPrint's headless-process model
            // makes the answer stable by construction.
            ImpureRegistration.runs (ImpureCase.make "SystemNativeIsATty.cs" OraclePolicy.Never)
        ]
