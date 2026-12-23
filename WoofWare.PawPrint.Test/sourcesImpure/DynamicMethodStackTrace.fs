namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodStackTrace.cs`.
[<ImpureGuests>]
module DynamicMethodStackTrace =

    let registrations () : ImpureRegistration list =
        [
            // What a `Reflection.Emit` method's frame looks like in a rendered stack trace:
            // no qualifying type name, because it has no declaring type. The guest-visible
            // consequence of #988's representation choice, and the one thing that would have
            // caught a fabricated owner.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodStackTrace.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
