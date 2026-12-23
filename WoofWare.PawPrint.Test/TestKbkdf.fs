namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// KBKDF in counter mode over HMAC, which is `SP800108HmacCounterKdf`: the derivation itself against the
/// host's, and the OpenSSL native against what real .NET 10.0.15 did on Linux with each OpenSSL in
/// `OpenSslVersion`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestKbkdf =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    /// The digests `SP800108HmacCounterKdf` takes.
    let private algorithms : TestCaseData list =
        [
            EvpDigestAlgorithm.Sha1, HashAlgorithmName.SHA1
            EvpDigestAlgorithm.Sha256, HashAlgorithmName.SHA256
            EvpDigestAlgorithm.Sha384, HashAlgorithmName.SHA384
            EvpDigestAlgorithm.Sha512, HashAlgorithmName.SHA512
            EvpDigestAlgorithm.Sha3_256, HashAlgorithmName.SHA3_256
            EvpDigestAlgorithm.Sha3_384, HashAlgorithmName.SHA3_384
            EvpDigestAlgorithm.Sha3_512, HashAlgorithmName.SHA3_512
        ]
        |> List.map (fun (algorithm, name) -> TestCaseData (algorithm, name))

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private KbkdfPath =
        | NoKey
        | NoLabel
        | NoContext
        /// An output that takes several blocks, the last cut short.
        | PartialLastBlock
        | WholeBlocks

    let private genBytes : Gen<byte[]> =
        Gen.oneof [ Gen.constant 0 ; Gen.choose (1, 200) ]
        >>= fun length -> Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    [<TestCaseSource(nameof algorithms)>]
    let ``derived keys are the host's`` (algorithm : EvpDigestAlgorithm, name : HashAlgorithmName) : unit =
        HostDigest.require algorithm
        let digestSize = EvpDigestAlgorithm.digestSize algorithm

        let genLength =
            Gen.oneof
                [
                    Gen.choose (1, 4) |> Gen.map (fun blocks -> blocks * digestSize)
                    Gen.choose (1, 300)
                    // The counter goes past one byte.
                    Gen.choose (256 * digestSize, 258 * digestSize)
                ]

        let property
            (cover : KbkdfPath -> unit)
            ((key : byte[], label : byte[]), (context : byte[], length : int))
            : unit
            =
            Kbkdf.derive
                algorithm
                (ImmutableArray.CreateRange key)
                (ImmutableArray.CreateRange label)
                (ImmutableArray.CreateRange context)
                length
            |> hex
            |> shouldEqual (hex (SP800108HmacCounterKdf.DeriveBytes (key, name, label, context, length)))

            if key.Length = 0 then
                cover KbkdfPath.NoKey

            if label.Length = 0 then
                cover KbkdfPath.NoLabel

            if context.Length = 0 then
                cover KbkdfPath.NoContext

            if length % digestSize = 0 then
                cover KbkdfPath.WholeBlocks
            elif length > digestSize then
                cover KbkdfPath.PartialLastBlock

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip (Gen.zip genBytes genBytes) (Gen.zip genBytes genLength)))
                property

        for path in
            [
                KbkdfPath.NoKey
                KbkdfPath.NoLabel
                KbkdfPath.NoContext
                KbkdfPath.PartialLastBlock
                KbkdfPath.WholeBlocks
            ] do
            coverage.Count path |> shouldBeGreaterThan 30

    let private withOpenSsl (version : OpenSslVersion) (name : string) (source : string) : IlMachineState =
        LinuxCoreLibFlavour.runOnLinuxFrameworkWith
            (fun kernel ->
                { kernel with
                    OpenSslVersion = version
                }
            )
            name
            (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
            source

    /// `SP800108HmacCounterKdf` over every digest it takes.
    let private guestSource =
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

    static byte[] Data(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + (i >> 5)) ^ 0x5A);
        }
        return data;
    }

    static unsafe void Emit(byte[] bytes)
    {
        fixed (byte* p = bytes)
        {
            if (Write((IntPtr)1, p, bytes.Length) != bytes.Length) throw new Exception("short write");
        }
    }

    public static int Main(string[] args)
    {
        HashAlgorithmName[] algorithms =
        {
            HashAlgorithmName.SHA1, HashAlgorithmName.SHA256, HashAlgorithmName.SHA384, HashAlgorithmName.SHA512,
            HashAlgorithmName.SHA3_256, HashAlgorithmName.SHA3_384, HashAlgorithmName.SHA3_512,
        };

        foreach (HashAlgorithmName algorithm in algorithms)
        {
            Emit(SP800108HmacCounterKdf.DeriveBytes(Data(33), algorithm, Data(20), Data(30), 150));
            // A key longer than the digest's block, and nothing else.
            Emit(SP800108HmacCounterKdf.DeriveBytes(Data(150), algorithm, new byte[0], new byte[0], 1));
        }

        // An empty key, as an array and as a null span, and the other two as null spans.
        Emit(SP800108HmacCounterKdf.DeriveBytes(new byte[0], HashAlgorithmName.SHA256, new byte[0], new byte[0], 40));
        byte[] fromNull = new byte[40];
        SP800108HmacCounterKdf.DeriveBytes(default(ReadOnlySpan<byte>), HashAlgorithmName.SHA256, default(ReadOnlySpan<byte>), default(ReadOnlySpan<byte>), fromNull);
        Emit(fromNull);

        if (SP800108HmacCounterKdf.DeriveBytes(Data(5), HashAlgorithmName.SHA256, Data(5), Data(5), 0).Length != 0) return 1;

        using (SP800108HmacCounterKdf kdf = new SP800108HmacCounterKdf(Data(40), HashAlgorithmName.SHA256))
        {
            Emit(kdf.DeriveKey("label", "context", 33));
            Emit(kdf.DeriveKey(Data(3), Data(4), 32));
        }

        return 0;
    }
}
"""

    /// OpenSSL 1.1 has no KBKDF, and CoreLib derives the key for itself there.
    [<TestCase "1.1.1w">]
    [<TestCase "3.0.2">]
    [<TestCase "3.0.22">]
    [<TestCase "3.5.10">]
    [<TestCase "3.6.5">]
    let ``keys derived on the linux-x64 CoreLib are the recorded ones`` (release : string) : unit =
        let version =
            match release with
            | "1.1.1w" -> OpenSslVersion.V1_1_1w
            | "3.0.2" -> OpenSslVersion.V3_0_2
            | "3.0.22" -> OpenSslVersion.V3_0_22
            | "3.5.10" -> OpenSslVersion.V3_5_10
            | "3.6.5" -> OpenSslVersion.V3_6_5
            | other -> failwith $"unexpected OpenSSL release %s{other}"

        let terminalState = withOpenSsl version $"Kbkdf%s{release}.cs" guestSource

        terminalState.LatchedExitCode |> shouldEqual 0

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> SHA256.HashData
        |> hex
        |> shouldEqual "52b0c49e506792b473a1d596763a83fbdcdd6240ff47c04fcee25b5690c067e2"

    /// What `SP800108HmacCounterKdf` cannot be made to do. Real .NET exits with 0 on each OpenSSL 3 in
    /// `OpenSslVersion`.
    let private handRolledSource =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFetch")] static extern IntPtr EvpKdfFetch(byte* algorithm, int* haveFeature);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFree")] static extern void EvpKdfFree(IntPtr kdf);
    [DllImport(Lib, EntryPoint = "CryptoNative_KbkdfHmacOneShot")] static extern int Derive(IntPtr kdf, byte* key, int keyLength, byte* algorithm, byte* label, int labelLength, byte* context, int contextLength, byte* destination, int destinationLength);

    static bool Same(byte* a, byte* b, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    public static int Main(string[] args)
    {
        // The shim binds libcrypto's functions here, and crashes if used before it.
        if (EnsureOpenSslInitialized() != 0) return 1;

        byte[] input = new byte[64];
        for (int i = 0; i < input.Length; i++) input[i] = (byte)(i * 7 + 1);
        byte[] output = new byte[256];
        for (int i = 0; i < output.Length; i++) output[i] = 0xEE;

        fixed (byte* name = "KBKDF\0"u8)
        fixed (byte* sha256 = "SHA256\0"u8)
        fixed (byte* md5 = "MD5\0"u8)
        fixed (byte* zero = new byte[1])
        fixed (byte* p = input)
        fixed (byte* a = output)
        {
            byte* b = a + 64;
            byte* c = a + 128;
            int have = 7;
            IntPtr kdf = EvpKdfFetch(name, &have);
            if (have != 1) return 2;

            // Nothing past the length asked for is written.
            if (Derive(kdf, p, 20, sha256, p, 5, p, 6, a, 40) != 1) return 3;
            for (int i = 40; i < 64; i++) if (a[i] != 0xEE) return 4;
            // The length is part of what is authenticated, so a shorter key is not the start of a longer one.
            if (Derive(kdf, p, 20, sha256, p, 5, p, 6, b, 39) != 1 || Same(a, b, 39)) return 5;
            // Where the label ends and the context begins is too.
            if (Derive(kdf, p, 20, sha256, p, 6, p, 5, b, 40) != 1 || Same(a, b, 40)) return 6;

            // CoreLib has no KBKDF over MD5, but OpenSSL does.
            if (Derive(kdf, p, 20, md5, p, 5, p, 6, b, 40) != 1 || Same(a, b, 40)) return 7;

            // An empty key is one zero byte, whether or not it is a null pointer.
            if (Derive(kdf, zero, 1, sha256, p, 5, p, 6, a, 40) != 1) return 8;
            if (Derive(kdf, null, 0, sha256, p, 5, p, 6, b, 40) != 1 || !Same(a, b, 40)) return 9;
            if (Derive(kdf, p, 0, sha256, p, 5, p, 6, c, 40) != 1 || !Same(a, c, 40)) return 10;

            // So with an empty label or context, but for the byte.
            if (Derive(kdf, p, 20, sha256, p, 0, p, 0, a, 40) != 1) return 11;
            if (Derive(kdf, p, 20, sha256, null, 0, null, 0, b, 40) != 1 || !Same(a, b, 40)) return 12;

            // The output may be written over the inputs.
            if (Derive(kdf, p, 20, sha256, p + 10, 20, p + 20, 20, a, 40) != 1) return 13;
            if (Derive(kdf, p, 20, sha256, p + 10, 20, p + 20, 20, p + 5, 40) != 1 || !Same(a, p + 5, 40)) return 14;

            EvpKdfFree(kdf);
        }

        return 0;
    }
}
"""

    [<Test>]
    let ``the entry point answers a hand-rolled P/Invoke as real OpenSSL does`` () : unit =
        (withOpenSsl OpenSslVersion.V3_5_10 "KbkdfHandRolled.cs" handRolledSource).LatchedExitCode
        |> shouldEqual 0

    /// Measured on real .NET 10 over 1.1.1w, where only a hand-rolled P/Invoke gets this far.
    [<Test>]
    let ``OpenSSL 1.1 has nothing to derive a key with, and looks at no argument`` () : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_KbkdfHmacOneShot")] static extern int Derive(IntPtr kdf, byte* key, int keyLength, byte* algorithm, byte* label, int labelLength, byte* context, int contextLength, byte* destination, int destinationLength);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte output = 7;
        if (Derive(IntPtr.Zero, &output, 1, null, &output, 1, &output, 1, &output, 1) != 0) return 1;
        return output == 7 ? 0 : 2;
    }
}
"""

        (withOpenSsl OpenSslVersion.V1_1_1w "KbkdfWithoutEvpKdf.cs" source).LatchedExitCode
        |> shouldEqual 0

    /// Calls the shim's C asserts are never made, or whose answer PawPrint does not know.
    let private refused : TestCaseData list =
        [
            "a null EVP_KDF", "Derive(IntPtr.Zero, p, 4, sha256, p, 4, p, 4, p, 32);", [ "null EVP_KDF" ]
            "an EVP_KDF that has been given up",
            "EvpKdfFree(kdf); Derive(kdf, p, 4, sha256, p, 4, p, 4, p, 32);",
            [ "no reference" ]
            "another algorithm's EVP_KDF",
            "Derive(EvpKdfFetch(hkdfName, &have), p, 4, sha256, p, 4, p, 4, p, 32);",
            [ "HKDF" ]
            "a digest by another name", "Derive(kdf, p, 4, hkdfName, p, 4, p, 4, p, 32);", [ "algorithm" ; "HKDF" ]
            "a negative key length", "Derive(kdf, p, -1, sha256, p, 4, p, 4, p, 32);", [ "keyLength" ]
            "a null key with a length", "Derive(kdf, null, 4, sha256, p, 4, p, 4, p, 32);", [ "key is null" ]
            "a negative label length", "Derive(kdf, p, 4, sha256, p, -1, p, 4, p, 32);", [ "labelLength" ]
            "a null label with a length", "Derive(kdf, p, 4, sha256, null, 4, p, 4, p, 32);", [ "label is null" ]
            "a negative context length", "Derive(kdf, p, 4, sha256, p, 4, p, -1, p, 32);", [ "contextLength" ]
            "a null context with a length", "Derive(kdf, p, 4, sha256, p, 4, null, 4, p, 32);", [ "context is null" ]
            "no output", "Derive(kdf, p, 4, sha256, p, 4, p, 4, p, 0);", [ "destinationLength" ]
            "a negative output length", "Derive(kdf, p, 4, sha256, p, 4, p, 4, p, -1);", [ "destinationLength" ]
            "more output than its length can be encoded for",
            "Derive(kdf, p, 4, sha256, p, 4, p, 4, p, 0x20000000);",
            [ "destinationLength" ]
            "a null output", "Derive(kdf, p, 4, sha256, p, 4, p, 4, null, 32);", [ "destination" ]
        ]
        |> List.map (fun (name, call, expected) -> TestCaseData(call, expected).SetArgDisplayNames name)

    [<TestCaseSource(nameof refused)>]
    let ``a call with no known answer is refused by name`` (call : string, expected : string list) : unit =
        let source =
            """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFetch")] static extern IntPtr EvpKdfFetch(byte* algorithm, int* haveFeature);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFree")] static extern void EvpKdfFree(IntPtr kdf);
    [DllImport(Lib, EntryPoint = "CryptoNative_KbkdfHmacOneShot")] static extern int Derive(IntPtr kdf, byte* key, int keyLength, byte* algorithm, byte* label, int labelLength, byte* context, int contextLength, byte* destination, int destinationLength);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        int have = 0;
        byte* p = stackalloc byte[64];
        fixed (byte* name = "KBKDF\0"u8)
        fixed (byte* hkdfName = "HKDF\0"u8)
        fixed (byte* sha256 = "SHA256\0"u8)
        {
            IntPtr kdf = EvpKdfFetch(name, &have);
            CALL
        }
        return have;
    }
}
"""

        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                source.Replace ("CALL", call)
                |> withOpenSsl OpenSslVersion.V3_5_10 "KbkdfRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in "CryptoNative_KbkdfHmacOneShot" :: expected do
            exn.Message |> shouldContainText expected
