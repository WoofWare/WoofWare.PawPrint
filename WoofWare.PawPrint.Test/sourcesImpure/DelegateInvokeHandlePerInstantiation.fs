namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `DelegateInvokeHandlePerInstantiation.cs`.
[<ImpureGuests>]
module DelegateInvokeHandlePerInstantiation =

    let registrations () : ImpureRegistration list =
        [
            // PawPrint's side of a recorded divergence -- `Delegate::GetInvokeMethod` answers
            // per exact instantiation where CoreCLR answers per canonical form, so two
            // reference-type instantiations of one generic delegate definition get two
            // handles here and one there. Impure because the differential oracle disagrees by
            // construction: the guest's check 3 returns 3 on real .NET. The pairs both
            // runtimes agree on are asserted in `sourcesPure/DelegateDynamicInvoke.cs`.
            //
            // Measured: the guest exits 3 on real .NET and 0 here, which is the divergence
            // itself rather than a PawPrint bug.
            ImpureRegistration.runs (ImpureCase.make "DelegateInvokeHandlePerInstantiation.cs" OraclePolicy.Never)
        ]
