namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// `TypeBuilder.DefinePInvokeMethod`.
[<ImpureGuests>]
module TypeBuilderDefinePInvokeMethod =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """`TypeBuilder.DefinePInvokeMethod`, measured on .NET 10 to exit 0. Its first `MetadataToken` defines a P/Invoke row through `TypeBuilder_DefineMethod`, which refuses it with a TODO: `TypeBuilder_SetPInvokeData` writes the import in an ImplMap row afterwards, an emit scope has no ImplMap table yet, and `MethodInfo.read` refuses a P/Invoke row without one. Un-parked by implementing `TypeBuilder_SetPInvokeData` and reading a P/Invoke row whose import is not written yet."""
                { ImpureCase.make "TypeBuilderDefinePInvokeMethod.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
