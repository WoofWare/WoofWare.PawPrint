namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `ExpressionLambdaCompileEmitted.cs`.
[<ImpureGuests>]
module ExpressionLambdaCompileEmitted =

    let registrations () : ImpureRegistration list =
        [
            // `Expression.Compile()` with dynamic code supported, which emits the lambda as a
            // restricted-skip-visibility `DynamicMethod` and so reaches
            // `RuntimeHelpers.CompileMethod`. Measured to exit 3 on real .NET 10 and 11, and a
            // control compiling a lambda that returns 4 exits 4 on both.
            ImpureRegistration.runs
                { ImpureCase.make "ExpressionLambdaCompileEmitted.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 3
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
