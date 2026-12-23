namespace WoofWare.PawPrint.Test.ImpureGuests

open FsUnitTyped
open WoofWare.PawPrint
open WoofWare.PawPrint.Test
open WoofWare.PosixKernel

/// Registers `DynamicModuleVersionIdEntropy.cs`.
[<ImpureGuests>]
module DynamicModuleVersionIdEntropy =

    let registrations () : ImpureRegistration list =
        [
            // A dynamic module's version ID is the runtime's own draw of sixteen
            // secure random bytes, which must move the kernel's pool on, or the
            // next `Guid.NewGuid` would repeat bytes a version ID already used.
            // Nothing else in the guest asks for random bytes.
            //
            // The pool is PawPrint's; a real runtime has no pool to compare.
            ImpureRegistration.runs
                { ImpureCase.make "DynamicModuleVersionIdEntropy.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                    AssertTerminalState =
                        Some (fun state ->
                            let _, expected =
                                MinipalRandom.coreClrSecureRandomBytes
                                    "test"
                                    (ThreadId 0)
                                    16
                                    (KernelConfig.toKernel KernelConfig.Default)

                            (UnixSystem.entropyPool state.Kernel.System)
                            |> shouldEqual (UnixSystem.entropyPool expected.System)
                        )
                }
        ]
