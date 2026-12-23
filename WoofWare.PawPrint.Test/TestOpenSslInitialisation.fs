namespace WoofWare.PawPrint.Test

open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// The OpenSSL shim before `CryptoNative_EnsureOpenSslInitialized` has made it load OpenSSL.
/// `Interop.Crypto`'s class constructor calls that before anything else, so only a guest that declares the
/// imports itself can see this.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestOpenSslInitialisation =

    /// `BODY` is `Main`'s, and must return.
    let private guest (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_OpenSslAvailable")] static extern int OpenSslAvailable();
    [DllImport(Lib, EntryPoint = "CryptoNative_OpenSslVersionNumber")] static extern long OpenSslVersionNumber();
    [DllImport(Lib, EntryPoint = "CryptoNative_GetMaxMdSize")] static extern int GetMaxMdSize();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxDestroy")] static extern void EvpMdCtxDestroy(IntPtr ctx);
    [DllImport(Lib, EntryPoint = "CryptoNative_GetRandomBytes")] static extern int GetRandomBytes(byte* buffer, int length);

    public static int Main(string[] args)
    {
        byte* p = stackalloc byte[8];
        BODY
    }
}
"""
            .Replace ("BODY", body)

    /// Measured on real .NET 10 over every OpenSSL in `OpenSslVersion`.
    [<Test>]
    let ``what does not need OpenSSL is answered before it is loaded`` () : unit =
        let terminalState =
            guest
                """
        if (OpenSslAvailable() != 1) return 1;
        if (GetMaxMdSize() != 64) return 2;
        if (EnsureOpenSslInitialized() != 0) return 3;
        if (EvpSha256() == IntPtr.Zero) return 4;
        // Again does nothing.
        if (EnsureOpenSslInitialized() != 0) return 5;
        return EvpSha256() == IntPtr.Zero ? 6 : 0;
"""
            |> TestEvpDigestNatives.runOnDefaultKernel "OpenSslInitialisation.cs"

        terminalState.LatchedExitCode |> shouldEqual 0

    /// Real .NET dies of a segmentation fault in all of these but the last, which does nothing there for a
    /// null pointer.
    [<TestCase("CryptoNative_EvpSha256", "EvpSha256();")>]
    [<TestCase("CryptoNative_OpenSslVersionNumber", "OpenSslVersionNumber();")>]
    [<TestCase("CryptoNative_GetRandomBytes", "GetRandomBytes(p, 8);")>]
    [<TestCase("CryptoNative_EvpMdCtxDestroy", "EvpMdCtxDestroy(IntPtr.Zero);")>]
    let ``any other native is refused before OpenSSL is loaded`` (entryPoint : string, call : string) : unit =
        let exn =
            Assert.Catch (fun () ->
                guest $"%s{call} return 0;"
                |> TestEvpDigestNatives.runOnDefaultKernel "OpenSslNotInitialised.cs"
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText entryPoint
        exn.Message |> shouldContainText "CryptoNative_EnsureOpenSslInitialized"
