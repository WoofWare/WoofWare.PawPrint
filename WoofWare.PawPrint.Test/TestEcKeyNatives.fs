namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Elliptic curve keys through `ECDsa` and `ECDiffieHellman`, and through the OpenSSL shim's entry points under
/// them. Every expected answer was measured over that OpenSSL, on real .NET 10 for .NET 10 and on real .NET 11.0.0 for
/// .NET 11, which differ.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcKeyNatives =

    let private everyVersion : OpenSslVersion list =
        [
            OpenSslVersion.V1_1_1w
            OpenSslVersion.V3_0_2
            OpenSslVersion.V3_0_22
            OpenSslVersion.V3_5_10
            OpenSslVersion.V3_6_5
        ]

    /// Skips a test that calls natives which only `runtime`'s shim has, on any other.
    let private onlyOn (runtime : EmulatedRuntime) : unit =
        if FrameworkUnderTest.runtime () <> runtime then
            Assert.Ignore $"The entry points that this test calls are those of %O{runtime}'s shim."

    /// Whether the shim checks that a private number is that of the public point, and is in range. .NET 11.0.0's
    /// does not over OpenSSL 3, where a later .NET 11's does, and PawPrint refuses what they disagree on.
    let private checksPrivateNumbers (version : OpenSslVersion) : bool =
        match FrameworkUnderTest.runtime (), version with
        | EmulatedRuntime.Net10, _
        | EmulatedRuntime.Net11, OpenSslVersion.V1_1_1w -> true
        | EmulatedRuntime.Net11, OpenSslVersion.V3_0_2
        | EmulatedRuntime.Net11, OpenSslVersion.V3_0_22
        | EmulatedRuntime.Net11, OpenSslVersion.V3_5_10
        | EmulatedRuntime.Net11, OpenSslVersion.V3_6_5 -> false

    let private run (version : OpenSslVersion) (name : string) (source : string) : IlMachineState =
        LinuxCoreLibFlavour.runOnLinuxFrameworkWith
            (fun kernel ->
                { kernel with
                    OpenSslVersion = version
                }
            )
            name
            (FrameworkUnderTest.requireLinuxFrameworkDirectory ())
            source

    /// `CHECKS` is whether to import private numbers that are not those of the public point.
    let private source =
        """
using System;
using System.Security.Cryptography;

public class Program
{
    static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    static void Show(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine(name + ": none");
        }
        catch (CryptographicException e)
        {
            Console.WriteLine(name + ": " + e.HResult.ToString("X8") + " " + e.Message);
        }
    }

    static byte[] Changed(byte[] bytes)
    {
        byte[] changed = (byte[])bytes.Clone();
        changed[changed.Length - 1] ^= 1;
        return changed;
    }

    // The sum of two big-endian numbers, in one byte more than the longer.
    static byte[] Sum(byte[] a, byte[] b)
    {
        byte[] sum = new byte[a.Length + 1];
        int carry = 0;
        for (int i = 1; i <= sum.Length; i++)
        {
            if (i <= a.Length) carry += a[^i];
            if (i <= b.Length) carry += b[^i];
            sum[^i] = (byte)carry;
            carry >>= 8;
        }
        return sum;
    }

    static void Import(ECCurve curve, byte[] x, byte[] y, byte[] d)
    {
        using ECDsa ec = ECDsa.Create();
        ec.ImportParameters(new ECParameters { Curve = curve, Q = new ECPoint { X = x, Y = y }, D = d });
    }

    static int Check(ECCurve curve, string oid, int bits, string prime)
    {
        int bytes = (bits + 7) / 8;
        using ECDsa first = ECDsa.Create(curve);
        ECParameters whole = first.ExportParameters(true);
        using ECDsa second = ECDsa.Create(curve);
        // Nothing else has drawn random bytes in between.
        if (Same(whole.D, second.ExportParameters(true).D)) return 1;
        if (first.KeySize != bits || whole.Curve.Oid.Value != oid) return 2;
        if (whole.D.Length != bytes || whole.Q.X.Length != bytes || whole.Q.Y.Length != bytes) return 3;

        // Every way in and out.
        byte[] pkcs8 = first.ExportPkcs8PrivateKey();
        using ECDiffieHellman third = ECDiffieHellman.Create();
        third.ImportPkcs8PrivateKey(pkcs8, out int read);
        if (read != pkcs8.Length || third.KeySize != bits || !Same(third.ExportParameters(true).D, whole.D)) return 4;
        byte[] spki = third.ExportSubjectPublicKeyInfo();
        using ECDsa pub = ECDsa.Create();
        pub.ImportSubjectPublicKeyInfo(spki, out read);
        ECParameters half = pub.ExportParameters(false);
        if (read != spki.Length || !Same(half.Q.X, whole.Q.X) || !Same(half.Q.Y, whole.Q.Y) || half.D != null) return 5;
        // The public point follows from the private number.
        second.ImportParameters(new ECParameters { Curve = curve, D = whole.D });
        if (!Same(second.ExportParameters(false).Q.Y, whole.Q.Y)) return 6;

        // A second handle outlives the first.
        SafeEvpPKeyHandle handle;
        using (ECDsaOpenSsl open = new ECDsaOpenSsl()) { open.ImportParameters(whole); handle = open.DuplicateKeyHandle(); }
        using (ECDsaOpenSsl open = new ECDsaOpenSsl(handle))
        {
            handle.Dispose();
            if (open.KeySize != bits || !Same(open.ExportParameters(true).D, whole.D)) return 7;
        }

        string name = bits.ToString();
        byte[] ones = new byte[bytes];
        Array.Fill(ones, (byte)255);
        byte[] zeros = new byte[bytes];
        Show(name + " private half of a public key", () => pub.ExportParameters(true));
        Show(name + " off the curve", () => Import(curve, whole.Q.X, Changed(whole.Q.Y), null));
        Show(name + " off the curve, and d too large", () => Import(curve, whole.Q.X, Changed(whole.Q.Y), ones));
        byte[] longX = Sum(whole.Q.X, Convert.FromHexString(prime));
        byte[] longY = Sum(whole.Q.Y, new byte[0]);
        Show(name + " unreduced", () =>
        {
            using ECDsa ec = ECDsa.Create();
            ec.ImportParameters(new ECParameters { Curve = curve, Q = new ECPoint { X = longX, Y = longY } });
            if (!Same(ec.ExportParameters(false).Q.X, whole.Q.X)) Console.WriteLine("not reduced");
        });
        if (!CHECKS) return 0;
        Show(name + " another d", () => Import(curve, whole.Q.X, whole.Q.Y, Changed(whole.D)));
        Show(name + " d of 0", () => Import(curve, whole.Q.X, whole.Q.Y, zeros));
        Show(name + " d too large", () => Import(curve, whole.Q.X, whole.Q.Y, ones));
        Show(name + " d of 0 alone", () => Import(curve, null, null, zeros));
        Show(name + " d too large alone", () => Import(curve, null, null, ones));
        // No bytes are no private number, which leaves a key that is nothing but a curve.
        using ECDsa empty = ECDsa.Create();
        empty.ImportParameters(new ECParameters { Curve = curve, D = new byte[0] });
        if (empty.KeySize != bits) return 8;
        Show(name + " public half of an empty key", () => empty.ExportParameters(false));
        Show(name + " private half of an empty key", () => empty.ExportParameters(true));
        return 0;
    }

    public static int Main(string[] args)
    {
        int result = Check(ECCurve.NamedCurves.nistP256, "1.2.840.10045.3.1.7", 256, "FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
        if (result != 0) return result;
        result = Check(ECCurve.NamedCurves.nistP384, "1.3.132.0.34", 384, "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEFFFFFFFF0000000000000000FFFFFFFF");
        if (result != 0) return 10 + result;
        result = Check(ECCurve.NamedCurves.nistP521, "1.3.132.0.35", 521, "01FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF");
        return result == 0 ? 0 : 20 + result;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``keys go in and out, and a bad one throws what real .NET throws`` (version : OpenSslVersion) : unit =
        let checks = checksPrivateNumbers version

        let terminalState =
            source.Replace ("CHECKS", (if checks then "true" else "false"))
            |> run version $"EcKey%O{version}.cs"

        terminalState.LatchedExitCode |> shouldEqual 0

        let offCurve, notReduced, tooLarge, notOfPoint, infinity =
            match version with
            | OpenSslVersion.V1_1_1w ->
                ("1012606B", "EC_POINT_set_affine_coordinates:point is not on curve"),
                ("100E5092", "EC_KEY_set_public_key_affine_coordinates:coordinates out of range"),
                ("10102082", "ec_key_simple_check_key:wrong order"),
                ("1010207B", "ec_key_simple_check_key:invalid private key"),
                ("1010206A", "ec_key_simple_check_key:point at infinity")
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 ->
                ("0800006B", ":point is not on curve"),
                ("08000092", ":coordinates out of range"),
                ("0800007B", ":invalid private key"),
                ("0800007B", ":invalid private key"),
                ("0800006A", ":point at infinity")

        let error (bits : int) (name : string) (code : string, text : string) : string =
            $"%d{bits} %s{name}: %s{code} error:%s{code}:elliptic curve routines:%s{text}"

        let expected =
            [
                for bits in [ 256 ; 384 ; 521 ] do
                    $"%d{bits} private half of a public key: 80131501 Object contains only the public half of a key pair. A private key must also be provided."
                    error bits "off the curve" offCurve
                    error bits "off the curve, and d too large" offCurve

                    if checks then
                        error bits "unreduced" notReduced
                        error bits "another d" notOfPoint
                        error bits "d of 0" notOfPoint
                        error bits "d too large" tooLarge
                        error bits "d of 0 alone" infinity
                        error bits "d too large alone" tooLarge
                        // `CryptographicException`'s own message, because OpenSSL reports no error.
                        $"%d{bits} public half of an empty key: 80131501 Error occurred during a cryptographic operation."
                        $"%d{bits} private half of an empty key: 80131501 Error occurred during a cryptographic operation."
                    else
                        $"%d{bits} unreduced: none"
            ]

        (OutputLogEntry.bytesFor FileDescriptorRole.StandardOutput terminalState.Kernel.OutputLog
         |> Seq.toArray
         |> Encoding.UTF8.GetString)
            .TrimEnd('\n')
            .Split
            '\n'
        |> List.ofArray
        |> shouldEqual expected

        // Every key has been disposed.
        terminalState.EcKeys |> OpenSslObjectTable.count |> shouldEqual 0
        terminalState.BigNums |> OpenSslObjectTable.count |> shouldEqual 0

    /// `BODY` runs with `p` 100 bytes, and in `BODY` `G` makes the key of the private number 1 on P-256, whose
    /// public point is the generator.
    let private handRolled (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrGetExceptionError")] static extern ulong GetError(int* isAllocFailure);
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrClearError")] static extern void ClearError();
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrClearError")] static extern ulong ClearErrorWithAnswer();
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyCreateByOid")] static extern IntPtr CreateByOid(byte* oid);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyCreateByKeyParameters")] static extern int Create(IntPtr* key, byte* oid, byte* qx, int qxLength, byte* qy, int qyLength, byte* d, int dLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyDestroy")] static extern void Destroy(IntPtr key);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyUpRef")] static extern int UpRef(IntPtr key);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyGenerateKey")] static extern int Generate(IntPtr key);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyGetSize")] static extern int GetSize(IntPtr key, int* size);
    [DllImport(Lib, EntryPoint = "CryptoNative_EcKeyGetCurveName2")] static extern int GetName(IntPtr key, int* nid);
    [DllImport(Lib, EntryPoint = "CryptoNative_GetECKeyParameters")] static extern int GetParameters(IntPtr key, int includePrivate, IntPtr* x, int* xLength, IntPtr* y, int* yLength, IntPtr* d, int* dLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_BigNumDestroy")] static extern void DestroyNumber(IntPtr number);
    [DllImport(Lib, EntryPoint = "CryptoNative_BigNumToBinary")] static extern int ToBinary(IntPtr number, byte* to);
    [DllImport(Lib, EntryPoint = "CryptoNative_GetBigNumBytes")] static extern int NumberBytes(IntPtr number);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyCreate")] static extern IntPtr CreatePkey();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeySetEcKey")] static extern int SetEcKey(IntPtr pkey, IntPtr key);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyGetEcKey")] static extern IntPtr GetEcKey(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyDestroy")] static extern void DestroyPkey(IntPtr pkey, IntPtr extraHandle);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyBits")] static extern int Bits(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyType")] static extern int Type(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_GetSubjectPublicKeyInfoSize")] static extern int PublicSize(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaGenerateKey")] static extern IntPtr GenerateRsa(int bits);
    [DllImport(Lib, EntryPoint = "CryptoNative_ObjNid2Obj")] static extern IntPtr ToObject(int nid);
    [DllImport(Lib, EntryPoint = "CryptoNative_ObjObj2Txt")] static extern int ToText(byte* buf, int length, IntPtr obj);

    // Leaves the error of a point that is not on the curve.
    static void Off()
    {
        byte one = 1;
        IntPtr key;
        fixed (byte* p256 = "prime256v1\0"u8) Create(&key, p256, &one, 1, &one, 1, null, 0);
    }

    static IntPtr G()
    {
        byte one = 1;
        IntPtr key;
        fixed (byte* oid = "1.2.840.10045.3.1.7\0"u8)
            return Create(&key, oid, null, 0, null, 0, &one, 1) == 1 ? key : IntPtr.Zero;
    }

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte* p = stackalloc byte[100];
        for (int i = 0; i < 100; i++) p[i] = 0xAA;
        IntPtr key, x, y, d;
        int size = -1, xLength = -1, yLength = -1, dLength = -1;
        fixed (byte* p256 = "prime256v1\0"u8)
        fixed (byte* p384 = "secp384r1\0"u8)
        fixed (byte* p521 = "1.3.132.0.35\0"u8)
        fixed (byte* junk = "junk\0"u8)
        {
            BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    [<TestCaseSource(nameof everyVersion)>]
    let ``the entry points of .NET 10 answer a hand-rolled P/Invoke as real OpenSSL does``
        (version : OpenSslVersion)
        : unit
        =
        onlyOn EmulatedRuntime.Net10

        let notReduced, offCurve =
            match version with
            | OpenSslVersion.V1_1_1w -> "0x100E5092", "0x1012606B"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "0x08000092", "0x0800006B"

        let body =
            """
            // A key of a curve, with no numbers.
            key = CreateByOid(p521);
            if (GetSize(key, &size) != 1 || size != 521 || GetName(key, &size) != 1 || size != 716) return 1;
            x = y = d = (IntPtr)7;
            if (GetParameters(key, 0, &x, &xLength, &y, &yLength, &d, &dLength) != 0 || GetError(null) != 0) return 2;
            if (x != IntPtr.Zero || y != IntPtr.Zero || d != IntPtr.Zero || xLength != 0 || yLength != 0 || dLength != 0) return 3;
            if (Generate(key) != 1 || GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1) return 4;
            if (xLength > 66 || yLength > 66 || dLength > 66 || dLength != NumberBytes(d)) return 5;
            DestroyNumber(x);
            DestroyNumber(y);
            Destroy(key);
            key = CreateByOid(p384);
            if (GetSize(key, &size) != 1 || size != 384 || GetName(key, &size) != 1 || size != 715) return 6;
            Destroy(key);
            size = 9;
            if (GetSize(IntPtr.Zero, &size) != 0 || size != 0) return 7;
            size = 9;
            if (GetName(IntPtr.Zero, &size) != 0 || size != 0) return 8;
            if (GetSize(key, null) != 0 || GetName(key, null) != 0) return 29;

            // Without both coordinates, or neither and a private number, the key has no numbers, and those there
            // are are not read: address 16 cannot be read.
            byte* unreadable = (byte*)16;
            for (int i = 0; i < 6; i++)
            {
                int made = i switch
                {
                    0 => Create(&key, p256, null, 0, null, 0, null, 0),
                    1 => Create(&key, p256, null, 0, null, 0, unreadable, 0),
                    2 => Create(&key, p256, unreadable, 32, null, 0, unreadable, 32),
                    3 => Create(&key, p256, null, 0, unreadable, 32, unreadable, 32),
                    4 => Create(&key, p256, null, 5, null, 0, unreadable, 32),
                    _ => Create(&key, p256, null, 0, null, 0, null, 32),
                };
                if (made != 1 || GetParameters(key, 0, &x, &xLength, &y, &yLength, &d, &dLength) != 0) return 30;
                Destroy(key);
            }
            key = (IntPtr)7;
            if (Create(null, p256, p, 32, p, 32, null, 0) != 0 || Create(&key, null, p, 32, p, 32, null, 0) != 0 || key != (IntPtr)7) return 31;

            // The private number is as short as it can be, and the key's own.
            key = G();
            if (GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1) return 9;
            if (xLength != 32 || yLength != 32 || dLength != 1 || NumberBytes(d) != 1) return 10;
            if (ToBinary(d, p) != 1 || p[0] != 1 || p[1] != 0xAA) return 11;
            if (ToBinary(x, p + 1) != 32 || p[1] != 0x6B || p[32] != 0x96 || p[33] != 0xAA) return 12;
            if (ToBinary(y, p + 33) != 32 || p[33] != 0x4F || p[64] != 0xF5) return 13;
            if (ToBinary(IntPtr.Zero, p) != 0 || ToBinary(x, null) != 0 || NumberBytes(IntPtr.Zero) != 0) return 14;
            DestroyNumber(x);
            DestroyNumber(y);
            DestroyNumber(IntPtr.Zero);
            // With nowhere to write, the C does not look at the number, which here has been freed.
            if (ToBinary(x, null) != 0) return 40;

            // Zeros before a coordinate, and none for 0. No bytes are 0 for a coordinate, and no private number.
            IntPtr other = (IntPtr)7;
            p[0] = 0;
            if (Create(&other, p256, p, 33, p + 33, 32, p, 0) != 1) return 15;
            if (GetParameters(other, 1, &x, &xLength, &y, &yLength, &d, &dLength) != -1 || x != IntPtr.Zero || dLength != 0) return 16;
            if (GetError(null) != 0) return 17;
            Destroy(other);
            other = (IntPtr)7;
            if (Create(&other, p256, p, 0, p + 33, 32, null, 0) != 0 || other != IntPtr.Zero || GetError(null) != OFFCURVE) return 18;

            // The generator's X with the curve's prime added to it, and the generator on another curve.
            byte[] sum = Convert.FromHexString("016B17D1F1E12C4248F8BCE6E563A440F277037D822DEB33A0F4A13945D898C295");
            fixed (byte* s = sum)
            {
                if (Create(&other, p256, s, 33, p + 33, 32, null, 0) != 0 || GetError(null) != NOTREDUCED) return 19;
                if (Create(&other, p384, p + 1, 32, p + 33, 32, null, 0) != 0) return 20;
                ClearError();
                if (GetError(null) != 0) return 21;
            }

            // The key is cleared before anything is read, and a bad point is enough without the private number.
            IntPtr both = (IntPtr)1;
            if (Create(&both, p256, null, 0, null, 0, (byte*)&both, 1) != 0 || both != IntPtr.Zero) return 32;
            p[0] = 0;
            if (Create(&other, p256, p, 1, p, 1, unreadable, 32) != 0 || GetError(null) != OFFCURVE) return 33;
            Create(&other, p256, p, 1, p, 1, null, 0);
            if (GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1 || GetError(null) != 0) return 39;
            DestroyNumber(x);
            DestroyNumber(y);

            // There need be nowhere to put a private number that is not given out.
            if (GetParameters(key, 0, &x, &xLength, &y, &yLength, null, null) != 1 || xLength != 32) return 34;
            DestroyNumber(x);
            DestroyNumber(y);
            dLength = 9;
            if (GetParameters(key, 0, &x, &xLength, &y, &yLength, null, &dLength) != 1 || dLength != 0) return 35;
            DestroyNumber(x);
            DestroyNumber(y);
            if (Create(&other, p256, p + 1, 32, p + 33, 32, null, 0) != 1) return 36;
            if (GetParameters(other, 1, &x, &xLength, &y, &yLength, null, null) != -1 || x != IntPtr.Zero) return 37;
            Destroy(other);
            other = CreateByOid(p256);
            if (GetParameters(other, 1, &x, &xLength, &y, &yLength, null, null) != 0 || x != IntPtr.Zero) return 38;
            Destroy(other);

            // These leave the error queue as it was.
            if (GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1) return 41;
            other = CreateByOid(p256);
            Off();
            UpRef(key);
            Destroy(key);
            Destroy(other);
            Destroy(IntPtr.Zero);
            GetSize(key, &size);
            GetSize(IntPtr.Zero, &size);
            GetSize(key, null);
            GetName(key, &size);
            GetName(IntPtr.Zero, &size);
            GetName(key, null);
            NumberBytes(d);
            NumberBytes(IntPtr.Zero);
            ToBinary(IntPtr.Zero, p);
            ToBinary(x, null);
            DestroyNumber(x);
            DestroyNumber(IntPtr.Zero);
            Create(null, p256, null, 0, null, 0, null, 0);
            Create(&other, null, null, 0, null, 0, null, 0);
            if (GetError(null) != OFFCURVE) return 42;

            // These empty it.
            Off();
            if (ToBinary(y, p + 33) != 32 || GetError(null) != 0) return 43;
            DestroyNumber(y);
            Off();
            other = CreateByOid(p256);
            if (GetError(null) != 0) return 44;
            Off();
            if (Generate(other) != 1 || GetError(null) != 0) return 45;
            Destroy(other);
            Off();
            if (Create(&other, p256, p + 1, 32, p + 33, 32, null, 0) != 1 || GetError(null) != 0) return 46;
            Off();
            IntPtr holder = CreatePkey();
            if (GetError(null) != 0) return 47;
            Off();
            if (SetEcKey(holder, other) != 1 || GetError(null) != 0) return 48;
            Off();
            if (GetEcKey(holder) != other || GetError(null) != 0) return 49;
            DestroyPkey(holder, IntPtr.Zero);
            Destroy(other);
            Destroy(other);
            Off();
            IntPtr named = ToObject(415);
            if (GetError(null) != 0) return 50;
            Off();
            if (ToText(p + 70, 20, named) != 19 || GetError(null) != 0) return 51;
            Off();
            ClearErrorWithAnswer();
            if (GetError(null) != 0) return 52;

            // The EVP_PKEY has a reference to the key, not a copy.
            IntPtr pkey = CreatePkey();
            if (SetEcKey(pkey, key) != 1 || Bits(pkey) != 256 || Type(pkey) != 408) return 22;
            if (UpRef(key) != 1) return 23;
            Destroy(key);
            Destroy(key);
            if (GetEcKey(pkey) != key || Generate(key) != 1) return 24;
            Destroy(key);
            if (GetEcKey(pkey) != key || GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1 || dLength < 2) return 25;
            DestroyNumber(x);
            DestroyNumber(y);
            Destroy(key);
            DestroyPkey(pkey, IntPtr.Zero);
            Destroy(IntPtr.Zero);

            IntPtr obj = ToObject(715);
            if (obj != ToObject(715) || obj == ToObject(716)) return 26;
            for (int i = 0; i < 100; i++) p[i] = 0xAA;
            if (ToText(p, 13, obj) != 12 || p[0] != '1' || p[11] != '4' || p[12] != 0 || p[13] != 0xAA) return 27;
            if (ToText(p, 5, ToObject(415)) != 19 || p[3] != '.' || p[4] != 0 || p[5] != '3') return 28;
"""
                .Replace("OFFCURVE", offCurve)
                .Replace ("NOTREDUCED", notReduced)

        let terminalState = run version $"EcKeyHandRolled%O{version}.cs" (handRolled body)

        terminalState.LatchedExitCode |> shouldEqual 0
        terminalState.EcKeys |> OpenSslObjectTable.count |> shouldEqual 0
        terminalState.BigNums |> OpenSslObjectTable.count |> shouldEqual 0
        terminalState.EvpPkeys |> OpenSslObjectTable.count |> shouldEqual 0

    let private refusedOnNet10 : TestCaseData list =
        [
            "another curve", "CreateByOid(junk);", [ "CryptoNative_EcKeyCreateByOid" ; "junk" ]
            "another curve for an import",
            "Create(&key, junk, p, 32, p, 32, null, 0);",
            [ "CryptoNative_EcKeyCreateByKeyParameters" ; "junk" ]
            "a negative length", "Create(&key, p256, p, -1, p, 32, null, 0);", [ "qxLength is -1" ]
            "a key that has been freed", "key = G(); Destroy(key); GetSize(key, &size);", [ "EC_KEY #1" ; "not live" ]
            "a private number whose key has been freed",
            "key = G(); GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength); Destroy(key); NumberBytes(d);",
            [ "CryptoNative_GetBigNumBytes" ; "EC_KEY #1" ; "not live" ]
            "freeing the private number",
            "key = G(); GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength); DestroyNumber(d);",
            [ "CryptoNative_BigNumDestroy" ; "not a BIGNUM for the guest to free" ]
            "a number freed twice",
            "key = G(); GetParameters(key, 0, &x, &xLength, &y, &yLength, &d, &dLength); DestroyNumber(x); DestroyNumber(x);",
            [ "CryptoNative_BigNumDestroy" ; "BIGNUM #1" ; "not live" ]
            "the answer of a function that has none",
            "ulong answer = ClearErrorWithAnswer(); if (answer == 0) return 1;",
            [ "CryptoNative_ErrClearError" ; "returns nothing" ]
            "that answer through reflection on CoreLib's own declaration",
            """object answer = typeof(System.Security.Cryptography.RSA).Assembly.GetType("Interop+Crypto").GetMethod("ErrClearError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Invoke(null, null); if ((ulong)answer == 0) return 1;""",
            [ "CryptoNative_ErrClearError" ; "returns nothing" ]
            "a null key", "Generate(IntPtr.Zero);", [ "CryptoNative_EcKeyGenerateKey" ; "null" ]
            "an empty EVP_PKEY", "Bits(CreatePkey());", [ "CryptoNative_EvpPKeyBits" ; "not been given a key" ]
            "a second key for an EVP_PKEY",
            "IntPtr pkey = CreatePkey(); key = G(); SetEcKey(pkey, key); SetEcKey(pkey, key);",
            [ "CryptoNative_EvpPkeySetEcKey" ; "has a key already" ]
            "an RSA key's EC_KEY", "GetEcKey(GenerateRsa(512));", [ "CryptoNative_EvpPkeyGetEcKey" ; "RSA key" ]
            "a curve's key where only an RSA one is modelled",
            "IntPtr pkey = CreatePkey(); SetEcKey(pkey, G()); PublicSize(pkey);",
            [ "CryptoNative_GetSubjectPublicKeyInfoSize" ; "elliptic curve key" ]
            "another object", "ToObject(714);", [ "CryptoNative_ObjNid2Obj" ; "714" ]
            "a text with no room", "ToText(p, 0, ToObject(415));", [ "CryptoNative_ObjObj2Txt" ; "buf_len is 0" ]
        ]
        |> List.map (fun (name, call, expected) -> TestCaseData(call, expected).SetArgDisplayNames name)

    [<TestCaseSource(nameof refusedOnNet10)>]
    let ``what is not modelled on .NET 10 is refused by name`` (call : string, expected : string list) : unit =
        onlyOn EmulatedRuntime.Net10
        // Asked for here first because inside `Assert.Catch` the skip it gives, where there is no such
        // framework, would be caught as if the call had been refused.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                handRolled call
                |> run OpenSslVersion.V3_5_10 "EcKeyRefused.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected

    /// `BODY` runs with `p` 200 bytes, and in it `Off` leaves an error in the queue.
    let private handRolledOnNet11 (body : string) : string =
        """
using System;
using System.Runtime.InteropServices;

public unsafe class Program
{
    const string Lib = "libSystem.Security.Cryptography.Native.OpenSsl";

    [DllImport(Lib, EntryPoint = "CryptoNative_EnsureOpenSslInitialized")] static extern int EnsureOpenSslInitialized();
    [DllImport(Lib, EntryPoint = "CryptoNative_ErrGetExceptionError")] static extern ulong GetError(int* isAllocFailure);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyCreateByEcParameters")] static extern int Create(IntPtr* pkey, byte* oid, byte* qx, int qxLength, byte* qy, int qyLength, byte* d, int dLength, int* keySize);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyGenerateByEcCurveOid")] static extern int Generate(IntPtr* pkey, byte* oid, int* keySize);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyGetEcKeySize")] static extern int GetSize(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyGetEcGroupNid")] static extern int GetName(IntPtr pkey, int* nid);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyEcHasExplicitEncoding")] static extern int IsExplicit(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyGetEcKeyParameters")] static extern int GetParameters(IntPtr pkey, int includePrivate, IntPtr* x, int* xLength, IntPtr* y, int* yLength, IntPtr* d, int* dLength);
    [DllImport(Lib, EntryPoint = "CryptoNative_BigNumDestroy")] static extern void DestroyNumber(IntPtr number);
    [DllImport(Lib, EntryPoint = "CryptoNative_BigNumToBinary")] static extern int ToBinary(IntPtr number, byte* to);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyCreate")] static extern IntPtr CreatePkey();
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPkeyDestroy")] static extern void Destroy(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_UpRefEvpPkey")] static extern int UpRef(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyBits")] static extern int Bits(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_EvpPKeyType")] static extern int Type(IntPtr pkey);
    [DllImport(Lib, EntryPoint = "CryptoNative_RsaGenerateKey")] static extern IntPtr GenerateRsa(int bits);

    static void Off()
    {
        byte one = 1;
        IntPtr pkey;
        fixed (byte* p256 = "prime256v1\0"u8) Create(&pkey, p256, &one, 1, &one, 1, null, 0, null);
    }

    public static int Main(string[] args)
    {
        if (EnsureOpenSslInitialized() != 0) return 250;
        byte* p = stackalloc byte[200];
        for (int i = 0; i < 200; i++) p[i] = 0xAA;
        // Reading here would end the process.
        byte* unreadable = (byte*)16;
        byte one = 1;
        byte zero = 0;
        IntPtr key = IntPtr.Zero, x, y, d;
        int size = -1, xLength = -1, yLength = -1, dLength = -1;
        fixed (byte* p256 = "1.2.840.10045.3.1.7\0"u8)
        fixed (byte* p384 = "secp384r1\0"u8)
        fixed (byte* p521 = "1.3.132.0.35\0"u8)
        fixed (byte* junk = "junk\0"u8)
        {
            BODY
        }
        return 0;
    }
}
"""
            .Replace ("BODY", body)

    [<TestCaseSource(nameof everyVersion)>]
    let ``the entry points of .NET 11 answer a hand-rolled P/Invoke as real OpenSSL does``
        (version : OpenSslVersion)
        : unit
        =
        onlyOn EmulatedRuntime.Net11

        let offCurve, ofLegacy =
            match version with
            | OpenSslVersion.V1_1_1w -> "0x1012606B", "true"
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 -> "0x0800006B", "false"

        let body =
            """
            Off();
            if (Generate(&key, p521, &size) != 1 || size != 521 || GetError(null) != 0) return 1;
            if (GetSize(key) != 521 || GetName(key, &size) != 1 || size != 716 || IsExplicit(key) != 0) return 2;
            if (Bits(key) != 521 || Type(key) != 408) return 3;
            // The numbers that it gives out are the guest's, and outlive the key.
            Off();
            if (GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1 || GetError(null) != 0) return 4;
            if (UpRef(key) != 1) return 5;
            Destroy(key);
            if (GetSize(key) != 521) return 6;
            Destroy(key);
            if (ToBinary(d, p) != dLength || xLength > 66 || yLength > 66 || dLength > 66) return 7;
            DestroyNumber(x);
            DestroyNumber(y);
            DestroyNumber(d);
            if (Generate(&key, p384, null) != 1 || GetSize(key) != 384 || GetName(key, &size) != 1 || size != 715) return 8;
            Destroy(key);

            // What the C screens. None of these touches the error that is there already.
            key = (IntPtr)7;
            size = 9;
            Off();
            if (Generate(null, p256, &size) != 0 || Generate(&key, null, &size) != 0) return 9;
            if (Create(null, p256, null, 0, null, 0, &one, 1, &size) != 0 || Create(&key, null, null, 0, null, 0, &one, 1, &size) != 0) return 10;
            if (key != (IntPtr)7 || size != 9 || GetError(null) != OFFCURVE) return 11;
            Off();
            if (GetSize(IntPtr.Zero) != 0 || GetName(IntPtr.Zero, null) != 0 || IsExplicit(IntPtr.Zero) != -1) return 12;
            if (GetName(IntPtr.Zero, &size) != 0 || size != 0) return 13;
            size = 9;
            IntPtr empty = CreatePkey();
            Off();
            if (GetSize(empty) != 0 || GetName(empty, &size) != 0 || size != 0 || IsExplicit(empty) != -1) return 14;
            if (GetError(null) != OFFCURVE) return 15;
            Destroy(empty);
            IntPtr rsa = GenerateRsa(512);
            size = 9;
            Off();
            if (GetSize(rsa) != 0 || GetName(rsa, &size) != 0 || size != 0 || IsExplicit(rsa) != -1) return 16;
            if (GetError(null) != OFFCURVE) return 17;
            Destroy(rsa);

            // The private number 1, whose public point is the generator.
            Off();
            if (Create(&key, p256, null, 0, null, 0, &one, 1, null) != 1 || GetError(null) != 0) return 18;
            Off();
            if (GetSize(key) != 256 || IsExplicit(key) != 0 || GetName(key, &size) != 1 || GetName(key, null) != 0) return 19;
            if (GetError(null) != OFFCURVE) return 34;
            if (GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != 1 || xLength != 32 || yLength != 32 || dLength != 1) return 20;
            if (ToBinary(x, p + 1) != 32 || p[1] != 0x6B || ToBinary(y, p + 33) != 32 || p[64] != 0xF5 || ToBinary(d, p + 65) != 1 || p[65] != 1) return 21;
            DestroyNumber(x);
            DestroyNumber(y);
            DestroyNumber(d);
            if (GetParameters(key, 0, &x, &xLength, &y, &yLength, &d, &dLength) != 1 || d != IntPtr.Zero || dLength != 0) return 22;
            DestroyNumber(x);
            DestroyNumber(y);
            Destroy(key);

            // The public half alone, with zeros before a coordinate, and no bytes for the private number.
            p[0] = 0;
            if (Create(&key, p256, p, 33, p + 33, 32, unreadable, 0, &size) != 1 || size != 256) return 23;
            x = y = d = (IntPtr)7;
            Off();
            if (GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength) != -1 || GetError(null) != 0) return 24;
            if (x != IntPtr.Zero || y != IntPtr.Zero || d != IntPtr.Zero || xLength != 0 || yLength != 0 || dLength != 0) return 25;
            Destroy(key);
            key = (IntPtr)7;
            size = 9;
            if (Create(&key, p256, &zero, 1, p + 33, 32, &one, 1, &size) != 0 || key != IntPtr.Zero || size != 0 || GetError(null) != OFFCURVE) return 26;

            // One coordinate is as good as none, but over OpenSSL 1.1.1 the private number then goes unread too.
            for (int i = 0; i < 4; i++)
            {
                int made = i switch
                {
                    0 => Create(&key, p256, unreadable, 32, null, 0, &one, 1, &size),
                    1 => Create(&key, p256, null, 0, unreadable, 32, &one, 1, &size),
                    2 => Create(&key, p256, null, 5, null, 0, &one, 1, &size),
                    _ => Create(&key, p256, null, 0, null, 5, &one, 1, &size),
                };
                int got = GetParameters(key, 1, &x, &xLength, &y, &yLength, &d, &dLength);
                if (made != 1 || size != 256 || got != (LEGACY ? 0 : 1) || GetError(null) != 0) return 27;
                DestroyNumber(x);
                DestroyNumber(y);
                DestroyNumber(d);
                Destroy(key);
            }

            // The key is cleared before anything is read. Its first byte is the X of a good point otherwise.
            fixed (byte* smallY = Convert.FromHexString("459243B9AA581806FE913BCE99817ADE11CA503C64D9A3C533415C083248FBCC"))
            {
                IntPtr both = (IntPtr)5;
                if (Create(&key, p256, (byte*)&both, 1, smallY, 32, null, 0, &size) != 1) return 28;
                Destroy(key);
                if (Create(&both, p256, (byte*)&both, 1, smallY, 32, null, 0, &size) != 0 || GetError(null) != OFFCURVE) return 33;
            }
            // Before OpenSSL 3 the pointer is written over the size.
            if (LEGACY)
            {
                if (Generate(&key, p256, (int*)&key) != 1 || GetSize(key) != 256) return 35;
                Destroy(key);
                if (Create(&key, p256, null, 0, null, 0, &one, 1, (int*)&key) != 1 || GetSize(key) != 256) return 36;
                Destroy(key);
            }
            // A bad point is enough without the private number, but OpenSSL 3 is given that first.
            if (LEGACY && (Create(&key, p256, &zero, 1, &zero, 1, unreadable, 32, &size) != 0 || GetError(null) != OFFCURVE)) return 29;
            // The last length to be written is that of the private number, or over OpenSSL 3 that of Y.
            if (Create(&key, p256, null, 0, null, 0, &one, 1, null) != 1) return 30;
            if (GetParameters(key, 1, &x, &size, &y, &size, &d, &size) != 1 || size != (LEGACY ? 1 : 32)) return 31;
            DestroyNumber(x);
            DestroyNumber(y);
            DestroyNumber(d);
            if (GetParameters(key, 0, &x, &size, &y, &size, &d, &size) != 1 || size != (LEGACY ? 0 : 32)) return 32;
            DestroyNumber(x);
            DestroyNumber(y);
            Destroy(key);
"""
                .Replace("OFFCURVE", offCurve)
                .Replace ("LEGACY", ofLegacy)

        let terminalState =
            run version $"EcKeyHandRolledOnNet11%O{version}.cs" (handRolledOnNet11 body)

        terminalState.LatchedExitCode |> shouldEqual 0
        terminalState.EcKeys |> OpenSslObjectTable.count |> shouldEqual 0
        terminalState.BigNums |> OpenSslObjectTable.count |> shouldEqual 0
        terminalState.EvpPkeys |> OpenSslObjectTable.count |> shouldEqual 0

    let private refusedOnNet11 : TestCaseData list =
        let create = "CryptoNative_EvpPKeyCreateByEcParameters"
        let unchecked = [ create ; ".NET 11.0.0 makes a key" ]

        let generator =
            """byte[] g = Convert.FromHexString("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C2964FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5"); for (int i = 0; i < 64; i++) p[i] = g[i]; """

        [
            "another curve", "Generate(&key, junk, &size);", [ "CryptoNative_EvpPKeyGenerateByEcCurveOid" ; "junk" ]
            "another curve for an import", "Create(&key, junk, p, 32, p, 32, null, 0, &size);", [ create ; "junk" ]
            "a negative length", "Create(&key, p256, p, 32, p, -1, null, 0, &size);", [ create ; "qyLength is -1" ]
            "another private number",
            generator
            + "byte two = 2; Create(&key, p256, p, 32, p + 32, 32, &two, 1, &size);",
            unchecked @ [ "PrivateNumberNotOfPoint" ]
            "a private number that is too large",
            generator + "Create(&key, p256, p, 32, p + 32, 32, p + 32, 33, &size);",
            unchecked @ [ "PrivateNumberOutOfRange" ]
            "a private number of 0",
            "Create(&key, p256, null, 0, null, 0, &zero, 1, &size);",
            unchecked @ [ "PointAtInfinity" ]
            "no numbers", "Create(&key, p256, null, 0, null, 0, null, 0, &size);", unchecked @ [ "no numbers" ]
            "the numbers of an RSA key",
            "GetParameters(GenerateRsa(512), 0, &x, &xLength, &y, &yLength, &d, &dLength);",
            [ "CryptoNative_EvpPKeyGetEcKeyParameters" ; "RSA key" ]
            "the numbers of an empty EVP_PKEY",
            "GetParameters(CreatePkey(), 0, &x, &xLength, &y, &yLength, &d, &dLength);",
            [ "CryptoNative_EvpPKeyGetEcKeyParameters" ; "not been given a key" ]
            "a key that has been freed",
            "Generate(&key, p256, null); Destroy(key); GetSize(key);",
            [ "CryptoNative_EvpPKeyGetEcKeySize" ; "EVP_PKEY #1" ; "not live" ]
        ]
        |> List.map (fun (name, call, expected) -> TestCaseData(call, expected).SetArgDisplayNames name)

    [<TestCaseSource(nameof refusedOnNet11)>]
    let ``what is not modelled on .NET 11 is refused by name`` (call : string, expected : string list) : unit =
        onlyOn EmulatedRuntime.Net11
        // As in the test for .NET 10.
        FrameworkUnderTest.requireLinuxFrameworkDirectory () |> ignore<string>

        let exn =
            Assert.Catch (fun () ->
                handRolledOnNet11 call
                |> run OpenSslVersion.V3_5_10 "EcKeyRefusedOnNet11.cs"
                |> ignore<IlMachineState>
            )

        for expected in expected do
            exn.Message |> shouldContainText expected
