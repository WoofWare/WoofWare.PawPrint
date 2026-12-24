namespace WoofWare.PawPrint

open System
open System.Numerics

/// The private half of an RSA key with two primes, named as PKCS#1 (RFC 8017) names it.
type RsaPrivateKey =
    {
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

type RsaKey =
    {
        Modulus : BigInteger
        PublicExponent : BigInteger
        /// `None` for a public key.
        Private : RsaPrivateKey option
    }

/// What `RsaKey.check` can find wrong with a key.
[<RequireQualifiedAccess>]
type RsaKeyFault =
    /// The modulus is 0, or the private exponent is not below it.
    | OutOfRange
    | ModulusTooLarge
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

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module RsaKey =
    /// The number of bits in the modulus.
    let bits (key : RsaKey) : int =
        int<int64> (key.Modulus.GetBitLength ())

    /// `OPENSSL_RSA_MAX_MODULUS_BITS`.
    [<Literal>]
    let private maxBits = 16384

    let private checkPrivate (key : RsaKey) (priv : RsaPrivateKey) : Result<unit, RsaKeyFault> =
        let p = priv.P
        let q = priv.Q

        if priv.Exponent >= key.Modulus then
            Error RsaKeyFault.OutOfRange
        elif p * q <> key.Modulus then
            Error RsaKeyFault.ModulusIsNotProduct
        elif p.IsOne || q.IsOne then
            Error RsaKeyFault.PrimeIsOne
        else

        // Above 0 from here on, because the modulus is not 0 and neither prime is 1.
        let pLess1 = p - BigInteger.One
        let qLess1 = q - BigInteger.One

        let leastCommonMultiple =
            pLess1 / BigInteger.GreatestCommonDivisor (pLess1, qLess1) * qLess1

        if not (priv.Exponent * key.PublicExponent % leastCommonMultiple).IsOne then
            Error RsaKeyFault.ExponentsAreNotInverse
        elif priv.Exponent % pLess1 <> priv.DP then
            Error RsaKeyFault.BadDP
        elif priv.Exponent % qLess1 <> priv.DQ then
            Error RsaKeyFault.BadDQ
        elif not (BigInteger.GreatestCommonDivisor (p, q)).IsOne then
            Error RsaKeyFault.PrimesNotCoprime
        elif priv.InverseQ >= p || not (priv.InverseQ * q % p).IsOne then
            Error RsaKeyFault.BadInverseQ
        else
            Ok ()

    /// What the shim's `QuickRsaCheck` finds wrong with a key none of whose numbers is negative, or with
    /// the first of the things wrong with it in the order the shim looks for them. It does not look at
    /// whether the primes are prime.
    let check (key : RsaKey) : Result<unit, RsaKeyFault> =
        if key.Modulus.IsZero then
            Error RsaKeyFault.OutOfRange
        elif bits key > maxBits then
            Error RsaKeyFault.ModulusTooLarge
        elif key.PublicExponent.IsOne || key.PublicExponent.IsEven then
            Error RsaKeyFault.BadPublicExponent
        else

        match key.Private with
        | None -> Ok ()
        | Some priv -> checkPrivate key priv

    /// `i^e mod n`, where the key's modulus is `n` and its public exponent `e`. `None` if OpenSSL will not do
    /// it: `i` is not below the modulus, or the key is one that `check` passes and OpenSSL does not use.
    let publicOperation (key : RsaKey) (i : BigInteger) : BigInteger option =
        // `OPENSSL_RSA_SMALL_MODULUS_BITS` and `OPENSSL_RSA_MAX_PUBEXP_BITS`.
        let exponentIsTooLarge = bits key > 3072 && key.PublicExponent.GetBitLength () > 64L

        if
            i >= key.Modulus
            || key.Modulus.IsEven
            || key.PublicExponent >= key.Modulus
            || exponentIsTooLarge
        then
            None
        else
            Some (BigInteger.ModPow (i, key.PublicExponent, key.Modulus))

    /// Whether `p`, which must be odd and above 1, passes the strong test for a prime to the base 2.
    let private isProbablyPrime (p : BigInteger) : bool =
        let pLess1 = p - BigInteger.One

        let rec split (odd : BigInteger) (twos : int) : BigInteger * int =
            if odd.IsEven then
                split (odd / BigInteger 2) (twos + 1)
            else
                odd, twos

        let odd, twos = split pLess1 0

        let rec isMinusOneWithin (squarings : int) (x : BigInteger) : bool =
            x = pLess1
            || (squarings > 1
                && isMinusOneWithin (squarings - 1) (BigInteger.ModPow (x, BigInteger 2, p)))

        let x = BigInteger.ModPow (BigInteger 2, odd, p)
        x.IsOne || isMinusOneWithin twos x

    /// `i^d mod n`, where the key's modulus is `n` and its private exponent `d`. The key must be private and
    /// pass `check`, and `i` must be below the modulus. `None` for a key on which OpenSSL fails or its answer
    /// is not that number: the modulus is even, or a factor of it is not prime, which `check` does not look
    /// at.
    let privateOperation (key : RsaKey) (i : BigInteger) : BigInteger option =
        match key.Private with
        | None -> failwith "RsaKey.privateOperation: the key has no private half."
        | Some priv ->

        if key.Modulus.IsEven then
            None
        // OpenSSL multiplies by a random number first and divides by it after, which gives another answer
        // each time if a factor is not prime.
        elif not (isProbablyPrime priv.P) || not (isProbablyPrime priv.Q) then
            None
        else

        // By the Chinese remainder theorem, for speed.
        let p = BigInteger.ModPow (i, priv.DP, priv.P)
        let q = BigInteger.ModPow (i, priv.DQ, priv.Q)
        let difference = (p - q) * priv.InverseQ % priv.P

        let difference =
            if difference.Sign < 0 then
                difference + priv.P
            else
                difference

        Some (q + difference * priv.Q)

    /// The `AlgorithmIdentifier` for `rsaEncryption`, 1.2.840.113549.1.1.1, whose parameters are NULL.
    let private algorithm : byte[] =
        Convert.FromHexString "300D06092A864886F70D0101010500"

    /// The key's public half as a `SubjectPublicKeyInfo` (RFC 5280) in DER.
    let toSubjectPublicKeyInfo (key : RsaKey) : byte[] =
        Der.sequence
            [
                algorithm
                Der.bitString (Der.sequence [ Der.integer key.Modulus ; Der.integer key.PublicExponent ])
            ]

    let private pkcs8 (numbers : BigInteger list) : byte[] =
        Der.sequence
            [
                Der.integer BigInteger.Zero
                algorithm
                // Both this and the outer structure have a version, and it is 0.
                BigInteger.Zero :: numbers
                |> List.map Der.integer
                |> Der.sequence
                |> Der.value Der.OctetStringTag
            ]

    /// The key as a PKCS#8 `PrivateKeyInfo` (RFC 5208) in DER, with no attributes.
    ///
    /// For a public key this is not a valid one: it leaves out the numbers there are not, as OpenSSL 1.1.1
    /// does.
    let toPkcs8 (key : RsaKey) : byte[] =
        match key.Private with
        | None -> pkcs8 [ key.Modulus ; key.PublicExponent ]
        | Some priv ->
            pkcs8
                [
                    key.Modulus
                    key.PublicExponent
                    priv.Exponent
                    priv.P
                    priv.Q
                    priv.DP
                    priv.DQ
                    priv.InverseQ
                ]

    /// The INTEGERs that make up the whole of the SEQUENCE that `bytes` starts with.
    let private tryReadIntegers (bytes : ReadOnlyMemory<byte>) : BigInteger list option =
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

    /// `key`, if `write` gives `bytes` for it and none of its numbers is negative.
    let private ifWrittenAs (write : RsaKey -> byte[]) (bytes : byte[]) (key : RsaKey) : RsaKey option =
        let numbers =
            [
                key.Modulus
                key.PublicExponent
                match key.Private with
                | None -> ()
                | Some priv ->
                    priv.Exponent
                    priv.P
                    priv.Q
                    priv.DP
                    priv.DQ
                    priv.InverseQ
            ]

        if
            numbers |> List.forall (fun i -> i.Sign >= 0)
            && bytes.AsSpan().SequenceEqual (ReadOnlySpan<byte> (write key))
        then
            Some key
        else
            None

    /// The key that `toSubjectPublicKeyInfo` writes as `bytes`. `None` if there is none, although other
    /// readers may accept other encodings. The key is not checked.
    let tryOfSubjectPublicKeyInfo (bytes : byte[]) : RsaKey option =
        Der.tryRead Der.SequenceTag (ReadOnlyMemory<byte> bytes)
        |> Option.bind (fst >> Der.tryRead Der.SequenceTag)
        |> Option.bind (snd >> Der.tryRead Der.BitStringTag)
        // Past the count of unused bits.
        |> Option.bind (fun (bits, _) ->
            if bits.IsEmpty then
                None
            else
                tryReadIntegers (bits.Slice 1)
        )
        |> Option.bind (fun numbers ->
            match numbers with
            | [ modulus ; exponent ] ->
                Some
                    {
                        Modulus = modulus
                        PublicExponent = exponent
                        Private = None
                    }
            | _ -> None
        )
        |> Option.bind (ifWrittenAs toSubjectPublicKeyInfo bytes)

    /// The private key that `toPkcs8` writes as `bytes`. `None` if there is none, although other readers may
    /// accept other encodings. The key is not checked.
    let tryOfPkcs8 (bytes : byte[]) : RsaKey option =
        Der.tryRead Der.SequenceTag (ReadOnlyMemory<byte> bytes)
        |> Option.bind (fst >> Der.tryReadInteger)
        |> Option.bind (snd >> Der.tryRead Der.SequenceTag)
        |> Option.bind (snd >> Der.tryRead Der.OctetStringTag)
        |> Option.bind (fst >> tryReadIntegers)
        |> Option.bind (fun numbers ->
            match numbers with
            | [ _ ; modulus ; publicExponent ; exponent ; p ; q ; dp ; dq ; inverseQ ] ->
                Some
                    {
                        Modulus = modulus
                        PublicExponent = publicExponent
                        Private =
                            Some
                                {
                                    Exponent = exponent
                                    P = p
                                    Q = q
                                    DP = dp
                                    DQ = dq
                                    InverseQ = inverseQ
                                }
                    }
            | _ -> None
        )
        |> Option.bind (ifWrittenAs toPkcs8 bytes)
