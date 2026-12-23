namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `XmlSerializerRoundTrip.cs`.
[<ImpureGuests>]
module XmlSerializerRoundTrip =

    let registrations () : ImpureRegistration list =
        [
            // `XmlSerializer` over a plain class, down the path that asks the binder for a
            // pregenerated `*.XmlSerializers` assembly. It takes that path only with the
            // dynamic-code switch on; with it off, it interprets the type by reflection.
            ImpureRegistration.runs
                { ImpureCase.make "XmlSerializerRoundTrip.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
