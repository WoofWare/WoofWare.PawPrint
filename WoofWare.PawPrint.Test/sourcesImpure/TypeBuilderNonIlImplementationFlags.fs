namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderNonIlImplementationFlags.cs`.
[<ImpureGuests>]
module TypeBuilderNonIlImplementationFlags =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """`MethodBuilder.SetImplementationFlags` with `Native` and then `Unmanaged` on a method with no body, measured on .NET 10 to exit 0. `TypeBuilder_SetMethodImpl` refuses each with a TODO, because `MethodInfo.read` refuses a bodiless method that is not managed IL, abstract, an InternalCall or runtime-provided. Un-parked by letting the dynamic image hold such a row until `CreateType`."""
                { ImpureCase.make "TypeBuilderNonIlImplementationFlags.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
