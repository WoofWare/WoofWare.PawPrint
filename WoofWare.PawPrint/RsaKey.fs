namespace WoofWare.PawPrint

open System
open System.Collections.Immutable
open System.Numerics

/// An RSA public key. The numbers can be any: `RsaPublicKey.check` says whether they make a key.
type RsaPublicKey =
    {
        Modulus : BigInteger
        PublicExponent : BigInteger
    }

/// An RSA private key with two primes, its numbers named as PKCS#1 (RFC 8017) names them. They can be any:
/// `RsaPrivateKey.check` says whether they make a key.
type RsaPrivateKey =
    {
        Public : RsaPublicKey
        /// `d`, the private exponent.
        Exponent : BigInteger
        P : BigInteger
        Q : BigInteger
        /// `d mod (p - 1)`.
        DP : BigInteger
        /// `d mod (q - 1)`.
        DQ : BigInteger
        /// `q^-1 mod p`.
        InverseQ : BigInteger
    }

/// What can be wrong with the numbers of a key.
[<RequireQualifiedAccess>]
type RsaKeyFault =
    /// A number is negative, the modulus is 0, or the private exponent is not below the modulus.
    | OutOfRange
    /// The public exponent is 1, or is even.
    | BadPublicExponent
    | ModulusIsNotProduct
    /// One of the primes is 1.
    | PrimeIsOne
    | ExponentsAreNotInverse
    | BadDP
    | BadDQ
    /// The primes have a common factor, so there is no `InverseQ`.
    | PrimesNotCoprime
    | BadInverseQ

/// The parts of a DER encoding that both kinds of key have.
module internal RsaKeyDer =
    /// The `AlgorithmIdentifier` for `rsaEncryption`, 1.2.840.113549.1.1.1, whose parameters are NULL.
    let algorithm : byte[] = Convert.FromHexString "300D06092A864886F70D0101010500"

    /// The INTEGERs that make up the whole of the SEQUENCE that `bytes` starts with.
    let tryReadIntegers (bytes : ReadOnlyMemory<byte>) : BigInteger list option =
        let rec go (acc : BigInteger list) (rest : ReadOnlyMemory<byte>) : BigInteger list option =
            if rest.IsEmpty then
                Some (List.rev acc)
            else
                match Der.tryReadInteger rest with
                | Some (i, rest) -> go (i :: acc) rest
                | None -> None

        match Der.tryRead Der.SequenceTag bytes with
        | Some (contents, _) -> go [] contents
        | None -> None

    /// `key`, if `write` gives `bytes` for it and none of `numbers` is negative.
    let ifWrittenAs
        (write : 'key -> ImmutableArray<byte>)
        (bytes : ImmutableArray<byte>)
        (numbers : BigInteger list)
        (key : 'key)
        : 'key option
        =
        if
            numbers |> List.forall (fun i -> i.Sign >= 0)
            && bytes.AsSpan().SequenceEqual ((write key).AsSpan ())
        then
            Some key
        else
            None

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RsaPublicKey =
    /// The number of bits in the modulus.
    let bits (key : RsaPublicKey) : int =
        int<int64> (key.Modulus.GetBitLength ())

    /// The number of bytes in the modulus, which a signature or a ciphertext has too.
    let size (key : RsaPublicKey) : int = (bits key + 7) / 8

    /// What is wrong with the key, or the first of the things that are, in the order of `RsaKeyFault`. It does not
    /// look for everything: a good modulus is odd and above the exponent, and is the product of two primes.
    let check (key : RsaPublicKey) : Result<unit, RsaKeyFault> =
        if key.Modulus.Sign <= 0 || key.PublicExponent.Sign < 0 then
            Error RsaKeyFault.OutOfRange
        elif key.PublicExponent.IsOne || key.PublicExponent.IsEven then
            Error RsaKeyFault.BadPublicExponent
        else
            Ok ()

    /// `i^e mod n`, where the key's modulus is `n` and its public exponent `e`. The key must pass `check`. `None` if
    /// `i` is not from 0 up to the modulus.
    let internal operation (key : RsaPublicKey) (i : BigInteger) : BigInteger option =
        if i.Sign < 0 || i >= key.Modulus then
            None
        else
            Some (BigInteger.ModPow (i, key.PublicExponent, key.Modulus))

    /// The key as a `SubjectPublicKeyInfo` (RFC 5280) in DER. None of its numbers can be negative.
    let toSubjectPublicKeyInfo (key : RsaPublicKey) : ImmutableArray<byte> =
        Der.sequence
            [
                RsaKeyDer.algorithm
                Der.bitString (Der.sequence [ Der.integer key.Modulus ; Der.integer key.PublicExponent ])
            ]
        |> ImmutableArray.CreateRange

    /// The key that `toSubjectPublicKeyInfo` writes as `bytes`. `None` if there is none, although other
    /// readers may accept other encodings. The key has not been through `check`.
    let tryOfSubjectPublicKeyInfo (bytes : ImmutableArray<byte>) : RsaPublicKey option =
        Der.tryRead Der.SequenceTag (bytes.AsMemory ())
        |> Option.bind (fst >> Der.tryRead Der.SequenceTag)
        |> Option.bind (snd >> Der.tryRead Der.BitStringTag)
        // Past the count of unused bits.
        |> Option.bind (fun (bits, _) ->
            if bits.IsEmpty then
                None
            else
                RsaKeyDer.tryReadIntegers (bits.Slice 1)
        )
        |> Option.bind (fun numbers ->
            match numbers with
            | [ modulus ; exponent ] ->
                {
                    Modulus = modulus
                    PublicExponent = exponent
                }
                |> RsaKeyDer.ifWrittenAs toSubjectPublicKeyInfo bytes numbers
            | _ -> None
        )

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RsaPrivateKey =
    /// What is wrong with the key, or the first of the things that are, in the order of `RsaKeyFault`; but the private
    /// exponent is not compared with the modulus until the public exponent has been looked at. It does not look at
    /// whether the primes are prime.
    let check (key : RsaPrivateKey) : Result<unit, RsaKeyFault> =
        let isNegative =
            [ key.Exponent ; key.P ; key.Q ; key.DP ; key.DQ ; key.InverseQ ]
            |> List.exists (fun i -> i.Sign < 0)

        if isNegative then
            Error RsaKeyFault.OutOfRange
        else

        match RsaPublicKey.check key.Public with
        | Error fault -> Error fault
        | Ok () ->

        let modulus = key.Public.Modulus
        let p = key.P
        let q = key.Q

        if key.Exponent >= modulus then
            Error RsaKeyFault.OutOfRange
        elif p * q <> modulus then
            Error RsaKeyFault.ModulusIsNotProduct
        elif p.IsOne || q.IsOne then
            Error RsaKeyFault.PrimeIsOne
        else

        // Above 0 from here on, because the modulus is not 0 and neither prime is 1.
        let pLess1 = p - BigInteger.One
        let qLess1 = q - BigInteger.One

        let leastCommonMultiple =
            pLess1 / BigInteger.GreatestCommonDivisor (pLess1, qLess1) * qLess1

        if not (key.Exponent * key.Public.PublicExponent % leastCommonMultiple).IsOne then
            Error RsaKeyFault.ExponentsAreNotInverse
        elif key.Exponent % pLess1 <> key.DP then
            Error RsaKeyFault.BadDP
        elif key.Exponent % qLess1 <> key.DQ then
            Error RsaKeyFault.BadDQ
        elif not (BigInteger.GreatestCommonDivisor (p, q)).IsOne then
            Error RsaKeyFault.PrimesNotCoprime
        elif key.InverseQ >= p || not (key.InverseQ * q % p).IsOne then
            Error RsaKeyFault.BadInverseQ
        else
            Ok ()

    /// `i^d mod n`, where the key's modulus is `n` and its private exponent `d`. The key must pass `check`, and `i`
    /// must be from 0 up to the modulus. `None` if the primes are not two odd primes, which RFC 8017 wants them to
    /// be and `check` does not look at.
    let internal operation (key : RsaPrivateKey) (i : BigInteger) : BigInteger option =
        let isOddPrime (n : BigInteger) : bool = not n.IsEven && Primality.isPrime n

        if not (isOddPrime key.P && isOddPrime key.Q) then
            None
        else

        // By the Chinese remainder theorem, for speed.
        let p = BigInteger.ModPow (i, key.DP, key.P)
        let q = BigInteger.ModPow (i, key.DQ, key.Q)
        let difference = (p - q) * key.InverseQ % key.P

        let difference =
            if difference.Sign < 0 then
                difference + key.P
            else
                difference

        Some (q + difference * key.Q)

    /// The key as a PKCS#8 `PrivateKeyInfo` (RFC 5208) in DER, with no attributes. None of its numbers can be
    /// negative.
    let toPkcs8 (key : RsaPrivateKey) : ImmutableArray<byte> =
        Der.sequence
            [
                Der.integer BigInteger.Zero
                RsaKeyDer.algorithm
                [
                    // Both this and the outer structure have a version, and it is 0.
                    BigInteger.Zero
                    key.Public.Modulus
                    key.Public.PublicExponent
                    key.Exponent
                    key.P
                    key.Q
                    key.DP
                    key.DQ
                    key.InverseQ
                ]
                |> List.map Der.integer
                |> Der.sequence
                |> Der.value Der.OctetStringTag
            ]
        |> ImmutableArray.CreateRange

    /// The key that `toPkcs8` writes as `bytes`. `None` if there is none, although other readers may accept other
    /// encodings. The key has not been through `check`.
    let tryOfPkcs8 (bytes : ImmutableArray<byte>) : RsaPrivateKey option =
        Der.tryRead Der.SequenceTag (bytes.AsMemory ())
        |> Option.bind (fst >> Der.tryReadInteger)
        |> Option.bind (snd >> Der.tryRead Der.SequenceTag)
        |> Option.bind (snd >> Der.tryRead Der.OctetStringTag)
        |> Option.bind (fst >> RsaKeyDer.tryReadIntegers)
        |> Option.bind (fun numbers ->
            match numbers with
            | [ _ ; modulus ; publicExponent ; exponent ; p ; q ; dp ; dq ; inverseQ ] ->
                {
                    Public =
                        {
                            Modulus = modulus
                            PublicExponent = publicExponent
                        }
                    Exponent = exponent
                    P = p
                    Q = q
                    DP = dp
                    DQ = dq
                    InverseQ = inverseQ
                }
                |> RsaKeyDer.ifWrittenAs toPkcs8 bytes numbers
            | _ -> None
        )
