namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `ClrConfigCacheStopsAtEmptyEntry.cs`.
[<ImpureGuests>]
module ClrConfigCacheStopsAtEmptyEntry =

    let registrations () : ImpureRegistration list =
        [
            // A knob set after an empty environment entry: CLRConfig's
            // startup walk of the environment block stopped at the empty
            // entry, so the knob reads as unset and the configured count of
            // 3 stands, though the PAL lookup still sees the variable.
            ImpureRegistration.runs
                { ImpureCase.make "ClrConfigCacheStopsAtEmptyEntry.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 3
                    KernelConfig =
                        { KernelConfig.Default with
                            ProcessorCount = 3
                            Environment = [ "" ; "DOTNET_PROCESSOR_COUNT=5" ]
                        }
                }
            // `DOTNET_DisableConfigCache` switches that walk off, so every
            // knob is looked up in full and the variable is seen.
            ImpureRegistration.runs
                { ImpureCase.make "ClrConfigCacheStopsAtEmptyEntry.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 5
                    KernelConfig =
                        { KernelConfig.Default with
                            ProcessorCount = 3
                            Environment = [ "DOTNET_DisableConfigCache=1" ; "" ; "DOTNET_PROCESSOR_COUNT=5" ]
                        }
                }
            // The walk's record of knob names is a 256-bit Bloom filter,
            // and `XR` shares `PROCESSOR_COUNT`'s bit, so recording `XR`
            // makes CLRConfig look `PROCESSOR_COUNT` up in full too.
            ImpureRegistration.runs
                { ImpureCase.make "ClrConfigCacheStopsAtEmptyEntry.cs" OraclePolicy.Never with
                    ExpectedReturnCode = 5
                    KernelConfig =
                        { KernelConfig.Default with
                            ProcessorCount = 3
                            Environment = [ "DOTNET_XR=1" ; "" ; "DOTNET_PROCESSOR_COUNT=5" ]
                        }
                }
        ]
