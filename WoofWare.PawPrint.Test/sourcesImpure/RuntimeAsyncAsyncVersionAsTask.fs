namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `RuntimeAsyncAsyncVersionAsTask.cs`.
[<ImpureGuests>]
module RuntimeAsyncAsyncVersionAsTask =

    let registrations () : ImpureRegistration list =
        [
            ImpureRegistration.parkedEverywhere
                """An await of an async version whose IL ends in the `AsTask` tail shape (stage 4c of `docs/plans/2026-11-11-runtime-async.md`), reached through `TarFile.CreateFromDirectoryAsync` of a directory the guest makes, which is why it is impure. It stops before any await, on both runtimes: `TarWriter.ConstructEntryForWriting` names a file entry's owner from the passwd database whatever the entry's format, and "Unimplemented native method (PInvokeImpl libSystem.Native!SystemNative_GetPwUidR)" (measured). Un-park when `SystemNative_GetPwUidR`, and the group lookup after it, are implemented. Verified to exit 0 on real .NET 10 and 11."""
                (ImpureCase.make "RuntimeAsyncAsyncVersionAsTask.cs" OraclePolicy.Never)
        ]
