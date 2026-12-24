namespace WoofWare.PawPrint.Test

open System
open System.Formats.Asn1
open System.Globalization
open System.Numerics
open System.Security.Cryptography
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// RSA keys as numbers and as DER, without a guest. The host's own ASN.1 writer and RSA keys are the oracles
/// for the encoding, and what the OpenSSL shim was measured to say of each damaged key is the oracle for
/// `RsaKey.check`.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestRsaKey =

    let private parse (hex : string) : BigInteger =
        BigInteger.Parse (hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)

    /// A key of 512 bits.
    let private priv : RsaPrivateKey =
        {
            Exponent =
                parse
                    "0514961184AA7AA409E1424F412B057E9616CA6A604AD206EABFF145E7AD3A4CD5400569B71D64060DC3BC5A2055D73E3D8E3A177BE680F49BEBB18C16A9D7885"
            P = parse "0F378F2D1D2D3F71D999B609DA2471CBFB1CDD485F901B126A1B8CC37E74A8C85"
            Q = parse "0CF5AF043C359B12B436A16A702B2B34C56AB0F1134CCA92D2409E977788D2347"
            DP = parse "0449ED7192A2991A16714B2C35AE45E06ED2F0CF2017F679572C929CDABC3881D"
            DQ = parse "0CDA65D807770AF3C3F422A713D45CA79BDC32DD05CD3563E44EDE7B4EBC4DEE5"
            InverseQ = parse "0A02184D91CE3EFD91B395C0EEEA3E11CEED4CAF054EECE95142371C7F6F499DF"
        }

    let private key : RsaKey =
        {
            Modulus = priv.P * priv.Q
            PublicExponent = parse "010001"
            Private = Some priv
        }

    let private one = BigInteger.One

    /// The key with primes `p` and `q`, whatever they are, `p` being coprime to `q`.
    let private ofPrimes (p : int) (q : int) (e : int) (d : int) (inverseQ : int) : RsaKey =
        {
            Modulus = BigInteger (p * q)
            PublicExponent = BigInteger e
            Private =
                Some
                    {
                        Exponent = BigInteger d
                        P = BigInteger p
                        Q = BigInteger q
                        DP = if p = 1 then BigInteger.Zero else BigInteger (d % (p - 1))
                        DQ = if q = 1 then BigInteger.Zero else BigInteger (d % (q - 1))
                        InverseQ = BigInteger inverseQ
                    }
        }

    let private with' (change : RsaPrivateKey -> RsaPrivateKey) : RsaKey =
        { key with
            Private = Some (change priv)
        }

    let private publicKey (modulus : BigInteger) (exponent : BigInteger) : RsaKey =
        {
            Modulus = modulus
            PublicExponent = exponent
            Private = None
        }

    let private lambda : BigInteger =
        (priv.P - one) * (priv.Q - one)
        / BigInteger.GreatestCommonDivisor (priv.P - one, priv.Q - one)

    /// Each with what the shim said of it over every OpenSSL that `OpenSslVersion` names. They all agreed.
    let private measured : TestCaseData list =
        let two = BigInteger 2
        let zero = BigInteger.Zero

        [
            "a good key", key, None
            "its public half", publicKey key.Modulus key.PublicExponent, None
            "d by phi and not lambda",
            (let phi = (priv.P - one) * (priv.Q - one)

             with' (fun k ->
                 let rec go (d : BigInteger) : BigInteger =
                     if (d * key.PublicExponent % phi).IsOne then
                         d
                     else
                         go (d + lambda)

                 { k with
                     Exponent = go k.Exponent
                 }
             )),
            None
            "d above lambda",
            with' (fun k ->
                { k with
                    Exponent = k.Exponent + lambda
                }
            ),
            None
            "e above n",
            { key with
                PublicExponent = key.PublicExponent + lambda * BigInteger 8
            },
            None
            "a public e above n", publicKey key.Modulus (key.Modulus * BigInteger 4 + one), None
            "a composite p", ofPrimes 15 17 5 45 8, None
            "p below q", ofPrimes 5 11 3 7 1, None
            "a p of 2", ofPrimes 2 3 3 1 1, None
            "a p of 1", ofPrimes 1 7 5 5 0, Some RsaKeyFault.PrimeIsOne
            "a q of 1", ofPrimes 7 1 5 5 1, Some RsaKeyFault.PrimeIsOne
            "p and q the same", ofPrimes 5 5 3 3 0, Some RsaKeyFault.PrimesNotCoprime
            "p and q both 2", ofPrimes 2 2 3 1 0, Some RsaKeyFault.ExponentsAreNotInverse
            "p and q with a factor in common", ofPrimes 9 15 5 45 0, Some RsaKeyFault.PrimesNotCoprime
            "n of 0",
            { key with
                Modulus = zero
            },
            Some RsaKeyFault.OutOfRange
            "another n",
            { key with
                Modulus = key.Modulus + two
            },
            Some RsaKeyFault.ModulusIsNotProduct
            "e of 0",
            { key with
                PublicExponent = zero
            },
            Some RsaKeyFault.BadPublicExponent
            "e of 1",
            { key with
                PublicExponent = one
            },
            Some RsaKeyFault.BadPublicExponent
            "an even e",
            { key with
                PublicExponent = BigInteger 65538
            },
            Some RsaKeyFault.BadPublicExponent
            "another e",
            { key with
                PublicExponent = BigInteger 65539
            },
            Some RsaKeyFault.ExponentsAreNotInverse
            "d of 0",
            with' (fun k ->
                { k with
                    Exponent = zero
                }
            ),
            Some RsaKeyFault.ExponentsAreNotInverse
            "another d",
            with' (fun k ->
                { k with
                    Exponent = k.Exponent + two
                }
            ),
            Some RsaKeyFault.ExponentsAreNotInverse
            "d of n",
            with' (fun k ->
                { k with
                    Exponent = key.Modulus
                }
            ),
            Some RsaKeyFault.OutOfRange
            "d that would do but for being above n",
            with' (fun k ->
                { k with
                    Exponent = k.Exponent + lambda * (key.Modulus / lambda + one)
                }
            ),
            Some RsaKeyFault.OutOfRange
            "p of 0",
            with' (fun k ->
                { k with
                    P = zero
                }
            ),
            Some RsaKeyFault.ModulusIsNotProduct
            "another p",
            with' (fun k ->
                { k with
                    P = k.P + two
                }
            ),
            Some RsaKeyFault.ModulusIsNotProduct
            "q of 0",
            with' (fun k ->
                { k with
                    Q = zero
                }
            ),
            Some RsaKeyFault.ModulusIsNotProduct
            "another q",
            with' (fun k ->
                { k with
                    Q = k.Q + two
                }
            ),
            Some RsaKeyFault.ModulusIsNotProduct
            "dp of 0",
            with' (fun k ->
                { k with
                    DP = zero
                }
            ),
            Some RsaKeyFault.BadDP
            "another dp",
            with' (fun k ->
                { k with
                    DP = k.DP + two
                }
            ),
            Some RsaKeyFault.BadDP
            "dp that is not reduced",
            with' (fun k ->
                { k with
                    DP = k.DP + k.P - one
                }
            ),
            Some RsaKeyFault.BadDP
            "dq of 0",
            with' (fun k ->
                { k with
                    DQ = zero
                }
            ),
            Some RsaKeyFault.BadDQ
            "another dq",
            with' (fun k ->
                { k with
                    DQ = k.DQ + two
                }
            ),
            Some RsaKeyFault.BadDQ
            "dq that is not reduced",
            with' (fun k ->
                { k with
                    DQ = k.DQ + k.Q - one
                }
            ),
            Some RsaKeyFault.BadDQ
            "inverse of 0",
            with' (fun k ->
                { k with
                    InverseQ = zero
                }
            ),
            Some RsaKeyFault.BadInverseQ
            "another inverse",
            with' (fun k ->
                { k with
                    InverseQ = k.InverseQ + two
                }
            ),
            Some RsaKeyFault.BadInverseQ
            "an inverse that is not reduced",
            with' (fun k ->
                { k with
                    InverseQ = k.InverseQ + k.P
                }
            ),
            Some RsaKeyFault.BadInverseQ
            "p and q swapped",
            with' (fun k ->
                { k with
                    P = k.Q
                    Q = k.P
                }
            ),
            Some RsaKeyFault.BadDP
            "p and q swapped, and their exponents",
            with' (fun k ->
                { k with
                    P = k.Q
                    Q = k.P
                    DP = k.DQ
                    DQ = k.DP
                }
            ),
            Some RsaKeyFault.BadInverseQ
            // The order of the checks.
            "n of 0 and e of 1",
            { key with
                Modulus = zero
                PublicExponent = one
            },
            Some RsaKeyFault.OutOfRange
            "an even e and another n",
            { key with
                Modulus = key.Modulus + two
                PublicExponent = BigInteger 4
            },
            Some RsaKeyFault.BadPublicExponent
            "d above n and another n",
            { with' (fun k ->
                  { k with
                      Exponent = key.Modulus * two
                  }
              ) with
                Modulus = key.Modulus + two
            },
            Some RsaKeyFault.OutOfRange
            "another d and another dp",
            with' (fun k ->
                { k with
                    Exponent = k.Exponent + two
                    DP = k.DP + one
                }
            ),
            Some RsaKeyFault.ExponentsAreNotInverse
            "dp, dq and the inverse all 1",
            with' (fun k ->
                { k with
                    DP = one
                    DQ = one
                    InverseQ = one
                }
            ),
            Some RsaKeyFault.BadDP
            "dq and the inverse both 1",
            with' (fun k ->
                { k with
                    DQ = one
                    InverseQ = one
                }
            ),
            Some RsaKeyFault.BadDQ
            "a public n of 1", publicKey one (BigInteger 3), None
            "a public n of 2", publicKey two (BigInteger 3), None
            "a public n that is even", publicKey (key.Modulus + one) (BigInteger 3), None
            "a public n of 0", publicKey zero (BigInteger 65537), Some RsaKeyFault.OutOfRange
            "a public e of 0", publicKey key.Modulus zero, Some RsaKeyFault.BadPublicExponent
            "a public e of 1", publicKey key.Modulus one, Some RsaKeyFault.BadPublicExponent
            "a public e of 2", publicKey key.Modulus two, Some RsaKeyFault.BadPublicExponent
            "a public n of 16384 bits", publicKey (BigInteger.Pow (two, 16384) - one) (BigInteger 65537), None
            "a public n of 16385 bits",
            publicKey (BigInteger.Pow (two, 16384) + one) (BigInteger 65537),
            Some RsaKeyFault.ModulusTooLarge
            "a public n of 16385 bits, and e of 2",
            publicKey (BigInteger.Pow (two, 16384) + one) two,
            Some RsaKeyFault.ModulusTooLarge
            "n of 16385 bits",
            { key with
                Modulus = BigInteger.Pow (two, 16384) + one
            },
            Some RsaKeyFault.ModulusTooLarge
        ]
        |> List.map (fun (name, key, fault) -> TestCaseData(key, fault).SetArgDisplayNames name)

    [<TestCaseSource(nameof measured)>]
    let ``a key is found to be what the shim says it is`` (key : RsaKey, fault : RsaKeyFault option) : unit =
        RsaKey.check key
        |> shouldEqual (
            match fault with
            | None -> Ok ()
            | Some fault -> Error fault
        )

    [<Test>]
    let ``the bits are the modulus's`` () : unit =
        for modulus, bits in [ 1, 1 ; 2, 2 ; 3, 2 ; 255, 8 ; 256, 9 ] do
            RsaKey.bits (publicKey (BigInteger modulus) one) |> shouldEqual bits

        RsaKey.bits key |> shouldEqual 512

    let private genNatural : Gen<BigInteger> =
        gen {
            // Round 127 bytes and 255 the length of an INTEGER takes another octet.
            let! length =
                Gen.oneof
                    [
                        Gen.choose (0, 3)
                        Gen.choose (124, 130)
                        Gen.choose (253, 258)
                        Gen.choose (0, 300)
                    ]

            let! bytes = Gen.arrayOfLength length (Gen.choose (0, 255) |> Gen.map byte<int>)
            return BigInteger (ReadOnlySpan<byte> bytes, isUnsigned = true)
        }

    let private genKey : Gen<RsaKey> =
        gen {
            let! numbers = Gen.arrayOfLength 8 genNatural
            let! isPublic = Gen.elements [ true ; false ]

            return
                {
                    Modulus = numbers.[0]
                    PublicExponent = numbers.[1]
                    Private =
                        if isPublic then
                            None
                        else
                            Some
                                {
                                    Exponent = numbers.[2]
                                    P = numbers.[3]
                                    Q = numbers.[4]
                                    DP = numbers.[5]
                                    DQ = numbers.[6]
                                    InverseQ = numbers.[7]
                                }
                }
        }

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 300

    /// `integers` as a SEQUENCE, by the host.
    let private hostSequence (integers : BigInteger list) : byte[] =
        let writer = AsnWriter AsnEncodingRules.DER
        use _scope = writer.PushSequence ()

        for i in integers do
            writer.WriteInteger i

        _scope.Dispose ()
        writer.Encode ()

    let private hostAlgorithm (writer : AsnWriter) : unit =
        use _scope = writer.PushSequence ()
        writer.WriteObjectIdentifier "1.2.840.113549.1.1.1"
        writer.WriteNull ()

    [<Test>]
    let ``keys are written as the host's ASN.1 writer writes them, and read back`` () : unit =
        let property (key : RsaKey) : unit =
            let publicInfo = RsaKey.toSubjectPublicKeyInfo key
            let writer = AsnWriter AsnEncodingRules.DER
            let scope = writer.PushSequence ()
            hostAlgorithm writer
            writer.WriteBitString (ReadOnlySpan<byte> (hostSequence [ key.Modulus ; key.PublicExponent ]))
            scope.Dispose ()
            publicInfo |> shouldEqual (writer.Encode ())

            RsaKey.tryOfSubjectPublicKeyInfo publicInfo
            |> shouldEqual (
                Some
                    { key with
                        Private = None
                    }
            )

            let privateInfo = RsaKey.toPkcs8 key

            let numbers =
                [
                    BigInteger.Zero
                    key.Modulus
                    key.PublicExponent
                    match key.Private with
                    | None -> ()
                    | Some k ->
                        k.Exponent
                        k.P
                        k.Q
                        k.DP
                        k.DQ
                        k.InverseQ
                ]

            let writer = AsnWriter AsnEncodingRules.DER
            let scope = writer.PushSequence ()
            writer.WriteInteger BigInteger.Zero
            hostAlgorithm writer
            writer.WriteOctetString (ReadOnlySpan<byte> (hostSequence numbers))
            scope.Dispose ()
            privateInfo |> shouldEqual (writer.Encode ())

            RsaKey.tryOfPkcs8 privateInfo
            |> shouldEqual (if key.Private.IsSome then Some key else None)

        Check.One (config, Prop.forAll (Arb.fromGen genKey) property)

    /// How `damage` changes an encoding.
    type private Damage =
        | Replace of position : int * value : byte
        | Remove of position : int
        | Insert of position : int * value : byte

    let private genDamage : Gen<Damage> =
        gen {
            let! position = Gen.choose (0, 10000)
            let! value = Gen.choose (0, 255) |> Gen.map byte<int>

            return!
                Gen.elements
                    [
                        Damage.Replace (position, value)
                        Damage.Remove position
                        Damage.Insert (position, value)
                    ]
        }

    let private damage (bytes : byte[]) (damage : Damage) : byte[] =
        match damage with
        | Damage.Replace (position, value) -> Array.updateAt (position % bytes.Length) value bytes
        | Damage.Remove position -> Array.removeAt (position % bytes.Length) bytes
        | Damage.Insert (position, value) -> Array.insertAt (position % (bytes.Length + 1)) value bytes

    [<Test>]
    let ``bytes that are read as a key are what is written for it`` () : unit =
        let mutable read = 0

        let property ((key : RsaKey, isPkcs8 : bool), damages : Damage list) : unit =
            let write, tryRead =
                if isPkcs8 then
                    RsaKey.toPkcs8, RsaKey.tryOfPkcs8
                else
                    RsaKey.toSubjectPublicKeyInfo, RsaKey.tryOfSubjectPublicKeyInfo

            let bytes = List.fold damage (write key) damages

            match tryRead bytes with
            | None -> ()
            | Some key ->
                if not damages.IsEmpty then
                    read <- read + 1

                write key |> shouldEqual bytes

        let gen =
            Gen.zip
                (Gen.zip genKey (Gen.elements [ true ; false ]))
                (Gen.choose (0, 3) |> Gen.bind (fun n -> Gen.listOfLength n genDamage))

        Check.One (config.WithMaxTest 1000, Prop.forAll (Arb.fromGen gen) property)
        // Most damage is to the digits of a number, and gives another key.
        read |> shouldBeGreaterThan 20

    /// Encodings of `key` that OpenSSL reads and that are not DER, or are not all of it.
    [<Test>]
    let ``another encoding of a key is not read`` () : unit =
        let good = RsaKey.toPkcs8 key
        RsaKey.tryOfPkcs8 good |> shouldEqual (Some key)
        RsaKey.tryOfPkcs8 (Array.append good [| 0uy |]) |> shouldEqual None
        RsaKey.tryOfPkcs8 (Array.truncate (good.Length - 1) good) |> shouldEqual None
        RsaKey.tryOfPkcs8 [||] |> shouldEqual None

        // A number with a zero byte it does not need, and a negative one.
        for modulus in [ [| 0uy ; 0x7Fuy |] ; [| 0x81uy |] ] do
            Der.sequence
                [
                    Convert.FromHexString "300D06092A864886F70D0101010500"
                    Der.bitString (Der.sequence [ Der.value Der.IntegerTag modulus ; Der.integer (BigInteger 3) ])
                ]
            |> RsaKey.tryOfSubjectPublicKeyInfo
            |> shouldEqual None

        // Attributes, which are empty.
        let contents, _ =
            Der.tryRead Der.SequenceTag (ReadOnlyMemory<byte> good) |> Option.get

        Der.value Der.SequenceTag (Array.append (contents.ToArray ()) [| 0xA0uy ; 0uy |])
        |> RsaKey.tryOfPkcs8
        |> shouldEqual None

    [<TestCase 1024>]
    [<TestCase 2048>]
    let ``a key the host generated is good, and is written as the host writes it`` (bits : int) : unit =
        use rsa = RSA.Create bits
        let pkcs8 = rsa.ExportPkcs8PrivateKey ()

        match RsaKey.tryOfPkcs8 pkcs8 with
        | None -> failwith $"Not read as a key: %s{Convert.ToHexString pkcs8}"
        | Some key ->
            RsaKey.check key |> shouldEqual (Ok ())
            RsaKey.bits key |> shouldEqual bits

            RsaKey.toSubjectPublicKeyInfo key
            |> shouldEqual (rsa.ExportSubjectPublicKeyInfo ())
