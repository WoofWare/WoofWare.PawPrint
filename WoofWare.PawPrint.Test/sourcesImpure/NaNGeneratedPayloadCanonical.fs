namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `NaNGeneratedPayloadCanonical.cs`.
[<ImpureGuests>]
module NaNGeneratedPayloadCanonical =

    let registrations () : ImpureRegistration list =
        [
            // PawPrint's contract for the NaN a float opcode makes from non-NaN operands,
            // and for which of two NaN operands it propagates. Impure because the real
            // runtime's answer is the host CPU's: x64 delivers the negative quiet NaN
            // where PawPrint fixes the positive one, so an x64 oracle would disagree.
            ImpureRegistration.runs (ImpureCase.make "NaNGeneratedPayloadCanonical.cs" OraclePolicy.Never)
        ]
