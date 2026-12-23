namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `NewarrNegativeLengthMessage.cs`.
[<ImpureGuests>]
module NewarrNegativeLengthMessage =

    let registrations () : ImpureRegistration list =
        [
            // Which message a negative-length `newarr` reports. CoreCLR has two answers,
            // picked by the allocation helper the JIT emitted for the element type, and
            // for `string[]` on a 64-bit target it picks the one PawPrint does *not*
            // reproduce — so there is no cross-runtime fact here, only PawPrint's own
            // choice of the `AllocateSzArray` message. The exception *type*, which both
            // runtimes agree on, is asserted differentially in
            // `sourcesPure/NewarrLengthValidation.cs`. Recorded in docs/divergences.md.
            ImpureRegistration.runs (ImpureCase.make "NewarrNegativeLengthMessage.cs" OraclePolicy.Never)
        ]
