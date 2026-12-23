namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DispatchProxyPropertyInterface.cs`.
[<ImpureGuests>]
module DispatchProxyPropertyInterface =

    let registrations () : ImpureRegistration list =
        [
            // `DispatchProxy.Create` over an interface with a property, twice: the second `Create`
            // invokes the proxy type's constructor through the invoke stub. Dynamic-code switch
            // overridden to true like its siblings; measured to exit 0 on real .NET 10 and 11.
            ImpureRegistration.runs
                { ImpureCase.make "DispatchProxyPropertyInterface.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
