# Implement the compression primitives behind System.IO.Compression

Status: stages 1, 2, 3 and 6 done, and the first part of 7. Decision A, under "Decisions for Patrick", is open, and stage 4 waits
for it.

Written 2026-12-22 on `origin/main` at `c61d09bb1`. *Read* means read from dotnet/runtime at the commits `flake.nix`
pins (v10.0.15 and v11.0.0). Neither the shim's C nor the vendored libraries are in the pinned sparse checkout, so they
were read from GitHub at those commits. *Measured* means observed by running or inspecting a binary.

## What this is for

A guest that compresses or decompresses should get real .NET's answer, computed by managed code from immutable state, so
that a run replays and can be forked at any step. Before stage 1 every native entry point of `System.IO.Compression` and
`System.IO.Compression.Brotli` stopped the run, and with them `DeflateStream`, `GZipStream`, `ZLibStream`,
`BrotliStream`, `ZipArchive` and everything built on those.

## What there is to implement (read)

All of it is one library, `libSystem.IO.Compression.Native`, whose exports are listed in the shim's `entrypoints.c`:

| Family | Entry points on .NET 10 | On .NET 11 |
| --- | --- | --- |
| zlib (`CompressionNative_*`) | 8 | 10: `DeflateReset` and `CompressBound` are new |
| Brotli decoder | 5 | the same |
| Brotli encoder | 7 | the same |
| Zstandard, and its dictionary trainer | none | 32 |

`System.IO.Hashing` is a managed package and calls none of them.

## What an answer depends on

* **Not the machine's libraries (read).** Unlike OpenSSL, which the crypto shim loads from the machine, these are linked
  into the shim from the runtime's own tree: zlib-ng 2.2.5 and Brotli 1.1.0 in both runtimes, with identical sources in
  each, and Zstandard 1.5.7 in .NET 11. So the library is a fact about the emulated runtime, and needs no host
  configuration. A distribution may build .NET against its own libraries instead: *measured*, nixpkgs' .NET, which is
  what the devshell runs, links Brotli 1.2.1 dynamically, but has zlib-ng linked in. PawPrint models Microsoft's builds,
  whose managed assemblies the guests run on.
* **The emulated platform, in one place (read).** The gzip header that `deflate` writes names the operating system: 19
  on Darwin and 3 on Linux (`OS_CODE` in zlib-ng's `zutil.h`).
* **The CPU, for speed and not for answers, as far as read.** zlib-ng picks vectorised versions of its checksums, match
  search and copying at run time (`functable.c`), each of which is meant to compute what its generic version does. This
  is not measured for `deflate`; stage 4 must measure it, by comparing with the host on both x64 (CI) and Arm.
* **CPU-dependent bytes in the unused part of an output buffer (read).** `inflate_fast` copies matches in chunks as wide
  as the CPU's vectors, and may write past the end of its output while staying inside `availOut`. The guest can see
  those bytes in the rest of its array. The API does not specify them.

## Decisions

### What the compressors must reproduce

1. **The bytes the vendored library emits (chosen).** Compressed output is visible: guests hash it, compare its length,
   store it and compare it with a golden file. It is a deterministic function of the input, the parameters and the
   boundaries of the calls, so it can be reproduced exactly, by following the vendored library's algorithm.
2. **Any valid stream.** Far less work, and every decompressor accepts it. It is the silent divergence `AGENTS.md` says
   to refuse rather than produce.
3. **Refuse to compress.** Honest, but it leaves half of each API unusable.

Until an encoder is implemented, option 3 is what a guest gets.

### Where a native stream's state lives

A `z_stream`, a Brotli decoder and the rest are allocated by the shim, and the guest holds a pointer.

1. **A block of the emulated native heap, with the state in a registry beside it, keyed by the block (chosen).** The
   pointer the guest stores is an ordinary address, as on real .NET, so nothing that handles pointers learns a new case.
   Use after free is caught by the heap, and a pointer the guest invents names no block. The block has no bytes, so a
   guest that looks inside it is refused.
2. **A new `NativeIntSource` case per kind of object**, as `EVP_MD_CTX` has. The guest cannot forge one, but every match
   over pointer sources gains a case for each kind.
3. **The state as bytes in the emulated heap**, laid out as the C lays it out. It reproduces the most, including reads
   of the state through raw pointers, which nothing does.

### How the inflater is written

1. **A state machine that takes bits as it needs them (chosen)**, with one copy of the decoding rules. The guest can
   observe `inflate`'s return code, how much input it consumed and how much output it wrote. *Read*: zlib-ng's fast and
   careful loops agree on all three, because the fast loop returns the whole bytes it read and did not use.
2. **A transcription of zlib-ng's two loops and lookup tables.** Closer to the C, but the second loop exists only for
   speed.

### How the Zstandard decoder is written

*Read*: the C has more than one decoder for most things, and picks by the sizes involved and by the CPU. On valid data they agree.
On corrupted data they do not: the fast Huffman loop does not check that each of four streams ends where the next begins, so
it accepts some data that the careful one rejects.

1. **Follow the C wherever a guest could tell (chosen).** The same reader of bits, which decides what is read once they
   have run out; the same choice between the two kinds of Huffman table; the fast loop's rounds; the sizes of the buffers, which
   decide some errors, and where output begins again. What a failed call leaves behind is kept too, because a guest may call
   again.
2. **Write it from RFC 8878.** Shorter, and right for every valid frame. A corrupted one could get another answer, and a program's
   tests of its error handling are where corrupted frames turn up.

The machine is one with BMI2, or a 64-bit Arm one, which take the same path. An x64 machine without BMI2 uses only the careful loop.

Refused, because the answer would depend on bytes that the C leaves in its buffers: a match from further back than the
frame's window, if the C may have written over that part of its buffer; and, decoding a frame at once, a block of more than
64 KiB of literals that outputs more than a block may.

A dictionary or a prefix is memory of the guest's, which Zstandard refers to and does not copy. So `ZstandardDecoder` keeps
only its size and the tables that it begins with, and asks for its content when a match needs it. What a guest writes there
in the meantime is what the match then finds. Copying it instead, when the decoder comes to refer to it, would be simpler, and
wrong for such a guest.

One more thing is refused. When a frame's dictionary does not end at the same address as the last frame's, the C carries out
the next compressed block's sequences in another order, and so may answer a corrupted one with another error. PawPrint does not
know where two dictionaries are, nor whether one of no bytes has an address at all, so it refuses if the error would differ.

## Decisions for Patrick

### A. Where the large encoders live

CRC-32, `inflate` and the Brotli decoder are small enough that there is no question: F# in this repository, tested
against the host. The encoders are not. zlib-ng's compressor is about 4,000 lines of C, and Zstandard's about 23,000
before its dictionary trainer.

1. **F# in this repository, in modules that use nothing of PawPrint's (recommended to begin with).** Changes to an
   encoder and to its handler land together while its interface is still moving.
2. **A package of our own from the start**, as `WoofWare.CorrectlyRoundedMath` is for `System.Math`. Usable by others,
   at the cost of a release for each change. Option 1 can become this mechanically.
3. **An existing managed port.** Rejected unless one reproduces the vendored version's bytes: a port of classic zlib
   does not, because zlib-ng's match search, hashing and levels differ from it.

### B. Whether to do the Brotli and Zstandard encoders at all

Decided on 2026-12-23: not for now. They are the largest pieces and the least often reached by a program under test. Both
decoders are done, and these two encoders refuse by name until a guest needs one.

## Stages

One PR each, unless a stage says otherwise.

1. **CRC-32** (`CompressionNative_Crc32`). It is what `ZipArchive` computes over every entry, so archives of stored
   entries work from here.
2. **`inflate`**: `InflateInit2_`, `Inflate`, `InflateReset2_`, `InflateEnd`. Every decompressing stream except
   Brotli's, and reading any zip archive. It records in `docs/divergences.md` that PawPrint leaves the unused part of
   the output buffer alone.
3. **Widen the pinned checkout** (done) to the shim and to `src/native/external`'s compression libraries, so that the stages
   below are written and reviewed against the pinned source.
4. **`deflate`**, as a stack: the block writer and Huffman trees with level 0 and the Huffman-only, run-length and fixed
   strategies; then levels 1 and 2; then 3 to 6, which hold the default; then 7 to 9. A level not yet implemented is
   refused by name. Needs decision A.
5. **.NET 11's `DeflateReset` and `CompressBound`.**
6. **The Brotli decoder**, with its 122,784-byte static dictionary. *Read and measured*: the decoder of the devshell's
   1.2.1 differs from the runtime's 1.1.0 in one case, a metablock with only one type of block that has more elements
   than a block can hold. 1.2.1 answers that with an error, and 1.1.0 can loop for ever, or carry on, depending on how
   much input it has. PawPrint refuses it, and the host is the oracle otherwise.
7. **The Zstandard decoder** (done), for .NET 11, in two parts.
   1. Decoding with no dictionary: `ZSTD_createDCtx`, `freeDCtx`, `DCtx_reset`, `DCtx_setParameter`, `decompressStream`,
      `decompress` and `decompressBound`, and what `ZstandardUtils` asks about results and levels.
   2. Dictionaries and prefixes: `ZSTD_DCtx_refPrefix`, `createDDict_byReference`, `DCtx_refDDict` and
      `decompress_usingDDict`. *Read*: `ZstandardDictionary.Create` makes a compression dictionary as well, before the other, and
      fails if it cannot. So this has as much of `ZSTD_createCDict_byReference` as decides whether it succeeds, which it does for
      just the same content as the other. Training a dictionary (`ZDICT_trainFromBuffer`) is the encoder's work, and refuses by
      name with the rest of it.
8. **The Brotli and Zstandard encoders**, each with a plan of its own, if decision B is changed.

## Tests

* **Each primitive against the host's native library**, called directly from the test process over generated inputs,
  parameters and call boundaries, with coverage bounds on the paths that matter (every block type, every refill
  boundary, every error). A decoder is also given corrupted streams, and must fail where the host does with the same
  input consumed.
* **.NET 11's library is loaded from its own directory** to test Zstandard, because the test process runs on .NET 10, which has
  none. *Measured*: nixpkgs' .NET 11 has the runtime's own Zstandard linked in, so it is an oracle for both directions.
* **The Brotli encoder needs another oracle than the devshell's .NET**, which links a different Brotli (above).
  Microsoft's runtime packs, which `flake.nix` already fetches for their managed assemblies, carry the native library
  too.
* **Each family through a guest**, compared with real .NET, through the CoreLib classes that reach it.
