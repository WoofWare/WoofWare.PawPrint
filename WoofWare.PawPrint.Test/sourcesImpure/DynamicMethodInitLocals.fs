namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodInitLocals.cs`.
[<ImpureGuests>]
module DynamicMethodInitLocals =

    let registrations () : ImpureRegistration list =
        [
            // When `DynamicMethod.InitLocals` is read (after minting) and when it stops being
            // read (after the first execution). Registered with the dynamic-code switch
            // overridden, like its siblings.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodInitLocals.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
