# RSA and elliptic curves behind System.Security.Cryptography

Status: decisions D and E were made on 2026-12-24, and the stages below follow them.

This is stage 10 of `docs/plans/2026-12-22-crypto-primitives.md`,
whose decisions stand: every algorithm is written in F# here, an OpenSSL version is accepted only once it has been
measured, and randomised operations draw on the simulated kernel's randomness.

*Read* means read from dotnet/runtime at the .NET 10 commit `flake.nix` pins. *Measured* means run on 2026-12-23 with
real .NET 10 on linux-arm64, over each OpenSSL that `OpenSslVersion` names, with one 2048-bit RSA key and one P-256 key.

## What is different about these

**They fail in ordinary use.** A digest or a cipher does not fail for a caller that goes through CoreLib. A decryption
with the wrong key does, and so does importing a damaged one. CoreLib then asks the shim for OpenSSL's error
(`CryptoNative_ErrGetExceptionError`, `CryptoNative_ErrErrorStringN`), and throws a `CryptographicException` whose
message and `HResult` are that error. The run stops at a failure that PawPrint has no measurement of.

**RSA takes and gives keys as DER.** CoreLib writes an RSA key's parameters as PKCS#8 or SubjectPublicKeyInfo and hands
the bytes to `CryptoNative_DecodePkcs8PrivateKey` or `CryptoNative_DecodeSubjectPublicKeyInfo`; an export is the reverse
(*read*). So those natives need a DER reader and writer before any arithmetic.

**Elliptic-curve keys do not.** CoreLib reads and writes their DER for itself, and gives the natives numbers:
`CryptoNative_EcKeyCreateByKeyParameters` makes an `EC_KEY` from a curve's name and the coordinates, and
`CryptoNative_GetECKeyParameters` answers with `BIGNUM`s, which CoreLib then reads with `CryptoNative_BigNumToBinary`
(*read*). So these need tables of `EC_KEY`s and `BIGNUM`s.

**Some answers are random.** Key generation, encryption padding, PSS salts and ECDSA nonces. No recorded output can
check these, so they are tested by whether real .NET accepts what PawPrint made, and the reverse.

## What was measured

Everything that is a function of its input agreed on all five versions: the PKCS#1 signature, both exports of the key,
and the ECDH secret. So did which keys and ciphertexts are rejected. What differs is the error:

| Failure | 1.1.1w | 3.0.2 and 3.0.22 | 3.5.10 and 3.6.5 |
|---|---|---|---|
| Decrypt, bad PKCS#1 padding | `04065072` | `02000072` | `02000072` |
| Decrypt, bad OAEP padding | `04099079` | `02000079` | `02000079` |
| Decrypt, input above the modulus (OAEP) | `04065084` | `1C8000A2` | `1C8000A2` |
| Import, `d` does not match `e` | `0400007B` | `0200007B` | `0200007B` |
| Sign without a private key | `04084093` | `1C880004` | `030000EA` |
| Import, point not on the curve | `1012606B` | `0800006B` | `0800006B` |

The text follows from the code: `error:02000072:rsa routines::padding check failed`. A signature that does not verify is
not an error: it answers false.

* The generated RSA keys, one of 512 bits and one of 1024 on each version, had the exponent 65537, exactly the bits
  asked for, and `p > q`.
* All 16 curves tried exist on all five versions, from the NIST ones to `secp160r1`, `brainpoolP512r1` and `sect571r1`.
* Two ECDSA signatures of one hash differ on every version, so the nonce is random.

Timed in .NET's `BigInteger` on a busy laptop: a 2048-bit private operation takes about 10 ms, a 4096-bit one 100 ms,
generating a 2048-bit key about 1 second, and a P-256 scalar multiplication under 10 ms. That is fast enough, and it is
in the host, not in the guest's IL.

## Decisions

### Decision D: what a failure gives

Patrick chose the first of these.

1. **The error real .NET gives, from a table of the ones measured (chosen).** Each failure PawPrint detects is a
   case of a union, and a function gives its code and text for each `OpenSslVersion`. A failure not in the table stops
   the run by name. A guest that catches a failed decryption then behaves, message and `HResult` included, as it would
   on that machine.
2. **Stop at every failure by name.** Much less to measure, but a guest that tries a wrong key and catches the
   exception cannot run.
3. **Throw a `CryptographicException` with no message.** `CreateOpenSslCryptographicException` does that when the error
   queue is empty. No real machine answers any of the failures above so, which makes it the kind of divergence this
   project exists to avoid.

Two refusals that exist today become exceptions with it. The one-shot triple DES methods given a 16-byte key report
`0607A082` on 1.1.1w and `03000082` on the others. HKDF with an `info` that is too long reports no error at all, so there
the exception with no message is the right one (*measured*).

### Decision E: which curves

Patrick chose the first of these.

1. **P-256, P-384 and P-521, and the rest refused by name (chosen).** They are the ones TLS and JSON web tokens use,
   and they share one form of the curve equation, with `a = -3`.
2. **Every prime curve OpenSSL has**, adding the Brainpool, `secp` and SM2 ones. The arithmetic is the same but for `a`,
   and each needs its constants and its own tests.
3. **Every curve**, which adds arithmetic over binary fields for the `sect` ones, used by nothing else.

Starting with 1 does not make 2 harder: a curve is a record of its constants.

## Not a decision, but worth knowing

* **`BigInteger`, not limbs written here.** Poly1305 uses it already. It is managed code that reads nothing from the host.
* **Generated keys are not the ones OpenSSL would generate from the same randomness.** They have the properties measured
  above and come from the kernel's randomness, so a run replays. Reproducing OpenSSL's search would tie PawPrint to one
  version's internals, for bytes that no guest can predict.
* **Timing is not modelled.** Blinding and constant-time arithmetic change no answer, so there is neither.

## Stages

One PR each.

1. **The error queue** (done). `CryptoNative_ErrGetExceptionError` and `CryptoNative_ErrErrorStringN`, and the two
   refusals above turned into the exceptions real .NET throws. Only the last error is kept, because CoreLib asks for no
   other here. A call says what it left in the queue only for a failure that was measured, and after any other call
   reading the queue is refused.
2. **RSA keys** (done). A table of `EVP_PKEY`s with reference counts, DER in both directions, and the shim's own check of
   an imported key (`QuickRsaCheck`), whose verdicts and order were the same on every version. Only the DER that .NET and
   OpenSSL write is read. OpenSSL reads more, such as a PKCS#8 with attributes, and that is refused by name.
3. **RSA signatures** (done), PKCS#1 and PSS. The signatures and the verdicts were the same on every version. A PSS
   signature may leave out zeros that it starts with, and a PKCS#1 one may not. Signing is refused by name for a key
   whose primes are not prime, which OpenSSL imports and then signs wrongly with.
4. **RSA encryption** (done), PKCS#1 and OAEP. The verdicts were the same on every version. A buffer smaller than the
   modulus is refused by name: CoreLib never passes one, and OpenSSL 3.0.2 writes past its end.
5. **RSA key generation** (done). From 2048 bits on, OpenSSL 3 makes keys by NIST SP 800-56B: it builds each prime round
   two smaller ones, and takes the private exponent modulo the least common multiple. 3.0.2 does not put the greater
   prime first. PawPrint does the same.
6. **EC keys**, in three PRs, because .NET 11's shim replaced the natives. First the **arithmetic** of the three curves
   (done). Then named curves, import, export and generation **on .NET 10** (done), over `EC_KEY`, `BIGNUM` and the
   `EVP_PKEY` that CoreLib wraps a key in, with `CryptoNative_ErrClearError`, which an import calls. Then the same **on
   .NET 11** (done), whose CoreLib has only the `EVP_PKEY`, from natives such as `CryptoNative_EvpPKeyCreateByEcParameters`.
   Over OpenSSL 3, .NET 11.0.0 does not check a private number against its public point, or its range, and .NET 11.0.1
   does (dotnet/runtime commit d1271ee33). PawPrint refuses by name what only the first would take. When the pin moves,
   measure what the check reports and model that instead.
7. **ECDSA** (done), then **ECDH** (done).

Not planned: explicitly parameterised curves, keys held by an OpenSSL engine or provider, DSA, the post-quantum
algorithms, KMAC, and X.509 certificates, which need all of this and a good deal more. Each stays refused by name.

## Tests

* **Deterministic answers against the host's**, over generated keys and messages: PKCS#1 signatures, decryption, exports
  and ECDH.
* **Randomised answers both ways round**: the host verifies or decrypts what PawPrint made, and PawPrint what the host
  made.
* **Failures against the measured table**, on each `OpenSslVersion`, from a guest that prints the exception's message and
  `HResult`.
* **Published vectors** for each primitive (Wycheproof's cover the damaged inputs).
