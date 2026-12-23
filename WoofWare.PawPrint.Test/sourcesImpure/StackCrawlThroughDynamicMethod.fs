namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `StackCrawlThroughDynamicMethod.cs`.
[<ImpureGuests>]
module StackCrawlThroughDynamicMethod =

    let registrations () : ImpureRegistration list =
        [
            // Stack crawls (GetExecutingAssembly, GetCallingAssembly) whose walk passes a
            // dynamic method's frame: stepped over exactly when it is scoped to CoreLib and
            // named InvokeStub_*, as MethodBase.Invoke's emitted stubs are. Dynamic-code switch
            // overridden to true like its siblings; verified by hand to exit 0 on real .NET, in
            // Release and Debug and with tiered compilation off.
            ImpureRegistration.runs
                { ImpureCase.make "StackCrawlThroughDynamicMethod.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
