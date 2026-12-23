namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DynamicMethodNewobj.cs`.
[<ImpureGuests>]
module DynamicMethodNewobj =

    let registrations () : ImpureRegistration list =
        [
            // A `newobj` in a `DynamicMethod`'s body naming a scope entry: reflected constructors,
            // and each method the JIT refuses to construct with. Dynamic-code switch overridden to
            // true like its siblings; measured to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicMethodNewobj.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
