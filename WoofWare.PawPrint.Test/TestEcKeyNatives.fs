namespace WoofWare.PawPrint.Test

open System.Text
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Elliptic curve keys through `ECDsa` and `ECDiffieHellman`, and through the OpenSSL shim's entry points under
/// them. Every expected answer was measured on real .NET 10 over that OpenSSL.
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

    /// .NET 11's CoreLib makes and exports these keys through natives of their own.
    let private requireNet10 () : unit =
        ParkedOn.check
            [ EmulatedRuntime.Net11 ]
            "PawPrint does not model the natives that .NET 11 has for elliptic curve keys, such as CryptoNative_EvpPKeyCreateByEcParameters"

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

    static void Import(ECCurve curve, byte[] x, byte[] y, byte[] d)
    {
        using ECDsa ec = ECDsa.Create();
        ec.ImportParameters(new ECParameters { Curve = curve, Q = new ECPoint { X = x, Y = y }, D = d });
    }

    static int Check(ECCurve curve, string oid, int bits)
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
        // No bytes are no private number, which leaves a key that is nothing but a curve.
        using ECDsa empty = ECDsa.Create();
        empty.ImportParameters(new ECParameters { Curve = curve, D = new byte[0] });
        if (empty.KeySize != bits) return 8;
        Show(name + " public half of an empty key", () => empty.ExportParameters(false));
        Show(name + " private half of an empty key", () => empty.ExportParameters(true));
        byte[] ones = new byte[bytes];
        Array.Fill(ones, (byte)255);
        byte[] zeros = new byte[bytes];
        Show(name + " private half of a public key", () => pub.ExportParameters(true));
        Show(name + " off the curve", () => Import(curve, whole.Q.X, Changed(whole.Q.Y), null));
        Show(name + " off the curve, and d too large", () => Import(curve, whole.Q.X, Changed(whole.Q.Y), ones));
        Show(name + " another d", () => Import(curve, whole.Q.X, whole.Q.Y, Changed(whole.D)));
        Show(name + " d of 0", () => Import(curve, whole.Q.X, whole.Q.Y, zeros));
        Show(name + " d too large", () => Import(curve, whole.Q.X, whole.Q.Y, ones));
        Show(name + " d of 0 alone", () => Import(curve, null, null, zeros));
        Show(name + " d too large alone", () => Import(curve, null, null, ones));
        return 0;
    }

    public static int Main(string[] args)
    {
        int result = Check(ECCurve.NamedCurves.nistP256, "1.2.840.10045.3.1.7", 256);
        if (result != 0) return result;
        result = Check(ECCurve.NamedCurves.nistP384, "1.3.132.0.34", 384);
        if (result != 0) return 10 + result;
        result = Check(ECCurve.NamedCurves.nistP521, "1.3.132.0.35", 521);
        return result == 0 ? 0 : 20 + result;
    }
}
"""

    [<TestCaseSource(nameof everyVersion)>]
    let ``keys go in and out, and a bad one throws what real .NET throws`` (version : OpenSslVersion) : unit =
        requireNet10 ()
        let terminalState = run version $"EcKey%O{version}.cs" source
        terminalState.LatchedExitCode |> shouldEqual 0

        let offCurve, tooLarge, notOfPoint, infinity =
            match version with
            | OpenSslVersion.V1_1_1w ->
                ("1012606B", "EC_POINT_set_affine_coordinates:point is not on curve"),
                ("10102082", "ec_key_simple_check_key:wrong order"),
                ("1010207B", "ec_key_simple_check_key:invalid private key"),
                ("1010206A", "ec_key_simple_check_key:point at infinity")
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 ->
                ("0800006B", ":point is not on curve"),
                ("0800007B", ":invalid private key"),
                ("0800007B", ":invalid private key"),
                ("0800006A", ":point at infinity")

        let expected =
            [
                for bits in [ 256 ; 384 ; 521 ] do
                    // `CryptographicException`'s own message, because OpenSSL reports no error.
                    $"%d{bits} public half of an empty key: 80131501 Error occurred during a cryptographic operation."
                    $"%d{bits} private half of an empty key: 80131501 Error occurred during a cryptographic operation."
                    $"%d{bits} private half of a public key: 80131501 Object contains only the public half of a key pair. A private key must also be provided."

                    for name, (code, text) in
                        [
                            "off the curve", offCurve
                            "off the curve, and d too large", offCurve
                            "another d", notOfPoint
                            "d of 0", notOfPoint
                            "d too large", tooLarge
                            "d of 0 alone", infinity
                            "d too large alone", tooLarge
                        ] do
                        $"%d{bits} %s{name}: %s{code} error:%s{code}:elliptic curve routines:%s{text}"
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
    let ``the entry points answer a hand-rolled P/Invoke as real OpenSSL does`` (version : OpenSslVersion) : unit =
        requireNet10 ()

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

    let private refused : TestCaseData list =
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

    [<TestCaseSource(nameof refused)>]
    let ``what is not modelled is refused by name`` (call : string, expected : string list) : unit =
        requireNet10 ()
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
