namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodExceptionRegions.cs`.
[<ImpureGuests>]
module DynamicMethodExceptionRegions =

    let registrations () : ImpureRegistration list =
        [
            // Exception-handling regions in a dynamic method's body: the clauses come off the
            // resolver's `m_exceptions`, and each `catch` clause's type is a `DynamicScope`
            // index resolved when the method is first prepared. Every clause kind is here, and
            // each cleanup kind is exercised on both the normal and the exceptional path --
            // "decoded the regions and then unwound straight past the frame" passes the normal
            // half of both.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodExceptionRegions.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
