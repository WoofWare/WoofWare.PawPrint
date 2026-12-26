namespace WoofWare.PawPrint

/// Why a hash cannot be signed with an elliptic curve key.
[<RequireQualifiedAccess>]
type EcdsaSigningFailure =
    /// There is less room for the signature than the longest needs, whatever this one would.
    | BufferTooSmall
    | NoPrivateKey

/// Why two elliptic curve keys have no secret in common.
[<RequireQualifiedAccess>]
type EcAgreementFailure =
    | DifferentCurves
    | NoPrivateKey

/// A failure that OpenSSL puts in its error queue. Only one that real .NET has been seen to report is a
/// case.
[<RequireQualifiedAccess>]
type OpenSslError =
    /// `EVP_CIPHER_CTX_set_key_length`, given a length the cipher does not take.
    | InvalidCipherKeyLength
    /// An `OSSL_PARAM` whose data is a null pointer.
    | PassedNullParameter
    /// `EVP_KDF_derive` for HKDF, asked for no output. OpenSSL calls that a bad key length.
    | HkdfNoOutput
    /// `EVP_KDF_derive` for HKDF's extraction, asked for an output that is not the digest's length.
    | HkdfWrongOutputLength
    /// The shim's check of an RSA key it has decoded.
    | InvalidRsaKey of OpenSslRsaKeyFault
    /// `EVP_PKEY_sign` for RSA, or the shim's check before it.
    | RsaSigning of OpenSslRsaSigningFailure
    /// `EVP_PKEY_encrypt` for RSA.
    | RsaEncryption of OpenSslRsaEncryptionFailure
    /// `EVP_PKEY_decrypt` for RSA, or the shim's check before it.
    | RsaDecryption of OpenSslRsaDecryptionFailure
    /// An elliptic curve key with numbers that cannot be its own.
    | InvalidEcKey of EcKeyFault
    /// A hash that cannot be signed with an elliptic curve key.
    | EcdsaSigning of EcdsaSigningFailure
    /// Two elliptic curve keys without a secret in common.
    | EcAgreement of EcAgreementFailure

/// What a guest can learn of an `OpenSslError`.
type OpenSslErrorReport =
    {
        /// The number `ERR_peek_last_error` gives.
        Code : uint32
        /// What `ERR_error_string_n` makes of that number.
        Text : string
    }

/// What one thread's OpenSSL error queue ends with. A thread whose queue is empty has none.
[<RequireQualifiedAccess>]
type OpenSslLastError =
    | Error of OpenSslErrorReport
    /// Nothing is known of the queue since a call to this entry point.
    | NotModelled of entryPoint : string

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module OpenSslError =
    let all : OpenSslError list =
        [
            OpenSslError.InvalidCipherKeyLength
            OpenSslError.PassedNullParameter
            OpenSslError.HkdfNoOutput
            OpenSslError.HkdfWrongOutputLength
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.OutOfRange)
            OpenSslError.InvalidRsaKey OpenSslRsaKeyFault.ModulusTooLarge
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.BadPublicExponent)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.ModulusIsNotProduct)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.PrimeIsOne)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.ExponentsAreNotInverse)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.BadDP)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.BadDQ)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.PrimesNotCoprime)
            OpenSslError.InvalidRsaKey (OpenSslRsaKeyFault.Numbers RsaKeyFault.BadInverseQ)
            OpenSslError.RsaSigning OpenSslRsaSigningFailure.NoPrivateKey
            OpenSslError.RsaSigning OpenSslRsaSigningFailure.WrongHashLength
            OpenSslError.RsaSigning (OpenSslRsaSigningFailure.KeyTooSmall RsaSignatureScheme.Pkcs1)
            OpenSslError.RsaSigning (OpenSslRsaSigningFailure.KeyTooSmall RsaSignatureScheme.Pss)
            OpenSslError.RsaEncryption OpenSslRsaEncryptionFailure.BadPublicExponent
            OpenSslError.RsaEncryption OpenSslRsaEncryptionFailure.EvenModulus
            OpenSslError.InvalidEcKey EcKeyFault.PointNotOnCurve
            OpenSslError.InvalidEcKey EcKeyFault.CoordinatesNotReduced
            OpenSslError.InvalidEcKey EcKeyFault.PrivateNumberOutOfRange
            OpenSslError.InvalidEcKey EcKeyFault.PrivateNumberNotOfPoint
            OpenSslError.InvalidEcKey EcKeyFault.PointAtInfinity
            OpenSslError.EcdsaSigning EcdsaSigningFailure.BufferTooSmall
            OpenSslError.EcdsaSigning EcdsaSigningFailure.NoPrivateKey
            OpenSslError.EcAgreement EcAgreementFailure.DifferentCurves
            OpenSslError.EcAgreement EcAgreementFailure.NoPrivateKey
            for padding in [ RsaEncryptionPadding.Pkcs1 ; RsaEncryptionPadding.Oaep ] do
                OpenSslError.RsaEncryption (OpenSslRsaEncryptionFailure.MessageTooLong padding)
                OpenSslError.RsaDecryption (OpenSslRsaDecryptionFailure.NoPrivateKey padding)
                OpenSslError.RsaDecryption (OpenSslRsaDecryptionFailure.CiphertextTooLarge padding)
                OpenSslError.RsaDecryption (OpenSslRsaDecryptionFailure.EvenModulus padding)
                OpenSslError.RsaDecryption (OpenSslRsaDecryptionFailure.BadPadding padding)
        ]

    /// The code and text of an error in an RSA key, the text without the code.
    let private rsaKeyReport (version : OpenSslVersion) (fault : OpenSslRsaKeyFault) : uint32 * string =
        // On 1.1.1 the shim reports an error of its own under a function numbered 0, whose name OpenSSL gives
        // as the library's.
        let evp, rsa, bignum =
            match version with
            | OpenSslVersion.V1_1_1w ->
                (fun reason text ->
                    0x06000000u + reason, $"digital envelope routines:digital envelope routines:%s{text}"
                ),
                (fun reason text -> 0x04000000u + reason, $"rsa routines:rsa routines:%s{text}"),
                (fun reason name number text ->
                    0x03000000u + (number <<< 12) + reason, $"bignum routines:%s{name}:%s{text}"
                )
            | OpenSslVersion.V3_0_2
            | OpenSslVersion.V3_0_22
            | OpenSslVersion.V3_5_10
            | OpenSslVersion.V3_6_5 ->
                (fun reason text -> 0x03000000u + reason, $"digital envelope routines::%s{text}"),
                (fun reason text -> 0x02000000u + reason, $"rsa routines::%s{text}"),
                (fun reason _ _ text -> 0x01800000u + reason, $"bignum routines::%s{text}")

        match fault with
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.OutOfRange -> evp 0x72u "decode error"
        | OpenSslRsaKeyFault.ModulusTooLarge -> rsa 0x69u "modulus too large"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.BadPublicExponent -> rsa 0x65u "bad e value"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.ModulusIsNotProduct -> rsa 0x7Fu "n does not equal p q"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.PrimeIsOne -> bignum 0x67u "BN_div" 0x6Bu "div by zero"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.ExponentsAreNotInverse -> rsa 0x7Bu "d e not congruent to 1"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.BadDP -> rsa 0x7Cu "dmp1 not congruent to d"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.BadDQ -> rsa 0x7Du "dmq1 not congruent to d"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.PrimesNotCoprime -> bignum 0x6Cu "BN_mod_inverse" 0x6Eu "no inverse"
        | OpenSslRsaKeyFault.Numbers RsaKeyFault.BadInverseQ -> rsa 0x7Eu "iqmp not inverse of q"

    /// The code and text of a failure to sign, the text without the code.
    let private rsaSigningReport (version : OpenSslVersion) (failure : OpenSslRsaSigningFailure) : uint32 * string =
        match version with
        | OpenSslVersion.V1_1_1w ->
            match failure with
            // The shim's own, under a function that OpenSSL has no name for.
            | OpenSslRsaSigningFailure.NoPrivateKey -> 0x04084093u, "rsa routines::value missing"
            | OpenSslRsaSigningFailure.WrongHashLength ->
                0x0408E08Fu, "rsa routines:pkey_rsa_sign:invalid digest length"
            | OpenSslRsaSigningFailure.KeyTooSmall RsaSignatureScheme.Pkcs1 ->
                0x04075070u, "rsa routines:RSA_sign:digest too big for rsa key"
            | OpenSslRsaSigningFailure.KeyTooSmall RsaSignatureScheme.Pss ->
                0x0409806Eu, "rsa routines:RSA_padding_add_PKCS1_PSS_mgf1:data too large for key size"
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22 ->
            match failure with
            | OpenSslRsaSigningFailure.WrongHashLength -> 0x1C8000A6u, "Provider routines::invalid digest length"
            | OpenSslRsaSigningFailure.NoPrivateKey
            | OpenSslRsaSigningFailure.KeyTooSmall _ -> 0x1C880004u, "Provider routines::RSA lib"
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> 0x030000EAu, "digital envelope routines::provider signature failure"

    /// The code and text of a failure to encrypt, the text without the code.
    let private rsaEncryptionReport
        (version : OpenSslVersion)
        (failure : OpenSslRsaEncryptionFailure)
        : uint32 * string
        =
        match version with
        | OpenSslVersion.V1_1_1w ->
            match failure with
            | OpenSslRsaEncryptionFailure.BadPublicExponent ->
                0x04068065u, "rsa routines:rsa_ossl_public_encrypt:bad e value"
            | OpenSslRsaEncryptionFailure.MessageTooLong RsaEncryptionPadding.Pkcs1 ->
                0x0406D06Eu, "rsa routines:RSA_padding_add_PKCS1_type_2:data too large for key size"
            | OpenSslRsaEncryptionFailure.MessageTooLong RsaEncryptionPadding.Oaep ->
                0x0409A06Eu, "rsa routines:RSA_padding_add_PKCS1_OAEP_mgf1:data too large for key size"
            | OpenSslRsaEncryptionFailure.EvenModulus -> 0x0306E06Cu, "bignum routines:BN_mod_inverse:no inverse"
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 ->
            match failure with
            | OpenSslRsaEncryptionFailure.BadPublicExponent -> 0x02000065u, "rsa routines::bad e value"
            | OpenSslRsaEncryptionFailure.MessageTooLong _ -> 0x0200006Eu, "rsa routines::data too large for key size"
            | OpenSslRsaEncryptionFailure.EvenModulus -> 0x0180006Cu, "bignum routines::no inverse"

    /// The code and text of a failure to decrypt, the text without the code. `None` if `version` has not been
    /// seen to report it.
    let private rsaDecryptionReport
        (version : OpenSslVersion)
        (failure : OpenSslRsaDecryptionFailure)
        : (uint32 * string) option
        =
        match version with
        | OpenSslVersion.V1_1_1w ->
            match failure with
            | OpenSslRsaDecryptionFailure.NoPrivateKey _ -> Some (0x04084093u, "rsa routines::value missing")
            | OpenSslRsaDecryptionFailure.CiphertextTooLarge _ ->
                Some (0x04065084u, "rsa routines:rsa_ossl_private_decrypt:data too large for modulus")
            // The shim has looked for the private key first.
            | OpenSslRsaDecryptionFailure.EvenModulus _ -> None
            | OpenSslRsaDecryptionFailure.BadPadding RsaEncryptionPadding.Pkcs1 ->
                Some (0x04065072u, "rsa routines:rsa_ossl_private_decrypt:padding check failed")
            | OpenSslRsaDecryptionFailure.BadPadding RsaEncryptionPadding.Oaep ->
                Some (0x04099079u, "rsa routines:RSA_padding_check_PKCS1_OAEP_mgf1:oaep decoding error")
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 ->
            match failure with
            | OpenSslRsaDecryptionFailure.NoPrivateKey RsaEncryptionPadding.Pkcs1 ->
                Some (0x020000B3u, "rsa routines::missing private key")
            | OpenSslRsaDecryptionFailure.CiphertextTooLarge RsaEncryptionPadding.Pkcs1 ->
                Some (0x02000084u, "rsa routines::data too large for modulus")
            | OpenSslRsaDecryptionFailure.EvenModulus RsaEncryptionPadding.Pkcs1 ->
                Some (0x0180006Cu, "bignum routines::no inverse")
            | OpenSslRsaDecryptionFailure.BadPadding RsaEncryptionPadding.Pkcs1 ->
                Some (0x02000072u, "rsa routines::padding check failed")
            | OpenSslRsaDecryptionFailure.NoPrivateKey RsaEncryptionPadding.Oaep
            | OpenSslRsaDecryptionFailure.CiphertextTooLarge RsaEncryptionPadding.Oaep
            | OpenSslRsaDecryptionFailure.EvenModulus RsaEncryptionPadding.Oaep ->
                Some (0x1C8000A2u, "Provider routines::failed to decrypt")
            | OpenSslRsaDecryptionFailure.BadPadding RsaEncryptionPadding.Oaep ->
                Some (0x02000079u, "rsa routines::oaep decoding error")

    /// The code and text of a failure to sign with an elliptic curve key, the text without the code. `None` where
    /// OpenSSL fails without a word.
    let private ecdsaSigningReport
        (version : OpenSslVersion)
        (failure : EcdsaSigningFailure)
        : (uint32 * string) option
        =
        match version with
        | OpenSslVersion.V1_1_1w ->
            match failure with
            | EcdsaSigningFailure.BufferTooSmall ->
                Some (0x100DA064u, "elliptic curve routines:pkey_ec_sign:buffer too small")
            | EcdsaSigningFailure.NoPrivateKey ->
                Some (0x100F907Du, "elliptic curve routines:ossl_ecdsa_sign_sig:missing private key")
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22 ->
            match failure with
            | EcdsaSigningFailure.BufferTooSmall -> None
            | EcdsaSigningFailure.NoPrivateKey -> Some (0x0800007Du, "elliptic curve routines::missing private key")
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 -> Some (0x030000EAu, "digital envelope routines::provider signature failure")

    /// The code and text of a failure to agree on a secret, the text without the code.
    let private ecAgreementReport (version : OpenSslVersion) (failure : EcAgreementFailure) : uint32 * string =
        match version with
        | OpenSslVersion.V1_1_1w ->
            match failure with
            | EcAgreementFailure.DifferentCurves ->
                0x0609B099u, "digital envelope routines:EVP_PKEY_derive_set_peer:different parameters"
            | EcAgreementFailure.NoPrivateKey ->
                0x1010107Du, "elliptic curve routines:ecdh_simple_compute_key:missing private key"
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 ->
            match failure with
            | EcAgreementFailure.DifferentCurves -> 0x1C8000CBu, "Provider routines::mismatching domain parameters"
            | EcAgreementFailure.NoPrivateKey -> 0x0800007Du, "elliptic curve routines::missing private key"

    /// The code and text of an error in an elliptic curve key, the text without the code.
    let private ecKeyReport (version : OpenSslVersion) (fault : EcKeyFault) : uint32 * string =
        match version with
        | OpenSslVersion.V1_1_1w ->
            match fault with
            | EcKeyFault.PointNotOnCurve ->
                0x1012606Bu, "elliptic curve routines:EC_POINT_set_affine_coordinates:point is not on curve"
            | EcKeyFault.CoordinatesNotReduced ->
                0x100E5092u, "elliptic curve routines:EC_KEY_set_public_key_affine_coordinates:coordinates out of range"
            | EcKeyFault.PrivateNumberOutOfRange ->
                0x10102082u, "elliptic curve routines:ec_key_simple_check_key:wrong order"
            | EcKeyFault.PrivateNumberNotOfPoint ->
                0x1010207Bu, "elliptic curve routines:ec_key_simple_check_key:invalid private key"
            | EcKeyFault.PointAtInfinity ->
                0x1010206Au, "elliptic curve routines:ec_key_simple_check_key:point at infinity"
        | OpenSslVersion.V3_0_2
        | OpenSslVersion.V3_0_22
        | OpenSslVersion.V3_5_10
        | OpenSslVersion.V3_6_5 ->
            match fault with
            | EcKeyFault.PointNotOnCurve -> 0x0800006Bu, "elliptic curve routines::point is not on curve"
            | EcKeyFault.CoordinatesNotReduced -> 0x08000092u, "elliptic curve routines::coordinates out of range"
            | EcKeyFault.PrivateNumberOutOfRange
            | EcKeyFault.PrivateNumberNotOfPoint -> 0x0800007Bu, "elliptic curve routines::invalid private key"
            | EcKeyFault.PointAtInfinity -> 0x0800006Au, "elliptic curve routines::point at infinity"

    /// How `version` reports `error`, or `None` if it has not been seen to.
    let tryReport (version : OpenSslVersion) (error : OpenSslError) : OpenSslErrorReport option =
        // The version decides how the parts are packed into the code, and only 1.1.1 names the function.
        let report (code : uint32) (rest : string) : OpenSslErrorReport option =
            Some
                {
                    Code = code
                    Text = $"error:%08X{code}:%s{rest}"
                }

        match error, version with
        | OpenSslError.InvalidCipherKeyLength, OpenSslVersion.V1_1_1w ->
            report 0x0607A082u "digital envelope routines:EVP_CIPHER_CTX_set_key_length:invalid key length"
        | OpenSslError.InvalidCipherKeyLength,
          (OpenSslVersion.V3_0_2 | OpenSslVersion.V3_0_22 | OpenSslVersion.V3_5_10 | OpenSslVersion.V3_6_5) ->
            report 0x03000082u "digital envelope routines::invalid key length"
        | OpenSslError.PassedNullParameter, (OpenSslVersion.V3_5_10 | OpenSslVersion.V3_6_5) ->
            report 0x078C0102u "common libcrypto routines::passed a null parameter"
        | OpenSslError.PassedNullParameter, (OpenSslVersion.V1_1_1w | OpenSslVersion.V3_0_2 | OpenSslVersion.V3_0_22) ->
            None
        | OpenSslError.HkdfNoOutput,
          (OpenSslVersion.V3_0_2 | OpenSslVersion.V3_0_22 | OpenSslVersion.V3_5_10 | OpenSslVersion.V3_6_5) ->
            report 0x1C800069u "Provider routines::invalid key length"
        | OpenSslError.HkdfWrongOutputLength,
          (OpenSslVersion.V3_0_2 | OpenSslVersion.V3_0_22 | OpenSslVersion.V3_5_10 | OpenSslVersion.V3_6_5) ->
            report 0x1C80008Bu "Provider routines::wrong output buffer size"
        | (OpenSslError.HkdfNoOutput | OpenSslError.HkdfWrongOutputLength), OpenSslVersion.V1_1_1w -> None
        | OpenSslError.InvalidRsaKey fault, version -> rsaKeyReport version fault ||> report
        | OpenSslError.RsaSigning failure, version -> rsaSigningReport version failure ||> report
        | OpenSslError.RsaEncryption failure, version -> rsaEncryptionReport version failure ||> report
        | OpenSslError.InvalidEcKey fault, version -> ecKeyReport version fault ||> report
        | OpenSslError.EcAgreement failure, version -> ecAgreementReport version failure ||> report
        | OpenSslError.EcdsaSigning failure, version -> ecdsaSigningReport version failure |> Option.bind ((<||) report)
        | OpenSslError.RsaDecryption failure, version ->
            rsaDecryptionReport version failure |> Option.bind ((<||) report)

    /// How `version` reports `error`. Throws if it has not been seen to.
    let report (version : OpenSslVersion) (error : OpenSslError) : OpenSslErrorReport =
        match tryReport version error with
        | Some report -> report
        | None ->
            failwith
                $"PawPrint has not measured what error OpenSSL %O{version} reports for %O{error}, so it cannot say what the guest would see."

    /// The report on `version` whose code is `code`, if it is one that `tryReport` gives.
    let ofCode (version : OpenSslVersion) (code : uint64) : OpenSslErrorReport option =
        all
        |> List.tryPick (fun error ->
            tryReport version error
            |> Option.filter (fun report -> uint64<uint32> report.Code = code)
        )
