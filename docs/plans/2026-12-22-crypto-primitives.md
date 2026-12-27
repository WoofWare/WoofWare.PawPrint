# Implement the cryptographic primitives behind System.Security.Cryptography

Status: stages 1 to 7 and 9 are done, and of stage 8 AES in CBC, ECB, CFB and GCM, and 3DES. The decisions below
were Patrick's, made on 2026-12-22.

Measured 2026-12-22 on `origin/main` at `c61d09bb1`. *Read* means read from dotnet/runtime at the commits `flake.nix`
pins (v10.0.15 and v11.0.0). The shim's C was read from GitHub at those commits.

## What this is for

A guest that hashes, authenticates or encrypts should get real .NET's answer, computed by managed code from immutable
state, so that a run replays and can be forked at any step. SHA-256 (#1424) and `RandomNumberGenerator` (#2438) do.
Everything else in `System.Security.Cryptography` stops the run.

*Measured*, with `TestNativeDispatch`'s survey: on .NET 10's linux-x64 framework, 22 of the 375 entry points of
`libSystem.Security.Cryptography.Native.OpenSsl` have a handler, and on .NET 11's, 22 of 397. Nine of the 22 are digest
accessors whose handler only refuses by name (MD5, SHA-1, SHA-384, SHA-512, three SHA-3s and two SHAKEs). None of the
117 (.NET 10) or 131 (.NET 11) entry points of `libSystem.Security.Cryptography.Native.Apple` has one.

## What an answer depends on (read)

The shim (`src/native/libs/System.Security.Cryptography.Native`) loads whichever OpenSSL the machine has.
`opensslshim.h` sorts OpenSSL's functions into `REQUIRED_FUNCTION`, which every OpenSSL the shim loads must have, and
`LIGHTUP_FUNCTION`, which may be missing. That gives three groups:

1. **Every OpenSSL has it, and its output is a function of its input.** MD5, SHA-1, SHA-256, SHA-384 and SHA-512; HMAC;
   PBKDF2 (`PKCS5_PBKDF2_HMAC`); AES in CBC, ECB, CFB, GCM and CCM; 3DES.
2. **Whether it exists depends on the machine's OpenSSL.** HKDF, KBKDF and KMAC (`EVP_KDF_fetch`, `EVP_MAC_fetch`),
   ChaCha20-Poly1305, RC2, and the post-quantum algorithms. SHA-3 and SHAKE are in this group on .NET 10, but required on
   .NET 11. CoreLib asks before using these, and branches: `HKDF` falls back to its managed implementation over HMAC, and
   `SHA3_256.IsSupported` is false. DES and RC2 also depend on whether OpenSSL 3's `legacy` provider loads
   (`CryptoNative_RegisterLegacyAlgorithms`).
3. **Its output is not a function of its input.** Key generation, RSA-PSS and PKCS#1 encryption padding, and ECDSA and DSA
   nonces draw on randomness in ways OpenSSL does not specify.

MD5 is in the first group even on a FIPS system: the shim fetches it with the property query `-fips`, or on OpenSSL 1.x
sets `EVP_MD_CTX_FLAG_NON_FIPS_ALLOW`.

X.509 and TLS (`System.Net.Security`) are most of the remaining entry points. They are protocols and formats rather than
primitives, and are not part of this plan.

## Decisions

### Where the block handling of the Merkle-Damgård hashes lives

MD5, SHA-1 and SHA-2 differ in their compression function, chaining value, block size and the encoding of the length in
the padding. Carrying a part-filled block between updates, and the shape of the padding, are common to all of them.

1. **One module, parameterised by the compression function (chosen).** Each algorithm's module keeps its constants, its
   compression function and an opaque state type of its own, so a caller cannot continue one algorithm's state with
   another's.
2. **A self-contained module per algorithm.** Each can be read alone, and a mistake in one cannot reach another. It means
   four copies of the code where the off-by-one mistakes are.
3. **One module over a union of algorithms**, with one state type. It makes the state's chaining value a union too, whose
   cases must be kept in step with the algorithm.

A mistake in the shared module is caught by every algorithm's comparison with the host. Reverting to 2 is mechanical.

### How the shim's pointers are represented

A guest holds `EVP_MD*`, `EVP_MD_CTX*`, `HMAC_CTX*` and, later, `EVP_CIPHER_CTX*`, `EVP_PKEY*` and more. All it can do
with one is store it, compare it and pass it back.

1. **One `NativeIntSource` case over a union of the C types (chosen).** `OpenSslPointer` can be inspected, and only the
   shim and the debugger do so; a further C type is one more case of it.
2. **A `NativeIntSource` case per C type.** Each is then a line in every match over native integers, and each of those
   lines says the same thing as its neighbours.

### Decision A: where the implementations of the ciphers and the public-key algorithms come from

The hashes, HMAC and PBKDF2 are small, and follow SHA-256: F# in this repository, tested against the host. AES-GCM and
the public-key algorithms are a larger commitment.

1. **F# in this repository (chosen, for everything, until 2026-12-27).** Immutable state, no dependency, and the host as an oracle for
   every input. RSA needs only `BigInteger`; elliptic curves need field and point arithmetic for each curve family.
2. **A package of our own (since 2026-12-27)**, as `WoofWare.CorrectlyRoundedMath` is for `System.Math`. The same code,
   usable by others, at the cost of a release for each change. It was written here first, and
   `docs/plans/2026-12-26-deterministic-crypto-package.md` has how it was moved out.
3. **BouncyCastle.** Managed, and covers everything here. It becomes a dependency of a published package; its running
   states are mutable objects, which an interpreter state must copy at each step rather than hold; and where it chooses
   differently from OpenSSL, the choice is not ours to change.
4. **The host's own `System.Security.Cryptography`.** Rejected: it is native code, a running state cannot be copied for
   every algorithm, and what it supports depends on the host.

### Decision B: whether to model an OpenSSL version

Group 2 needs an answer to "which OpenSSL does this machine have?".

1. **OpenSSL as host data in `HostConfig` (chosen)**, as the C library is: a version, and whether the `legacy`
   provider loads. A guest can then be tested on a machine with OpenSSL 1.1 as well as one with 3.x. A version is accepted
   only once the real one has been measured, and any other is refused: what a version does is never inferred from a
   neighbouring one or from OpenSSL's documentation.
2. **Refuse all of group 2.** HKDF stays unusable, because its class constructor asks.

*Measured* on 2026-12-22 with real .NET 10.0.15 on linux-arm64, in Debian and Ubuntu containers with the distribution's
own OpenSSL package:

| | 1.1.1w | 3.0.2 | 3.0.22 | 3.5.10 | 3.6.5 |
|---|---|---|---|---|---|
| `SafeEvpPKeyHandle.OpenSslVersion` | `0x1010117f` | `0x30000020` | `0x30000160` | `0x305000a0` | `0x30600050` |
| SHA-3, SHAKE, HMAC over SHA-3 | yes | yes | yes | yes | yes |
| ChaCha20-Poly1305 | yes | yes | yes | yes | yes |
| HKDF runs in | managed code | OpenSSL | OpenSSL | OpenSSL | OpenSSL |
| KBKDF runs in | managed code | OpenSSL | OpenSSL | OpenSSL | OpenSSL |
| longest `info` HKDF takes, in bytes | no limit found | 2048 | 32768 | 32768 | no limit found |
| KMAC | no | yes | yes | yes | yes |
| `Shake256.Read` | throws | throws | throws | yes | yes |
| `EVP_MD_get_size` for SHAKE128 and SHAKE256 | 16, 32 | 16, 32 | 16, 32 | 0, 0 | 0, 0 |
| ML-KEM, ML-DSA, SLH-DSA | no | no | no | yes | yes |

Each algorithm gave the same output on every version that has it, for the one input tried. DES and RC2 worked on all
five, so none of these machines lacked the `legacy` provider.

### Decision C: what randomised operations return

They draw on the simulated kernel's randomness, as `CryptoNative_GetRandomBytes` does, and so replay from the kernel's
seed. If some library turns out to have a source of randomness that is not the kernel's, that source gets a seed of its
own in `KernelConfig`.

OpenSSL has none by default (*read*, in `providers/implementations/rands/seeding/rand_unix.c` at `openssl-3.5.0`): its
generator is seeded with `getrandom` or `getentropy`, or failing those from the random devices. A CPU instruction is a
source only in a build configured for it.

Any output that verifies is lawful, so PawPrint may draw in an order of its own. No output can be compared with the
host's; the oracle is that the host accepts PawPrint's signatures and ciphertexts, and PawPrint the host's.

## Stages

One PR each, unless a stage says otherwise.

1. **Factor the block handling out of `Sha256`.** No change in behaviour; `TestSha256` is unchanged.
2. **MD5.**
3. **SHA-1**, taking over #2435.
4. **SHA-384 and SHA-512**, which add 128-byte blocks and 64-bit words.
5. **Widen the pinned checkout** to the shim (`src/native/libs/System.Security.Cryptography.Native`) and the managed code
   that calls it, and settle from the C what the digest handlers refused only because it was out of reach. What the C
   screens is answered (`CryptoNative_EvpDigestOneShot` answers 0 for a negative length or a null pointer); what it hands
   to OpenSSL outside OpenSSL's documented contract stays refused.
6. **HMAC**, over every digest above: `CryptoNative_HmacCreate` and its family, with a registry of contexts like the
   digests'. .NET 11's shim calls OpenSSL's `EVP_MAC_*` functions where .NET 10's calls `HMAC_*`, so a call on which the
   two could differ, such as one with too short a buffer, is refused.
7. **PBKDF2**, over HMAC. Its cost is in the iterations, which run in the host and not in the guest's IL.
8. **AES** in CBC, ECB and CFB, then **AES-GCM**, then **AES-CCM**, then 3DES. CoreLib always pads for itself, so OpenSSL's own
   padding, which is on until turned off, is refused. So is an output buffer that partly overlaps the input, on which
   OpenSSL's versions differ.
9. **The OpenSSL version** (`KernelConfig.OpenSslVersion`, done), then SHA-3, SHAKE, HKDF, ChaCha20-Poly1305 and
   KBKDF (done).
10. **RSA, then elliptic curves.** `docs/plans/2026-12-23-public-key-crypto.md` is the plan.
11. **The Apple shim** for the same algorithms. A guest reaches it only on an emulated Darwin kernel, and the
    implementations are shared, so each part can follow its OpenSSL counterpart whenever a guest needs it.

## Tests

* **Each primitive against the host's**, over generated inputs and generated chunkings, with coverage bounds on the
  padding and carry cases, and the standard's published vectors.
* **Each algorithm through a guest on the pinned linux-x64 framework**, through every CoreLib path that reaches a
  different entry point.
