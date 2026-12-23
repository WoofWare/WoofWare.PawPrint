namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodPrimitiveBackingField.cs`.
[<ImpureGuests>]
module DynamicMethodPrimitiveBackingField =

    let registrations () : ImpureRegistration list =
        [
            // `ldflda`/`ldfld`/`stfld` of a primitive's own backing field (`System.Int32::m_value`)
            // through a reference to the primitive, which C# never emits: the field is its
            // container, so each acts on the primitive itself. Registered with the dynamic-code
            // switch overridden, like its siblings. Every expectation was measured against the
            // host's real .NET, which returns 0 for this program.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodPrimitiveBackingField.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
