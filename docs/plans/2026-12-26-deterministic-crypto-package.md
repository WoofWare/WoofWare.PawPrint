# WoofWare.DeterministicCrypto: the cryptographic algorithms as a package of their own

Status: every stage is done, and PawPrint takes the package at 0.1.1. Patrick made the first two decisions below on
2026-12-26. What changed after the plan was agreed is under "What turned out otherwise".

`docs/plans/2026-12-22-crypto-primitives.md` and `docs/plans/2026-12-23-public-key-crypto.md` put the algorithms in
this repository, and noted that moving them out later would be mechanical. This is the plan for moving them out, as
`WoofWare.CorrectlyRoundedMath` was for `System.Math`.

## The split was tried

*Measured* on 2026-12-26 on `origin/main` at `8f541b500`, in a throwaway worktree, with a script that moved the code
and changed nothing in it but namespaces:

* 4,502 lines, in 27 files, build as a library that references nothing but .NET 8's base library and `FSharp.Core`
  6.0.1.
* `WoofWare.PawPrint` and `WoofWare.PawPrint.App` build against that library. Beyond the files divided below, the only
  edits on their side were an `open` in each of five files.
* The algorithms' own tests, about 4,300 lines, build without PawPrint. On macOS, in Release and in Debug, 301 passed
  and 21 were skipped, in 30 and 41 seconds. The skipped ones compare SHA-3 with the host's, which macOS lacks.

`TestHkdf`, `TestKbkdf`, `TestSha3`, `TestShake` and `TestRsaKeyGeneration` each hold tests of both sides, and have to
be divided. So do four source files: `AbstractMachineDomain.fs`, `EvpDigestRegistry.fs`, `HmacRegistry.fs` and
`EvpCipherRegistry.fs`. `TestAeadMessage` uses two internal functions, so the package needs an `InternalsVisibleTo`.

The guest tests were not run against the split. Stage 7 does that.

## What the package is

Pure functions over immutable values: a running hash or cipher is a value that can be kept, copied and continued
twice. Randomness is an argument. Nothing reads the host. It has:

* MD5, SHA-1, SHA-2, SHA-3 and SHAKE; HMAC, PBKDF2, HKDF and KBKDF;
* AES and triple DES in ECB, CBC and CFB; AES-GCM and ChaCha20-Poly1305;
* RSA keys, signatures, encryption and generation; ECDSA and ECDH over P-256, P-384 and P-521;
* primality testing, and as much DER as those need.

It starts with what PawPrint has and nothing more: no AES-CCM, KMAC, DSA, other curves or post-quantum algorithms.

**It must not be used to protect anything real**, and its README and package description have to say so first. It is
not constant-time (`BigInteger`, table lookups and early exits all depend on the secrets), it cannot erase a key from
memory, and a caller who gives it predictable randomness gets predictable keys. It is for simulation, testing and
replay.

## Decisions

### What moves

Patrick chose the first of these.

1. **The algorithms alone (chosen).** The package knows the standards, and nothing of OpenSSL or .NET. OpenSSL's
   contexts, handles, error codes, versions and quirks stay here, in about 5,800 lines round
   `Native/NativeCryptoNative.fs`. This is the rule `WoofWare.PosixKernel` has: it speaks POSIX, and PawPrint
   converts.
2. **The algorithms and a model of OpenSSL**, so that the package could say what OpenSSL 3.0.2 answers to a given
   call. But most of what was measured is the .NET shim's behaviour, which differs between .NET 10 and 11, and
   PawPrint is its only likely user. Every correction to the shim would need a release.
3. **The hashes and ciphers only**, leaving RSA and elliptic curves. The public-key code is as separable as the rest,
   and splitting it from the hashes that it uses would gain nothing.

### Whether to clean up before the move or after it

Patrick chose the first of these.

Some of what would move describes OpenSSL and not the algorithm, or trusts its caller in a way that suits one careful
caller and not a public API. "What to clean up" below lists it.

1. **Before, in this repository (chosen).** Each change is one pull request that the guest tests check along with
   its only consumer, and the move is then a move, with nothing in it to review. It delays the package by five pull
   requests.
2. **After, in the package.** There is a package sooner, but its first version has an API that is about to change, and
   each change takes a pull request there, a release, and a pull request here.
3. **Never.** It is prerelease, and PawPrint is satisfied with it as it is. A second user would have to learn
   OpenSSL's habits, and could compute an ECDH secret with a point that is not on the curve, which can give away the
   private key.

### Where it lives

1. **A repository of its own (chosen)**, as its siblings have: `WoofWare/WoofWare.DeterministicCrypto`. The algorithms
   are finished, so few changes will need a release and a version bump here.
2. **A project in this repository, published from it**, as `WoofWare.PawPrint.Domain` is. A change to an algorithm and
   to the shim could then be one pull request. But the package's issues, README and versions would be inside a .NET
   runtime's, and nothing about it is specific to one.

### How randomness gets in

Making an RSA key, an EC key or an ECDSA signature draws bytes, and may have to reject them and draw again. So does
PKCS#1 encryption, whose padding cannot have a zero in it. Those loops are now in `NativeCryptoNative.fs`, so another
user would have to write them.

1. **The caller's state, threaded through (chosen).** `generate` takes a state and a function from a state and a
   length to some bytes and the next state, and gives back the last state with the key. PawPrint's state is its
   `EmulatedKernel`, and its function is `LinuxGetRandom.fill`. The order and size of the draws do not change, so a
   seed still gives the same run.
2. **Bytes in, and `None` for "try others"**, as now. It is the simplest, and it stays as the internal layer, which
   the tests use. As the public API it invites a caller to try the same bytes again, for ever.
3. **A description of the draws**: a union of "finished" and "needs this many bytes, then continue". It can do what 1
   can, for more ceremony at each call.

An operation that uses a fixed number of random bytes, such as a PSS salt or OAEP's seed, goes on taking them as an
argument.

### Whether the Git history comes too

1. **One first commit (chosen)**, as `WoofWare.CorrectlyRoundedMath` had, naming the commit here that it came from. It
   credits Tom Longhurst as a co-author, as #2538 did for SHA-1.
2. **Filtered history**, as `WoofWare.PosixKernel` has. There it was months of work. Here it is a few days' worth,
   whose messages are mostly about the OpenSSL shim.

## What to clean up

| Now | In the package | In PawPrint |
| --- | --- | --- |
| `EvpDigestAlgorithm`, `EvpDigestState`, `EvpCipherDirection` | `DigestAlgorithm`, `DigestState`, `CipherDirection` | the `Evp` types that remain are OpenSSL's |
| The names of the algorithms are in `AbstractMachineDomain.fs` | beside the algorithms | `OpenSslPointer` refers to them |
| `EcKey` may have no numbers, and anyone can make one from numbers that are not a key | `EcPublicKey` and `EcPrivateKey`, made only by functions that check | the `EC_KEY` that has no numbers yet |
| `EcKey.agree` and `EcdsaSignature.verify` take coordinates that must be on the curve | they take those types, and `agree` has no answer for keys on different curves | OpenSSL's error for that |
| `EcdsaSigningFailure.BufferTooSmall` | gone, since there is no buffer | a case of the shim's error |
| `RsaKey.publicOperation` applies OpenSSL's limits on public keys, so `verify` does too | the operation RFC 8017 defines | the limits, checked before the call |
| `RsaSignature.verify` takes a PSS signature with leading zeros left out | the exact length, as RFC 8017 requires | the zeros put back before the call |
| `RsaKey.toPkcs8` writes an invalid structure for a public key, as OpenSSL 1.1.1 does | it takes a private key only | that structure, written with `Der` |
| `RsaSignature.signPkcs1` and its siblings need the caller to have asked for `failures` | they answer with a `Result` | |
| Some functions give `byte[]`, and some `ImmutableArray<byte>` | `ImmutableArray<byte>` throughout | |

An RSA key stays a record that anyone can fill in, because PawPrint has to hold the bad ones that OpenSSL accepts (but
see "What turned out otherwise"). Its `check` finds faults in the order that it does now, which the package documents and tests as its own, and looks before
all of them for a negative number, which it now trusts its caller not to have. `RsaKeyGenerationMethod` stays too: both
of its methods, and the lengths they use, are published ones.

## Stages

One pull request each. The first five are here, change no answer that a guest can see, and are checked by the guest
tests of `NativeCryptoNative.fs`.

1. **Names and files.** The first two rows of the table, and the source and test files divided. Nothing but names and
   places changes.
2. **Elliptic-curve keys that cannot be wrong.**
3. **RSA without OpenSSL's habits.** `TestRsaKey`, `TestRsaSignature` and `TestRsaEncryption` assert some of them: the
   PKCS#8 of a public key, shortened PSS signatures, the limits on public keys, and which error comes first. Those
   assertions stay here, against the shim's checks, and the algorithms get tests of what RFC 8017 says.
4. **Bytes in one type.** Whatever public function still takes or gives a `byte[]` does so in `ImmutableArray<byte>`.
   The functions on a single block of AES or triple DES, which nothing outside the algorithms calls, become internal
   instead.
5. **The loops that draw randomness**, moved out of `NativeCryptoNative.fs`. A test first records the keys, signatures
   and PKCS#1 ciphertexts that some seeds give, and the next random bytes after each. None of them may change. No seed
   that can be found makes P-256 or P-384 reject a number, and an ECDSA nonce is a hash of the bytes drawn, so the
   loops are tested over an attempt that fails and then succeeds: the second must get the state that the first left.
   Parameters that no bytes can satisfy, such as the size of an RSA key that there is none of, are refused before
   anything is drawn. That the bytes are random is for the caller to see to: constant ones may be rejected for ever.
6. **The new repository.** The files as they then are, under a new namespace. Stage 7's pull request shows by script
   that nothing else changed. The build, CI, analysers, API baseline and packaging are
   `WoofWare.CorrectlyRoundedMath`'s. In addition:
   * a test that the library's IL refers only to listed members of the base library, so that it cannot come to read the
     host, or to call `System.Security.Cryptography`. A list of types would not do: `CultureInfo.InvariantCulture` is
     needed, and `CultureInfo.CurrentCulture` reads the host. `TestNoHostReads` is the model, and it stops covering this
     code at stage 7;
   * CI on Linux, where the host has SHA-3, and on macOS;
   * tests in Debug and Release.
7. **PawPrint takes the package**, and deletes its copy and the tests that moved. This needs the first version to be
   on nuget.org. It touches the project file, `nix/deps.json`, `scripts/package-dependencies.json` and the footprint,
   and closes Decision A of the symmetric plan in favour of its second option. The tests here that run a guest stay.

Between stages 6 and 7 there are two copies, so no algorithm changes here in that time.

## What turned out otherwise

Reviews of the package before its first release made it stricter than the code that left here, so stage 7 is not a pure
move. The package keeps to the standards, and PawPrint makes up the difference where OpenSSL does not:

* **RSA keys.** `RsaPublicKey` and `RsaPrivateKey` are made only by functions that check their numbers, down to whether
  the primes are prime. .NET imports keys that fail this, so what an `EVP_PKEY` holds here is, for each half, the
  package's key or else the numbers and what is wrong with them. The check is made once, at import, because it takes far
  longer than a use of the key. OpenSSL's own errors that need only the numbers are still found first; past those, PawPrint
  refuses by name to use what is not a key. That now includes a public modulus that is a prime or a power of one, and a
  private key whose public exponent is not below its modulus, which it used to compute with.
* **HKDF.** The package wants a pseudorandom key at least as long as the digest. OpenSSL takes a shorter one and CoreLib
  does not, so PawPrint refuses by name a hand-rolled P/Invoke that passes one.
* **Full-block CFB.** The package's `isComplete` is true only after a whole block. OpenSSL lets the message end anywhere,
  so `CryptoNative_EvpCipherFinalEx` asks whether any input is held back.
* **DER** is internal to the package. The one structure that PawPrint writes for itself, OpenSSL 1.1.1's PKCS#8 of a
  public key, uses .NET's `AsnWriter`.

## What only Patrick can do

* Create `WoofWare/WoofWare.DeterministicCrypto` on GitHub, with a `main-deploy` environment and the `NUGET_USER`
  secret that the sibling's workflow uses.
* Allow that workflow to publish `WoofWare.DeterministicCrypto` on nuget.org. No package had the name on 2026-12-26.

The sibling's workflow publishes on every push to `main`, so the first merge there is the first release.
