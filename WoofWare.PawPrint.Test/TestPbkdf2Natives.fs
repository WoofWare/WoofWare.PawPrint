namespace WoofWare.PawPrint.Test

open System
open System.Security.Cryptography
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PawPrint.Test.LinuxCoreLibFlavour
open WoofWare.PosixKernel

/// `CryptoNative_Pbkdf2`, behind `Rfc2898DeriveBytes.Pbkdf2` on Linux. (An `Rfc2898DeriveBytes`
/// instance does not reach it: it iterates over an HMAC in managed code.)
///
/// Linux-flavour only, for the reason `TestEvpDigestNatives` gives.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPbkdf2Natives =

    let private hex (bytes : byte[]) : string =
        Convert.ToHexString(bytes).ToLowerInvariant ()

    /// The guest for one algorithm: `ALGORITHM` stands for the digest's name. It is never MD5, which
    /// `Rfc2898DeriveBytes` refuses before the native is reached.
    let guestSource =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    // Raw write(2) rather than Console, so that the only machinery between the key and
    // the assertion is the one under test.
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    static unsafe void Emit(byte[] key)
    {
        fixed (byte* p = key)
        {
            if (Write((IntPtr)1, p, key.Length) != key.Length) throw new Exception("short write");
        }
    }

    public static int Main(string[] args)
    {
        byte[] salt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        Emit(Rfc2898DeriveBytes.Pbkdf2("correct horse", salt, 1000, HashAlgorithmName.ALGORITHM, 100));
        // Both spans are empty, so both pointers are null.
        Emit(Rfc2898DeriveBytes.Pbkdf2(Array.Empty<byte>(), Array.Empty<byte>(), 1, HashAlgorithmName.ALGORITHM, 10));
        return 0;
    }
}
"""

    [<TestCase "SHA1">]
    [<TestCase "SHA256">]
    [<TestCase "SHA384">]
    [<TestCase "SHA512">]
    let ``a key through the OpenSSL natives is the host's on the linux-x64 CoreLib`` (algorithm : string) : unit =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework
                $"Pbkdf2Natives%s{algorithm}.cs"
                frameworkDir
                (guestSource.Replace ("ALGORITHM", algorithm))

        loadedCorelibPath terminalState |> shouldEqual (corelibPath frameworkDir)
        terminalState.LatchedExitCode |> shouldEqual 0

        let name = HashAlgorithmName algorithm

        let expected =
            Array.append
                (Rfc2898DeriveBytes.Pbkdf2 ("correct horse", [| 1uy .. 8uy |], 1000, name, 100))
                (Rfc2898DeriveBytes.Pbkdf2 (Array.empty<byte>, Array.empty<byte>, 1, name, 10))

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    /// A guest that declares the import itself. `BODY` is `Main`'s; `Try` passes good arguments but
    /// for those it is given.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpMdCtxCreate")] static extern IntPtr EvpMdCtxCreate(IntPtr type);
    [DllImport(Lib, EntryPoint = "CryptoNative_Pbkdf2")] static extern int Pbkdf2(byte* password, int passwordLength, byte* salt, int saltLength, int iterations, IntPtr digest, byte* destination, int destinationLength);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        IntPtr sha256 = EvpSha256();
        byte[] input = new byte[] { 1, 2, 3 };
        byte[] output = new byte[8];
        fixed (byte* p = input)
        fixed (byte* o = output)
        {
BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    /// The arguments the shim's own C (`pal_evp.c`) screens each answer -1 and write nothing; and the
    /// key fills exactly the length asked for.
    [<Test>]
    let ``the entry point answers a hand-rolled P/Invoke as the shim's C says`` () : unit =
        let first =
            Rfc2898DeriveBytes.Pbkdf2 ([| 1uy ; 2uy ; 3uy |], [| 1uy ; 2uy ; 3uy |], 2, HashAlgorithmName.SHA256, 4)

        let source =
            handRolled
                $"""
            if (Pbkdf2(p, -1, p, 3, 2, sha256, o, 4) != -1) return 1;
            if (Pbkdf2(p, 3, p, -1, 2, sha256, o, 4) != -1) return 2;
            if (Pbkdf2(p, 3, p, 3, 0, sha256, o, 4) != -1) return 3;
            if (Pbkdf2(p, 3, p, 3, -1, sha256, o, 4) != -1) return 4;
            if (Pbkdf2(p, 3, p, 3, 2, IntPtr.Zero, o, 4) != -1) return 5;
            if (Pbkdf2(p, 3, p, 3, 2, sha256, null, 4) != -1) return 6;
            if (Pbkdf2(p, 3, p, 3, 2, sha256, o, -1) != -1) return 7;
            if (Pbkdf2(p, 3, null, 3, 2, sha256, o, 4) != -1) return 8;
            if (Pbkdf2(null, 3, p, 3, 2, sha256, o, 4) != -1) return 9;
            // The digest is not looked at when another argument already settles the answer.
            if (Pbkdf2(p, -1, p, 3, 2, EvpMdCtxCreate(sha256), o, 4) != -1) return 15;
            for (int i = 0; i < 8; i++) if (output[i] != 0) return 10;

            if (Pbkdf2(p, 3, p, 3, 2, sha256, o, 4) != 1) return 11;
            if (output[0] != %d{first.[0]} || output[1] != %d{first.[1]}) return 12;
            if (output[2] != %d{first.[2]} || output[3] != %d{first.[3]}) return 13;
            for (int i = 4; i < 8; i++) if (output[i] != 0) return 14;
"""

        let terminalState =
            TestEvpDigestNatives.runOnDefaultKernel "Pbkdf2HandRolled.cs" source

        terminalState.LatchedExitCode |> shouldEqual 0

    /// CoreLib returns before the call for an empty destination, and the shim's C does not screen it.
    [<Test>]
    let ``a key of no bytes is refused by name`` () : unit =
        let source = handRolled "            Pbkdf2(p, 3, p, 3, 2, sha256, o, 0);"

        let exn =
            Assert.Catch (fun () ->
                TestEvpDigestNatives.runOnDefaultKernel "Pbkdf2Empty.cs" source
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_Pbkdf2"
        exn.Message |> shouldContainText "destinationLength"

    /// A guest whose password, salt and key are spans of one array, holding `patterned`. It writes the
    /// key out.
    let private oneArrayGuest (passwordAt : int) (saltAt : int) (keyAt : int) (keyLength : int) : string =
        """
using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

public class Program
{
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Write")]
    static extern unsafe int Write(IntPtr fd, byte* buffer, int bufferSize);

    public static unsafe int Main(string[] args)
    {
        byte[] buffer = new byte[256];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = (byte)(i * 7 + 1);
        Span<byte> key = buffer.AsSpan(KEY_AT, KEY_LENGTH);
        Rfc2898DeriveBytes.Pbkdf2(buffer.AsSpan(PASSWORD_AT, 16), buffer.AsSpan(SALT_AT, 16), key, 3, HashAlgorithmName.SHA256);
        fixed (byte* p = key)
        {
            return Write((IntPtr)1, p, key.Length) == key.Length ? 0 : 1;
        }
    }
}
"""
            .Replace("PASSWORD_AT", string<int> passwordAt)
            .Replace("SALT_AT", string<int> saltAt)
            .Replace("KEY_AT", string<int> keyAt)
            .Replace ("KEY_LENGTH", string<int> keyLength)

    let private patterned : byte[] = Array.init 256 (fun i -> byte (i * 7 + 1))

    // Measured on real .NET 10 over OpenSSL 1.1.1w, 3.0.2, 3.0.22, 3.5.10 and 3.6.5: each of these gives
    // the key it gives when nothing overlaps.
    [<TestCase(200, 0, 0, 32, TestName = "the salt in the only block")>]
    [<TestCase(200, 64, 0, 96, TestName = "the salt at the start of the last block")>]
    [<TestCase(200, 96, 0, 96, TestName = "the salt just after the key")>]
    [<TestCase(200, 0, 16, 64, TestName = "the salt just before the key")>]
    [<TestCase(0, 200, 0, 96, TestName = "the password in the first block")>]
    [<TestCase(40, 200, 0, 96, TestName = "the password in the second block")>]
    let ``a key may overwrite an input OpenSSL has finished with``
        (passwordAt : int, saltAt : int, keyAt : int, keyLength : int)
        : unit
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let terminalState =
            runOnLinuxFramework "Pbkdf2Overlap.cs" frameworkDir (oneArrayGuest passwordAt saltAt keyAt keyLength)

        terminalState.LatchedExitCode |> shouldEqual 0

        let expected =
            Rfc2898DeriveBytes.Pbkdf2 (
                Array.sub patterned passwordAt 16,
                Array.sub patterned saltAt 16,
                3,
                HashAlgorithmName.SHA256,
                keyLength
            )

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> hex
        |> shouldEqual (hex expected)

    // OpenSSL 1.1.1 reads the salt again for each block, after writing the blocks before it, and OpenSSL
    // 3 copies it first, so the versions named above derive different keys from each of these.
    [<TestCase(0, 0, 64, TestName = "the salt at the start of the first block")>]
    [<TestCase(15, 30, 64, TestName = "the salt's last byte in the first block")>]
    [<TestCase(31, 0, 64, TestName = "the salt's first byte in the first block")>]
    [<TestCase(40, 0, 96, TestName = "the salt in the second block of three")>]
    let ``a key that overwrites the salt while it is still needed is refused``
        (saltAt : int, keyAt : int, keyLength : int)
        : unit
        =
        let frameworkDir = FrameworkUnderTest.requireLinuxFrameworkDirectory ()

        let exn =
            Assert.Catch (fun () ->
                runOnLinuxFramework "Pbkdf2SaltOverwritten.cs" frameworkDir (oneArrayGuest 200 saltAt keyAt keyLength)
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_Pbkdf2"
        exn.Message |> shouldContainText "overlap"
