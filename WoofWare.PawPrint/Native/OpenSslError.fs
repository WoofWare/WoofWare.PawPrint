namespace WoofWare.PawPrint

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
    | InvalidRsaKey of RsaKeyFault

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
            OpenSslError.InvalidRsaKey RsaKeyFault.OutOfRange
            OpenSslError.InvalidRsaKey RsaKeyFault.ModulusTooLarge
            OpenSslError.InvalidRsaKey RsaKeyFault.BadPublicExponent
            OpenSslError.InvalidRsaKey RsaKeyFault.ModulusIsNotProduct
            OpenSslError.InvalidRsaKey RsaKeyFault.PrimeIsOne
            OpenSslError.InvalidRsaKey RsaKeyFault.ExponentsAreNotInverse
            OpenSslError.InvalidRsaKey RsaKeyFault.BadDP
            OpenSslError.InvalidRsaKey RsaKeyFault.BadDQ
            OpenSslError.InvalidRsaKey RsaKeyFault.PrimesNotCoprime
            OpenSslError.InvalidRsaKey RsaKeyFault.BadInverseQ
        ]

    /// The code and text of an error in an RSA key, the text without the code.
    let private rsaKeyReport (version : OpenSslVersion) (fault : RsaKeyFault) : uint32 * string =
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
        | RsaKeyFault.OutOfRange -> evp 0x72u "decode error"
        | RsaKeyFault.ModulusTooLarge -> rsa 0x69u "modulus too large"
        | RsaKeyFault.BadPublicExponent -> rsa 0x65u "bad e value"
        | RsaKeyFault.ModulusIsNotProduct -> rsa 0x7Fu "n does not equal p q"
        | RsaKeyFault.PrimeIsOne -> bignum 0x67u "BN_div" 0x6Bu "div by zero"
        | RsaKeyFault.ExponentsAreNotInverse -> rsa 0x7Bu "d e not congruent to 1"
        | RsaKeyFault.BadDP -> rsa 0x7Cu "dmp1 not congruent to d"
        | RsaKeyFault.BadDQ -> rsa 0x7Du "dmq1 not congruent to d"
        | RsaKeyFault.PrimesNotCoprime -> bignum 0x6Cu "BN_mod_inverse" 0x6Eu "no inverse"
        | RsaKeyFault.BadInverseQ -> rsa 0x7Eu "iqmp not inverse of q"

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
