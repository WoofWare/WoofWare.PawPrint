namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodInvoke.cs`.
[<ImpureGuests>]
module DynamicMethodInvoke =

    let registrations () : ImpureRegistration list =
        [
            // Executing the body of a `Reflection.Emit` method: the first slice that runs the
            // IL rather than only minting, describing or binding it. Registered with the
            // dynamic-code switch overridden, like its siblings.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodInvoke.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
