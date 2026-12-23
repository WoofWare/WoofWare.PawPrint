namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Security.Cryptography
open FSharp.Reflection
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

/// HKDF: the derivation itself against the host's, and the OpenSSL natives against what real .NET 10.0.15
/// did on Linux with each OpenSSL in `OpenSslVersion`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestHkdf =

    let private hex (bytes : byte seq) : string =
        Convert.ToHexString(Seq.toArray bytes).ToLowerInvariant ()

    let private host (algorithm : EvpDigestAlgorithm) : HashAlgorithmName =
        match algorithm with
        | EvpDigestAlgorithm.Md5 -> HashAlgorithmName.MD5
        | EvpDigestAlgorithm.Sha1 -> HashAlgorithmName.SHA1
        | EvpDigestAlgorithm.Sha256 -> HashAlgorithmName.SHA256
        | EvpDigestAlgorithm.Sha384 -> HashAlgorithmName.SHA384
        | EvpDigestAlgorithm.Sha512 -> HashAlgorithmName.SHA512
        | EvpDigestAlgorithm.Sha3_256 -> HashAlgorithmName.SHA3_256
        | EvpDigestAlgorithm.Sha3_384 -> HashAlgorithmName.SHA3_384
        | EvpDigestAlgorithm.Sha3_512 -> HashAlgorithmName.SHA3_512

    /// Every case of the union, so that a digest cannot be modelled without its HKDF being tested.
    let private algorithms : EvpDigestAlgorithm list =
        FSharpType.GetUnionCases typeof<EvpDigestAlgorithm>
        |> Seq.map (fun case -> FSharpValue.MakeUnion (case, [||]) |> unbox<EvpDigestAlgorithm>)
        |> List.ofSeq

    /// RFC 5869's first and third test cases: the pseudorandom key, then the output.
    [<TestCase("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b",
               "000102030405060708090a0b0c",
               "f0f1f2f3f4f5f6f7f8f9",
               "077709362c2e32df0ddc3f0dc47bba6390b6c73bb50f9c3122ec844ad7c2b3e5",
               "3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865")>]
    [<TestCase("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b",
               "",
               "",
               "19ef24a32c717b167f33a91d6f648bdf96596776afdb6377ac434c1c293ccb04",
               "8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8")>]
    let ``known answers for SHA-256`` (key : string, salt : string, info : string, prk : string, output : string) =
        let bytes (hex : string) : ImmutableArray<byte> =
            ImmutableArray.CreateRange (Convert.FromHexString hex)

        let extracted = Hkdf.extract EvpDigestAlgorithm.Sha256 (bytes salt) (bytes key)
        hex extracted |> shouldEqual prk

        Hkdf.expand EvpDigestAlgorithm.Sha256 extracted (bytes info) (output.Length / 2)
        |> hex
        |> shouldEqual output

    /// The parts of an implementation the comparison with the host must be seen to reach.
    [<RequireQualifiedAccess>]
    type private HkdfPath =
        | NoSalt
        | NoInfo
        /// An output that takes several blocks, the last cut short.
        | PartialLastBlock
        | WholeBlocks

    let private genBytes : Gen<byte[]> =
        Gen.oneof [ Gen.constant 0 ; Gen.choose (1, 200) ]
        >>= fun length -> Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte)

    [<TestCaseSource(nameof algorithms)>]
    let ``extracted and expanded keys are the host's`` (algorithm : EvpDigestAlgorithm) : unit =
        HostDigest.require algorithm
        let digestSize = EvpDigestAlgorithm.digestSize algorithm

        let genLength =
            Gen.oneof
                [
                    Gen.choose (1, 4) |> Gen.map (fun blocks -> blocks * digestSize)
                    Gen.choose (1, 300)
                    Gen.constant (255 * digestSize)
                ]

        let property (cover : HkdfPath -> unit) ((key : byte[], salt : byte[]), (info : byte[], length : int)) : unit =
            let prk =
                Hkdf.extract algorithm (ImmutableArray.CreateRange salt) (ImmutableArray.CreateRange key)

            hex prk |> shouldEqual (hex (HKDF.Extract (host algorithm, key, salt)))

            Hkdf.expand algorithm prk (ImmutableArray.CreateRange info) length
            |> hex
            |> shouldEqual (hex (HKDF.Expand (host algorithm, Seq.toArray prk, length, info)))

            if salt.Length = 0 then
                cover HkdfPath.NoSalt

            if info.Length = 0 then
                cover HkdfPath.NoInfo

            if length % digestSize = 0 then
                cover HkdfPath.WholeBlocks
            elif length > digestSize then
                cover HkdfPath.PartialLastBlock

        let coverage =
            CoverageSample.check
                (Config.QuickThrowOnFailure.WithMaxTest 300)
                (Arb.fromGen (Gen.zip (Gen.zip genBytes genBytes) (Gen.zip genBytes genLength)))
                property

        for path in
            [
                HkdfPath.NoSalt
                HkdfPath.NoInfo
                HkdfPath.PartialLastBlock
                HkdfPath.WholeBlocks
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

    /// Each version, with the exit code of `handRolledSource` on it.
    let private versions : (OpenSslVersion * int) list =
        [
            // HKDF is CoreLib's own there.
            OpenSslVersion.V1_1_1w, 100
            OpenSslVersion.V3_0_2, 101
            OpenSslVersion.V3_0_22, 102
            OpenSslVersion.V3_5_10, 102
            OpenSslVersion.V3_6_5, 103
        ]

    let private everyVersion : OpenSslVersion list = List.map fst versions

    let private handRolledCases : TestCaseData list =
        versions
        |> List.map (fun (version, exitCode) -> TestCaseData (version, exitCode))

    /// 3.6.5 took an info of every length it was given.
    [<Test>]
    let ``an info longer than was measured is refused`` () : unit =
        OpenSslVersion.hkdfAcceptsInfo 300_000_000 OpenSslVersion.V3_6_5
        |> shouldEqual true

        let exn =
            Assert.Catch (fun () -> OpenSslVersion.hkdfAcceptsInfo 300_000_001 OpenSslVersion.V3_6_5 |> ignore<bool>)

        exn.Message |> shouldContainText "300000001"

    /// `System.Security.Cryptography.HKDF` over every digest it takes.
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
            HashAlgorithmName.MD5, HashAlgorithmName.SHA1, HashAlgorithmName.SHA256, HashAlgorithmName.SHA384,
            HashAlgorithmName.SHA512, HashAlgorithmName.SHA3_256, HashAlgorithmName.SHA3_384, HashAlgorithmName.SHA3_512,
        };

        foreach (HashAlgorithmName algorithm in algorithms)
        {
            byte[] prk = HKDF.Extract(algorithm, Data(100), Data(200));
            Emit(prk);
            Emit(HKDF.Expand(algorithm, prk, prk.Length * 2, Data(9)));
            Emit(HKDF.DeriveKey(algorithm, Data(77), prk.Length * 3 + 5, Data(30), Data(50)));
            // No salt and no info.
            Emit(HKDF.DeriveKey(algorithm, Data(77), 1));
        }

        // An empty key that is not a null one, and an info as long as every OpenSSL accepts.
        Emit(HKDF.DeriveKey(HashAlgorithmName.SHA256, new byte[0], 40, Data(5), Data(5)));
        Emit(HKDF.DeriveKey(HashAlgorithmName.SHA256, Data(32), 40, Data(5), Data(2048)));

        // The output overlaps every input.
        byte[] shared = Data(200);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared.AsSpan(0, 40), shared.AsSpan(10, 150), shared.AsSpan(20, 50), shared.AsSpan(90, 60));
        Emit(shared);
        return 0;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``keys derived on the linux-x64 CoreLib are the recorded ones`` (version : OpenSslVersion) : unit =
        let terminalState = withOpenSsl version $"Hkdf%O{version}.cs" guestSource

        terminalState.LatchedExitCode |> shouldEqual 0

        OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
        |> Seq.toArray
        |> SHA256.HashData
        |> hex
        |> shouldEqual "d46c45e0df354435a2674438b15d96d406d092b7c1c82fb833ec4f4a3a003370"

    /// What `HKDF` cannot be made to do: the failures it screens for itself, absent salts and infos of
    /// every kind, and that a failure writes nothing. It ends with a code for how long an info may be.
    let private handRolledSource =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpSha256")] static extern IntPtr EvpSha256();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFetch")] static extern IntPtr EvpKdfFetch(byte* algorithm, int* haveFeature);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFree")] static extern void EvpKdfFree(IntPtr kdf);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfDeriveKey")] static extern int HkdfDeriveKey(IntPtr kdf, byte* ikm, int ikmLength, byte* algorithm, byte* salt, int saltLength, byte* info, int infoLength, byte* destination, int destinationLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfExpand")] static extern int HkdfExpand(IntPtr kdf, byte* prk, int prkLength, byte* algorithm, byte* info, int infoLength, byte* destination, int destinationLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfExtract")] static extern int HkdfExtract(IntPtr kdf, byte* ikm, int ikmLength, byte* algorithm, byte* salt, int saltLength, byte* destination, int destinationLength);

    static byte[] Name(string name)
    {
        byte[] bytes = new byte[name.Length + 1];
        for (int i = 0; i < name.Length; i++) bytes[i] = (byte)name[i];
        return bytes;
    }

    static bool Untouched(byte[] output)
    {
        foreach (byte b in output)
        {
            if (b != 0xEE) return false;
        }
        return true;
    }

    static bool Same(byte[] a, byte[] b, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    static byte[] Fresh(int length)
    {
        byte[] output = new byte[length];
        for (int i = 0; i < length; i++) output[i] = 0xEE;
        return output;
    }

    public static int Main(string[] args)
    {
        // The shim binds libcrypto's functions here, and crashes if used before it.
        if (EnsureOpenSslInitialized() != 0) return 1;

        fixed (byte* hkdfName = Name("HKDF"))
        fixed (byte* kbkdfName = Name("KBKDF"))
        fixed (byte* sha256 = Name("SHA256"))
        {
            int have = 7;
            IntPtr hkdf = EvpKdfFetch(hkdfName, &have);
            if (have == 0)
            {
                if (hkdf != IntPtr.Zero) return 2;
                have = 7;
                if (EvpKdfFetch(kbkdfName, &have) != IntPtr.Zero || have != 0) return 3;
                // Nothing looks at its arguments, whatever they are.
                byte[] none = Fresh(40);
                fixed (byte* n = none)
                {
                    if (HkdfDeriveKey(IntPtr.Zero, null, -5, null, null, 3, null, 3, n, -1) != 0) return 35;
                    if (HkdfExpand(IntPtr.Zero, n, 5, sha256, n, 5, n, 40) != 0) return 36;
                    if (HkdfExtract(IntPtr.Zero, n, 5, sha256, n, 5, n, 32) != 0) return 37;
                }
                if (!Untouched(none)) return 38;
                EvpKdfFree(EvpSha256());
                // Says which kind of OpenSSL this is.
                return 100;
            }

            if (have != 1 || hkdf == IntPtr.Zero) return 4;
            have = 7;
            IntPtr kbkdf = EvpKdfFetch(kbkdfName, &have);
            if (have != 1 || kbkdf == IntPtr.Zero || kbkdf == hkdf) return 5;
            EvpKdfFree(kbkdf);

            // Freeing one reference leaves another usable.
            EvpKdfFree(EvpKdfFetch(hkdfName, &have));

            byte[] input = new byte[64];
            for (int i = 0; i < input.Length; i++) input[i] = (byte)(i * 7 + 1);
            byte[] expected = Fresh(48);
            byte[] other = Fresh(48);
            byte[] failed = Fresh(255 * 32 + 1);

            fixed (byte* p = input)
            fixed (byte* e = expected)
            fixed (byte* o = other)
            fixed (byte* f = failed)
            {
                if (HkdfDeriveKey(hkdf, p, 20, sha256, p, 5, p, 6, e, 40) != 1) return 6;
                for (int i = 40; i < 48; i++) if (expected[i] != 0xEE) return 7;

                // Extract then expand is the same thing.
                byte[] prk = Fresh(33);
                fixed (byte* k = prk)
                {
                    if (HkdfExtract(hkdf, p, 20, sha256, p, 5, k, 32) != 1 || prk[32] != 0xEE) return 8;
                    if (HkdfExpand(hkdf, k, 32, sha256, p, 6, o, 40) != 1) return 9;
                }
                if (!Same(expected, other, 48)) return 10;

                // A salt or info that is null, or of a negative length, is an absent one.
                if (HkdfDeriveKey(hkdf, p, 20, sha256, null, 0, null, 0, e, 40) != 1) return 11;
                if (HkdfDeriveKey(hkdf, p, 20, sha256, null, 5, p, -1, o, 40) != 1) return 12;
                if (!Same(expected, other, 48)) return 13;
                if (HkdfDeriveKey(hkdf, p, 20, sha256, p, -1, null, 5, o, 40) != 1) return 14;
                if (!Same(expected, other, 48)) return 15;

                // A short key is accepted, even by the half that is given a pseudorandom key.
                if (HkdfExpand(hkdf, p, 5, sha256, p, 6, o, 40) != 1) return 16;
                if (HkdfExpand(hkdf, p, 0, sha256, p, 6, o, 40) != 1) return 17;

                // A null key fails, whatever is done with it.
                if (HkdfDeriveKey(hkdf, null, 0, sha256, p, 5, p, 6, f, 40) != 0) return 18;
                if (HkdfExpand(hkdf, null, 0, sha256, p, 6, f, 40) != 0) return 19;
                if (HkdfExtract(hkdf, null, 0, sha256, p, 5, f, 32) != 0) return 20;

                // So does a length that the algorithm cannot give.
                if (HkdfExtract(hkdf, p, 20, sha256, p, 5, f, 31) != 0) return 21;
                if (HkdfExtract(hkdf, p, 20, sha256, p, 5, f, 33) != 0) return 22;
                if (HkdfExtract(hkdf, p, 20, sha256, p, 5, f, 0) != 0) return 23;
                if (HkdfExpand(hkdf, p, 32, sha256, p, 6, f, 0) != 0) return 24;
                if (HkdfDeriveKey(hkdf, p, 32, sha256, p, 5, p, 6, f, 0) != 0) return 25;
                if (HkdfExpand(hkdf, p, 32, sha256, p, 6, f, 255 * 32 + 1) != 0) return 26;
                if (HkdfDeriveKey(hkdf, p, 32, sha256, p, 5, p, 6, f, 255 * 32 + 1) != 0) return 27;
                if (!Untouched(failed)) return 28;

                // The longest info accepted, and one byte more: 101, 102 or 103 by the version.
                byte[] info = new byte[32769];
                fixed (byte* i = info)
                {
                    if (HkdfExpand(hkdf, p, 32, sha256, i, 2048, o, 40) != 1) return 29;
                    int expanded = HkdfExpand(hkdf, p, 32, sha256, i, 2049, f, 40);
                    if (HkdfDeriveKey(hkdf, p, 32, sha256, p, 5, i, 2049, f, 40) != expanded) return 30;
                    if (expanded == 0) return Untouched(failed) ? 101 : 31;
                    if (HkdfExpand(hkdf, p, 32, sha256, i, 32768, o, 40) != 1) return 32;
                    failed = Fresh(40);
                    fixed (byte* g = failed)
                    {
                        expanded = HkdfExpand(hkdf, p, 32, sha256, i, 32769, g, 40);
                        if (expanded == 0) return Untouched(failed) ? 102 : 33;
                        if (HkdfDeriveKey(hkdf, p, 32, sha256, p, 5, i, 32769, g, 40) != 1) return 34;
                        return 103;
                    }
                }
            }
        }
    }
}
"""

    [<TestCaseSource(nameof handRolledCases)>]
    let ``the entry points answer a hand-rolled P/Invoke as real OpenSSL does``
        (version : OpenSslVersion, exitCode : int)
        : unit
        =
        let terminalState =
            withOpenSsl version $"HkdfHandRolled%O{version}.cs" handRolledSource

        terminalState.LatchedExitCode |> shouldEqual exitCode

    /// A `default` span for the key is a null pointer, on which OpenSSL 3 fails, and `HKDF` then asks for
    /// an error that differs between versions. OpenSSL 1.1 has no HKDF for `HKDF` to call.
    [<Test>]
    let ``a key that is a null span fails on OpenSSL 3 and works on 1.1`` () : unit =
        let source =
            """
using System;
using System.Security.Cryptography;

public class Program
{
    public static int Main(string[] args)
    {
        byte[] fromNull = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, default(ReadOnlySpan<byte>), fromNull, new byte[] { 1 }, new byte[] { 2 });
        byte[] fromEmpty = HKDF.DeriveKey(HashAlgorithmName.SHA256, new byte[0], 32, new byte[] { 1 }, new byte[] { 2 });
        return fromNull.AsSpan().SequenceEqual(fromEmpty) ? 0 : 1;
    }
}
"""

        (withOpenSsl OpenSslVersion.V1_1_1w "HkdfNullKey.cs" source).LatchedExitCode
        |> shouldEqual 0

        let exn =
            Assert.Catch (fun () ->
                withOpenSsl OpenSslVersion.V3_5_10 "HkdfNullKey.cs" source
                |> ignore<IlMachineState>
            )

        exn.Message |> shouldContainText "CryptoNative_ErrGetExceptionError"

    /// Address 16 stands for memory that cannot be read: real .NET dies if OpenSSL looks at it, and with each
    /// OpenSSL 3 in `OpenSslVersion` it answered these, but died in the ones that `refused` has.
    [<TestCaseSource(nameof everyVersion)>]
    let ``OpenSSL reads nothing after the first input it cannot use`` (version : OpenSslVersion) : unit =
        let tooLong =
            match version with
            | OpenSslVersion.V1_1_1w
            // This one's answer does not depend on the length.
            | OpenSslVersion.V3_6_5 -> 0
            | OpenSslVersion.V3_0_2 -> 2049
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10 -> 32769

        let source =
            """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpKdfFetch")] static extern IntPtr EvpKdfFetch(byte* algorithm, int* haveFeature);
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfDeriveKey")] static extern int HkdfDeriveKey(IntPtr kdf, byte* ikm, int ikmLength, byte* algorithm, byte* salt, int saltLength, byte* info, int infoLength, byte* destination, int destinationLength);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        int have = 0;
        byte* p = stackalloc byte[64];
        byte* unreadable = (byte*)16;
        fixed (byte* hkdfName = "HKDF\0"u8)
        fixed (byte* sha256 = "SHA256\0"u8)
        {
            IntPtr hkdf = EvpKdfFetch(hkdfName, &have);
            if (HkdfDeriveKey(hkdf, null, 0, sha256, unreadable, 5, p, 5, p, 40) != 0) return 1;
            if (HkdfDeriveKey(hkdf, null, 0, sha256, p, 5, unreadable, 5, p, 40) != 0) return 2;
            if (TOO_LONG > 0 && HkdfDeriveKey(hkdf, p, 5, sha256, p, 5, unreadable, TOO_LONG, p, 40) != 0) return 3;
        }
        return 0;
    }
}
"""

        source.Replace ("TOO_LONG", string<int> tooLong)
        |> withOpenSsl version $"HkdfOrder%O{version}.cs"
        |> fun terminalState -> terminalState.LatchedExitCode
        |> shouldEqual 0

    /// Calls CoreLib does not make, and whose answer PawPrint does not know.
    let private refused : TestCaseData list =
        [
            "another algorithm's name", "EvpKdfFetch(shake, &have);", [ "CryptoNative_EvpKdfFetch" ; "SHAKE128" ]
            "a digest by another name",
            "HkdfExtract(hkdf, md, 3, shake, md, 3, md, 32);",
            [ "CryptoNative_HkdfExtract" ; "SHAKE128" ]
            "another algorithm's EVP_KDF",
            "HkdfExtract(EvpKdfFetch(kbkdfName, &have), md, 3, sha256, md, 3, md, 32);",
            [ "CryptoNative_HkdfExtract" ; "KBKDF" ]
            "an EVP_KDF that has been given up",
            "EvpKdfFree(hkdf); HkdfExtract(hkdf, md, 3, sha256, md, 3, md, 32);",
            [ "CryptoNative_HkdfExtract" ; "no reference" ]
            "an EVP_KDF given up more often than it was fetched",
            "EvpKdfFree(EvpKdfFetch(hkdfName, &have)); EvpKdfFree(hkdf); EvpKdfFree(hkdf);",
            [ "CryptoNative_EvpKdfFree" ; "no reference" ]
            "a null EVP_KDF",
            "HkdfExtract(IntPtr.Zero, md, 3, sha256, md, 3, md, 32);",
            [ "CryptoNative_HkdfExtract" ; "null" ]
            "a negative key length",
            "HkdfExtract(hkdf, md, -1, sha256, md, 3, md, 32);",
            [ "CryptoNative_HkdfExtract" ; "ikmLength" ]
            // OpenSSL reads all of its input before it finds that it cannot give 31 bytes.
            "a key that cannot be read, for an output that cannot be given",
            "HkdfExtract(hkdf, (byte*)16, 5, sha256, md, 3, md, 31);",
            [ "CryptoNative_HkdfExtract" ; "ikm" ]
            "a salt that cannot be read, for an output that cannot be given",
            "HkdfExtract(hkdf, md, 3, sha256, (byte*)16, 5, md, 31);",
            [ "CryptoNative_HkdfExtract" ; "salt" ]
            "a null key with a length",
            "HkdfExtract(hkdf, null, 3, sha256, md, 3, md, 32);",
            [ "CryptoNative_HkdfExtract" ; "ikm" ]
            "a negative output length",
            "HkdfExtract(hkdf, md, 3, sha256, md, 3, md, -1);",
            [ "CryptoNative_HkdfExtract" ; "destinationLength" ]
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
    [DllImport(Lib, EntryPoint = "CryptoNative_HkdfExtract")] static extern int HkdfExtract(IntPtr kdf, byte* ikm, int ikmLength, byte* algorithm, byte* salt, int saltLength, byte* destination, int destinationLength);

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        int have = 0;
        byte* md = stackalloc byte[64];
        fixed (byte* hkdfName = "HKDF\0"u8)
        fixed (byte* kbkdfName = "KBKDF\0"u8)
        fixed (byte* sha256 = "SHA256\0"u8)
        fixed (byte* shake = "SHAKE128\0"u8)
        {
            IntPtr hkdf = EvpKdfFetch(hkdfName, &have);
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
                |> withOpenSsl OpenSslVersion.V3_5_10 "HkdfRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
