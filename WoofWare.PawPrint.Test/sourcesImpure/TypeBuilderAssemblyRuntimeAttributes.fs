namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderAssemblyRuntimeAttributes.cs`.
[<ImpureGuests>]
module TypeBuilderAssemblyRuntimeAttributes =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """Friend attributes on an `AssemblyBuilder` whose names the friend cache cannot parse, which throw out of the QCall after their rows are written, and `DebuggableAttribute` with a short blob and with none, which real .NET accepts. Measured on .NET 10 and 11 to exit 0 (an empty name throws `ArgumentException` on .NET 10 and `FileLoadException` on .NET 11); a control swapping those two exits 6 on both. It stops at its first malformed friend attribute, at the friend TODO (measured): "TODO: TypeBuilder_DefineCustomAttribute: the assembly F0, ... now holds a friend attribute that PawPrint's friend scan rejects". Un-parked by modelling the friend cache's exception and the debugger bits."""
                { ImpureCase.make "TypeBuilderAssemblyRuntimeAttributes.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
