namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open System.Numerics
open System.Runtime.InteropServices
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// ECDSA against the host's. The host's verifier need not read a malformed signature as OpenSSL does, so what
/// OpenSSL makes of those was measured on real .NET 10 and 11 over OpenSSL 1.1.1w, 3.0.2, 3.0.22, 3.5.10 and 3.6.5,
/// which agree.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestEcdsa =

    let private curves : EcCurve list = [ EcCurve.P256 ; EcCurve.P384 ; EcCurve.P521 ]

    let private hostCurve (curve : EcCurve) : ECCurve =
        match curve with
        | EcCurve.P256 -> ECCurve.NamedCurves.nistP256
        | EcCurve.P384 -> ECCurve.NamedCurves.nistP384
        | EcCurve.P521 -> ECCurve.NamedCurves.nistP521

    /// `Der`, over arrays.
    let private derValue (tag : byte) (contents : byte[]) : byte[] =
        Seq.toArray (Der.value tag (ImmutableArray.CreateRange contents))

    let private derInteger (i : BigInteger) : byte[] = Seq.toArray (Der.integer i)

    let private derSequence (values : byte[] list) : byte[] =
        derValue Der.SequenceTag (Array.concat values)

    let private toInteger (bytes : byte[]) : BigInteger =
        BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true, isBigEndian = true)

    let private get (result : Result<'key, EcKeyFault>) : 'key =
        match result with
        | Ok key -> key
        | Error fault -> failwith $"The key has the fault %O{fault}."

    let private privateKey (curve : EcCurve) (d : BigInteger) : EcPrivateKey = get (EcPrivateKey.ofNumber curve d)

    type private Key =
        {
            Curve : EcCurve
            Host : ECDsa
            Private : EcPrivateKey
        }

        interface IDisposable with
            member this.Dispose () = this.Host.Dispose ()

    let private makeKey (curve : EcCurve) : Key =
        let host = ECDsa.Create (hostCurve curve)
        let parameters = host.ExportParameters true

        {
            Curve = curve
            Host = host
            Private = privateKey curve (toInteger parameters.D)
        }

    let private sign (key : Key) (nonce : BigInteger) (hash : byte[]) : EcdsaSignature =
        EcdsaSignature.trySign key.Private (privateKey key.Curve nonce) (ImmutableArray.CreateRange hash)
        |> Option.get

    let private verify (key : Key) (hash : byte[]) (signature : EcdsaSignature) : bool =
        EcdsaSignature.verify (EcPrivateKey.publicKey key.Private) (ImmutableArray.CreateRange hash) signature

    let private verifyDer (key : Key) (hash : byte[]) (signature : byte[]) : bool =
        match EcdsaSignature.ofDer (ImmutableArray.CreateRange signature) with
        | None -> false
        | Some signature -> verify key hash signature

    let private hostVerifies (key : Key) (hash : byte[]) (signature : byte[]) : bool =
        key.Host.VerifyHash (hash, signature, DSASignatureFormat.Rfc3279DerSequence)

    [<TestCaseSource(nameof curves)>]
    let ``the host accepts our signatures, and we the host's, and not of another hash`` (curve : EcCurve) : unit =
        use key = makeKey curve

        let bytes (count : int) : Gen<byte[]> =
            Gen.choose (0, 255) |> Gen.map byte |> Gen.arrayOfLength count

        let property (hash : byte[], nonce : byte[], bit : int) : unit =
            let nonce =
                toInteger nonce % (EcCurve.order curve - BigInteger.One) + BigInteger.One

            let ours = sign key nonce hash |> EcdsaSignature.toDer |> Seq.toArray
            ours.Length <= EcdsaSignature.maxLength curve |> shouldEqual true
            hostVerifies key hash ours |> shouldEqual true
            verifyDer key hash ours |> shouldEqual true

            let theirs = key.Host.SignHash (hash, DSASignatureFormat.Rfc3279DerSequence)
            verifyDer key hash theirs |> shouldEqual true

            let other = Array.copy hash
            let bit = bit % (8 * hash.Length)
            other.[bit / 8] <- other.[bit / 8] ^^^ (0x80uy >>> (bit % 8))
            // Bits after as many as the order has do not count.
            verifyDer key other theirs |> shouldEqual (bit >= EcCurve.bits curve)
            hostVerifies key other theirs |> shouldEqual (bit >= EcCurve.bits curve)

        // Around the length of a coordinate too, which is where the hash starts to be cut short.
        let length = (EcCurve.bits curve + 7) / 8

        let lengths =
            Gen.oneof [ Gen.elements [ 20 ; 32 ; 48 ; 64 ] ; Gen.choose (length - 1, length + 2) ]

        gen {
            let! length = lengths
            let! hash = bytes length
            let! nonce = bytes 80
            let! bit = Gen.choose (0, 8 * length - 1)
            return hash, nonce, bit
        }
        |> Arb.fromGen
        |> fun cases -> Prop.forAll cases property
        |> fun property -> Check.One (Config.QuickThrowOnFailure.WithMaxTest 40, property)

    [<TestCaseSource(nameof curves)>]
    let ``a nonce depends on the key, the hash and the random bytes, and is in range`` (curve : EcCurve) : unit =
        let order = EcCurve.order curve

        let keys =
            [ 1..6 ] |> List.map (fun d -> d, privateKey curve (BigInteger d)) |> Map.ofList

        let nonceOf (d : int) (hash : byte[]) (random : int) : BigInteger option =
            EcdsaSignature.tryNonce
                keys.[d]
                (ImmutableArray.CreateRange hash)
                (ImmutableArray.CreateRange (Array.create EcdsaSignature.nonceRandomLength (byte<int> random)))
            |> Option.map (fun nonce ->
                EcPrivateKey.curve nonce |> shouldEqual curve
                EcPrivateKey.number nonce
            )

        let nonce (d : int) (hash : int) (random : int) : BigInteger option = nonceOf d [| byte<int> hash |] random

        // What does not count towards the signature does not count here.
        let long (last : byte) : byte[] =
            Array.append (Array.zeroCreate<byte> (EcdsaSignature.hashLength curve)) [| last |]

        nonceOf 1 (long 1uy) 1 |> shouldEqual (nonceOf 1 (long 2uy) 1)

        let nonces =
            [
                for d in 1..6 do
                    for hash in 1..6 do
                        for random in 1..6 do
                            nonce d hash random |> shouldEqual (nonce d hash random)
                            yield! Option.toList (nonce d hash random)
            ]

        // Hardly any numbers of as many bits as the order are above it.
        nonces.Length |> shouldEqual 216
        nonces |> List.distinct |> List.length |> shouldEqual 216

        for nonce in nonces do
            (nonce.Sign > 0 && nonce < order) |> shouldEqual true

        // Neither half is empty.
        let isLarge (nonce : BigInteger) : bool = nonce > order / BigInteger 2
        let large = nonces |> List.filter isLarge |> List.length
        (large > 60 && large < 156) |> shouldEqual true

    [<TestCaseSource(nameof curves)>]
    let ``only DER of numbers in range is a signature`` (curve : EcCurve) : unit =
        use key = makeKey curve
        let hash = Array.init 32 byte
        let n = EcCurve.order curve

        let good = sign key (BigInteger 12345) hash

        let der (r : BigInteger) (s : BigInteger) : byte[] =
            derSequence [ derInteger r ; derInteger s ]

        let r, s = good.R, good.S
        let r', s' = derInteger r, derInteger s
        let body = Array.append r' s'
        let whole = der r s

        // The negative of `s` is as good.
        for signature in [ whole ; der r (n - s) ] do
            verifyDer key hash signature |> shouldEqual true

        /// A SEQUENCE whose length is written in one byte more than it need be.
        let longLength =
            let length = Array.sub whole 1 (whole.Length - body.Length - 1)

            if length.Length = 1 then
                Array.concat [ [| 0x30uy ; 0x81uy |] ; length ; body ]
            else
                Array.concat [ [| 0x30uy ; 0x82uy ; 0uy ; length.[1] |] ; body ]

        for name, signature in
            [
                "r of 0", der BigInteger.Zero s
                "s of 0", der r BigInteger.Zero
                "r of n", der n s
                "s of n", der r n
                "r + n", der (r + n) s
                "s + n", der r (s + n)
                "-r", der -r s
                "-s", der r -s
                "r - n", der (r - n) s
                "s, r", der s r
                "nothing", [||]
                "one byte", [| 0x30uy |]
                "an empty sequence", [| 0x30uy ; 0uy |]
                "empty integers", [| 0x30uy ; 4uy ; 2uy ; 0uy ; 2uy ; 0uy |]
                "a byte after it", Array.append whole [| 0uy |]
                "a byte short", Array.sub whole 0 (whole.Length - 1)
                "no definite length", Array.concat [ [| 0x30uy ; 0x80uy |] ; body ; [| 0uy ; 0uy |] ]
                "a long length", longLength
                "a long length of an integer",
                derValue Der.SequenceTag (Array.concat [ [| 2uy ; 0x81uy |] ; Array.skip 1 r' ; s' ])
                "a zero before r",
                derValue
                    Der.SequenceTag
                    (Array.concat [ [| 2uy ; byte (r'.Length - 1) ; 0uy |] ; Array.skip 2 r' ; s' ])
                "three integers", derSequence [ r' ; s' ; derInteger BigInteger.One ]
                "one integer", derSequence [ r' ]
                "a set", Array.append [| 0x31uy |] (Array.skip 1 whole)
            ] do
            if verifyDer key hash signature then
                failwith $"%s{name} was accepted"

    [<Test>]
    let ``only the first bits count of a hash with more bits than an int can hold`` () : unit =
        let hash = Array.zeroCreate<byte> ((1 <<< 28) + 100)
        Array.fill hash 0 40 7uy

        let sign (hash : byte[]) : EcdsaSignature option =
            EcdsaSignature.trySign
                (privateKey EcCurve.P256 (BigInteger 5))
                (privateKey EcCurve.P256 (BigInteger 6))
                (ImmutableCollectionsMarshal.AsImmutableArray hash)

        sign hash |> shouldEqual (sign (Array.sub hash 0 32))

    [<Test>]
    let ``the longest signatures are as long as OpenSSL says`` () : unit =
        curves |> List.map EcdsaSignature.maxLength |> shouldEqual [ 72 ; 104 ; 139 ]

    [<TestCaseSource(nameof curves)>]
    let ``numbers that add up to no point are no signature`` (curve : EcCurve) : unit =
        use key = makeKey curve
        let n = EcCurve.order curve
        // For the hash `-r * d`, the two multiples in the check are each other's negatives.
        let r = BigInteger 12345
        let bits = EcCurve.bits curve
        let length = (bits + 7) / 8

        let hash =
            RsaOctets.ofInteger length ((n - r * EcPrivateKey.number key.Private % n) <<< (8 * length - bits))

        for s in [ 1 ; 2 ; 678 ] do
            verify
                key
                hash
                {
                    R = r
                    S = BigInteger s
                }
            |> shouldEqual false

    [<Test>]
    let ``a nonce on another curve is refused`` () : unit =
        let two = BigInteger 2

        let exn =
            Assert.Throws<ArgumentException> (fun () ->
                EcdsaSignature.trySign
                    (privateKey EcCurve.P256 two)
                    (privateKey EcCurve.P384 two)
                    (ImmutableArray.CreateRange (Array.zeroCreate<byte> 32))
                |> ignore<EcdsaSignature option>
            )

        exn.Message |> shouldContainText "P384"
