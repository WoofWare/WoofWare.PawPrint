namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint
open WoofWare.PawPrint.Test

/// Registers `ProcessorCountConfigured.cs`.
[<ImpureGuests>]
module ProcessorCountConfigured =

    let registrations () : ImpureRegistration list =
        [
            // A host-configured `KernelConfig.ProcessorCount` must actually
            // reach the guest, and must do so before the entry type's
            // `.cctor` runs — CoreLib latches `Environment.ProcessorCount`
            // into a static on first read, so applying the configuration any
            // later than `Program.prepare` does would leave a guest that
            // reads it during static initialisation observing the default.
            // 4 rather than 1 so that a regression to "always the default"
            // is a failure rather than a coincidence.
            ImpureRegistration.runs
                { ImpureCase.make "ProcessorCountConfigured.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            ProcessorCount = 4
                        }
                }
            // Same guest, reached the other way: the count comes from the
            // guest-visible `DOTNET_PROCESSOR_COUNT` knob rather than from
            // `KernelConfig.ProcessorCount`, which stays at its default.
            // Covers the whole chain (env overlay -> kernel table ->
            // `effectiveProcessorCount` -> the native handler), where
            // `TestEffectiveProcessorCount` covers the resolution rules
            // themselves.
            ImpureRegistration.runs
                { ImpureCase.make "ProcessorCountConfigured.cs" OraclePolicy.Never with
                    KernelConfig =
                        { KernelConfig.Default with
                            Environment = [ "DOTNET_PROCESSOR_COUNT=4" ]
                        }
                }
        ]
