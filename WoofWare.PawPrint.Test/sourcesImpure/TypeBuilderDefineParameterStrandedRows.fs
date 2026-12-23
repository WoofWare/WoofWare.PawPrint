namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `TypeBuilderDefineParameterStrandedRows.cs`.
[<ImpureGuests>]
module TypeBuilderDefineParameterStrandedRows =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """What real .NET does once a `DefineParameter` has stranded MethodDef rows (#2253): CoreCLR's `FixParamSequence` starts `ParamPtr` when a parameter slides ahead of an earlier one of its method, and leaves the `ParamList` of every later MethodDef row as `END_OF_TABLE`, after which real .NET refuses or misreports those methods' parameters. Measured on .NET 10 and 11 to exit 0, and a control inverting the third module's name exits 22 on both. It stops at the first module's `X.0`, the call that strands, at the handler's TODO (measured): "TODO: TypeBuilder_SetParamInfo: the parameter at sequence 0 of MethodDef 0x06000001 would slide ahead of an earlier one while no ParamPtr exists and MethodDef 0x06000002 to 0x06000002 have no parameters". Un-parked by a model of the stranded rows, or by an upstream fix in every supported runtime."""
                { ImpureCase.make "TypeBuilderDefineParameterStrandedRows.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
