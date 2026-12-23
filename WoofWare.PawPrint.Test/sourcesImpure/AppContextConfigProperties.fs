namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `AppContextConfigProperties.cs`.
[<ImpureGuests>]
module AppContextConfigProperties =

    let registrations () : ImpureRegistration list =
        [
            // Host-seeded AppContext properties, as `hostpolicy` installs them from
            // `runtimeconfig.json`. Impure because the differential oracle loads the
            // guest in-process on the host runtime, whose AppContext was seeded before
            // this test process started and cannot be reseeded; "what the host put in
            // AppContext" is therefore a PawPrint-only fact.
            ImpureRegistration.runs
                { ImpureCase.make "AppContextConfigProperties.cs" OraclePolicy.Never with
                    AppContext =
                        AppContextProperties.ofMap (
                            Map.ofList
                                [
                                    "Test.String", "hello world"
                                    "Test.Astral", "p\U0001F436w"
                                    "Test.Empty", ""
                                    "Test.True", "true"
                                    "Test.False", "false"
                                ]
                        )
                }
        ]
