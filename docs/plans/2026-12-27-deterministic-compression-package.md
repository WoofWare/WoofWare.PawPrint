# WoofWare.DeterministicCompression: the compression algorithms as a package of their own

Status: agreed. Stages 1 to 4 are done. On 2026-12-27 Patrick chose the repository of its own, the name, one package for the three
formats, the argument that names a library's version, refusals as results, and cleaning up here before the move.

`docs/plans/2026-12-22-compression-primitives.md` put the compressor and the decoders in this repository, in modules that use
nothing of PawPrint's, so that they could be moved out later. This is the plan for moving them out, as
`docs/plans/2026-12-26-deterministic-crypto-package.md` is for the cryptographic algorithms.

## What it is for

* **The tests leave this repository's CI.** *Measured* on the run of 2026-12-27 for `22941f7ce`: the algorithms' 92 tests took
  435 of the 3,893 seconds that the `build (Net10, Rest)` job's tests took between them, and 323 of 3,605 on `Net11`. The job runs
  about four tests at once, so that should be between one and two minutes of each job's twenty or so. Both jobs run them the same
  way, because the algorithms do not depend on which runtime is emulated.
* **Others can use them.** A port of classic zlib does not give the bytes that .NET's compressor gives, because .NET uses zlib-ng.
  And a stream here is a value that can be kept, copied and continued twice.

## The split was tried

*Measured* on 2026-12-27 on `origin/main` at `22941f7ce`, by copying the files out:

* The 13 source files, about 8,400 lines, and Brotli's dictionary build as a library that references nothing but .NET 8's base
  library and `FSharp.Core`, with no change to any of them.
* The algorithms' own tests, `HostZlib`, `TestCrc32`, `TestInflate`, `TestDeflate`, `TestBrotliDecoder` and
  `TestZstandardDecoder`, build without PawPrint. They need `CoverageSample`, an `InternalsVisibleTo`, and another way to find .NET
  11's native library. On macOS, in Release, all 92 passed.

What stays is about 2,200 lines: `Native/NativeCompression.fs`, `Native/NativeZstandard.fs` and `ZLibStreamRegistry.fs`. PawPrint
has not been built against the library. Stage 8 does that.

## What the package is

Pure functions over immutable values, which read nothing of the host:

* CRC-32;
* zlib's `inflate`, and `deflate` at the levels that PawPrint has;
* the decoders of Brotli and of Zstandard, with Zstandard's dictionaries and prefixes.

It starts with what PawPrint has by stage 7, and nothing more.

**It promises what particular versions of particular libraries do**: zlib-ng 2.2.5 and Brotli 1.1.0, which are in
.NET 10 and 11, and Zstandard 1.5.7, which is in .NET 11. Its siblings promise what a standard says, but no standard says which of the many valid streams a compressor
writes, how much input a call consumes, or what a decoder makes of half a corrupted frame. The README and the docstrings have to
name the versions, and say that their faults are copied too, such as the header that is missing after some resets
(zlib-ng/zlib-ng#2530).

**What a compressor writes depends on how its calls divide the stream.** *Measured*: at level 6, a file of 2.5 MB came out as
`ZLibStream`'s bytes when each call had room for 8 KiB of output, as `ZLibStream`'s calls have, and as others when one call had
room for all of it. So the package has no `compress` that takes only the data. It would have to choose a division, and its caller
would not know that it had.

## Decisions

### Where it lives

1. **A repository of its own (Patrick's choice)**, as its siblings have.
2. **A test project of its own in this repository**, which CI would run only for a change to the algorithms. It takes the same time
   out of CI, with no release to make for each change. But nobody else could use the algorithms, and CI, the footprint and the
   package list here would each have another project to look after.
3. **A package published from this repository**, as `WoofWare.PawPrint.Domain` is. Its issues, README and versions would be inside
   a .NET runtime's.

### How many packages

1. **One (Patrick's choice).** The three formats share almost no code, but they have one purpose, one kind of test and one oracle, which is
   the runtime's `libSystem.IO.Compression.Native`.
2. **One for each format**, so that each could follow its library's versions. That is three repositories to look after, for what a
   user who wants only one of them gains by not having the others.

### What moves

1. **The algorithms, with each library's own behaviour (chosen).** The number of bytes that a call consumes, and what is answered
   when room runs out, follow from the order in which the library works. They are not a layer over an algorithm that could be left
   behind, as OpenSSL's contexts and error queue were.
2. **Codecs of the published formats**, with the libraries' behaviour added here. For the decoders that would be a second
   decoder, and for the compressor nothing would be left to move.

What describes a *call to a C function*, and not the stream, does stay here: flags and sizes as C's integers, and pointers that
are null. "What to clean up" lists it.

### How another version of a library would be added

On 2026-12-27 dotnet/runtime's main branch had zlib-ng 2.3.3, Brotli 1.1.1 and Zstandard 1.6.0, so a later .NET will need
other answers, while PawPrint goes on emulating .NET 10 and 11. So the package will have to hold two versions of a library at once.

1. **An argument that names the version, from the start (Patrick's choice).** Each library has a union of its versions, which for now
   has one case: `ZlibVersion.ZlibNg_2_2_5`, for example. The function that starts a stream takes it, and the stream keeps it, so
   that no later call can name another. A function that needs no stream, such as the one that decodes whole Zstandard frames, takes
   it too. Where a later version is already known to answer differently, as zlib-ng does after a reset, the code matches on the
   version, so that a second case does not compile until someone has decided what it does there. Everywhere else it does not ask:
   whether two versions can share the rest is for whoever adds the second to find out, and if they cannot, the union is what
   chooses between two implementations.
2. **One version of each now, and that argument once there is a second.** Less to write now, but every caller would have relied on a
   version that it did not name, and the package's API would break when the second came.
3. **A package version for each library version.** PawPrint cannot reference two versions of one package.

PawPrint chooses the version by a match on `EmulatedRuntime`, so that a new runtime does not compile until someone has said what it
links.

### How input is given

`Inflate` and `BrotliDecoder` took a function from a position to a byte, `Deflate` one from a position and a length to some
bytes, and Zstandard a record of a size and such a function.

1. **One type for all of them (chosen)**, `ByteSource`: a length, and a way to read some of the bytes. A function makes one from an
   `ImmutableArray<byte>`, which is what most callers have. PawPrint makes one that reads the guest's memory. What each decoder
   promises to ask for, and in what order, is documented on it, as now.
2. **`ImmutableArray<byte>`.** The simplest, but PawPrint would have to read all that the guest offers at each call, though a call
   may consume very little of it. A guest may also say that it offers more than it has, which does no harm if the stream ends
   first, and `TestBrotliNativeRefusals` holds PawPrint to accepting that.

It has no way of its own to read a single byte, as `Inflate` and `BrotliDecoder` do. *Measured* over 2.5 MB held in memory, reading
several bytes, but one at a time, made `Inflate` 14% slower and `BrotliDecoder` 17%. A second function would have to agree with
the first, and nothing could check that it did.

### How a call that cannot be answered is reported

Some answers of the libraries depend on what the package cannot know, such as what was left in a buffer, or where in memory a
dictionary is. Those calls throw.

1. **A case of the result (Patrick's choice)**, which says what could not be decided. PawPrint's handlers turn it into the `failwith` that a
   guest's run stops with now. A caller cannot overlook it, and the signature says which functions have it.
2. **An exception of a type of its own.** Nothing changes for the handlers. A caller finds out from the documentation, or when it
   happens.

What is a bug in the package itself goes on throwing.

### Whether to clean up before the move or after it

1. **Before, in this repository (Patrick's choice)**, for the reasons in the cryptographic plan: the guest tests check each change along with
   its only consumer, and the move is then only a move. CI has the tests for that much longer.
2. **After, in the package.** The tests leave sooner, but each change then takes a pull request there, a release, and a pull request
   here.

### Whether the Git history comes too

1. **One first commit (chosen)**, naming the commit here that it came from, as its siblings had.
2. **Filtered history.** It is a few days' worth, and most of its commits are about the native handlers as well.

## What to clean up

All of these are done.

| Now | In the package | In PawPrint |
| --- | --- | --- |
| `DeflateParameters.ofArguments` takes `deflateInit2`'s five integers | `DeflateSettings`, a record of a format, a level, a strategy and sizes, which `DeflateParameters.create` checks | the integers' meaning, in `Native/ZLibArguments.fs` |
| `InflateParameters.ofWindowBits` and `DeflateFlush.ofInt` | `InflateFormat`, whose cases have the windows that each may have, and `DeflateFlush` | the integers' meaning, in the same file |
| `ZstandardError.toResult`, `isError` and `describe` work on a `size_t` | the errors, as a union | the numbers, and the names `ZSTD_getErrorName` gives them, in `Native/ZstandardResult.fs` |
| `ZstandardDecoder.bound` answers `ZSTD_CONTENTSIZE_ERROR` | an option | that number |
| `Deflate.withNullPointer` makes the state that a bad call leaves | gone | the registry keeps the message |
| `BrotliDecoder.withBadArguments` does too, and after it `isFinished` no longer waits for the output to be taken | gone, and `isReadWhole` says whether the stream has been read whole, whether or not its output has been taken | the registry's entry says that the call happened, and `BrotliDecoderIsFinished` is worked out from both |
| `Deflate.message` is the last error's, from whichever call | gone, because a call's code says which message zlib has for it | the registry keeps the last |
| `ZstandardDecoder.run`, `decompress` and `decompressWith` take a `bool` that says the output is null | `ZstandardOutput`, which is room or a null pointer. The null pointer stays, because what Zstandard answers depends on it in the middle of a frame | |
| `ZstandardDecoder.decompress` and `decompressWith` answer with tuples | `ZstandardDecompressed`, a record, and for the second the decoder too | |
| `BrotliTables`, `BrotliDictionary`, `WordChange` and `Adler32` are public | internal | |
| Some docstrings and messages speak of PawPrint, or of the runtime's shim | they speak of the library and its version | |

## Stages

One pull request each. The first six are here, change no answer that a guest can see, and are checked by the guest tests of the
two handlers' files.

1. **The licences of zlib-ng, Brotli and Zstandard**, which the code follows closely, and which this repository's licence files do not
   mention. The notices go in the repository and in the package that it publishes, and move with the code.
2. **zlib without C's calling conventions**: the rows of the table about `Deflate` and `Inflate`. The tests of what each integer means
   stay here, against the handlers.
3. **Brotli and Zstandard without them**: the rows about those, and what is public. The guest `BrotliDecoderNatives.cs`
   has the cases of a call with bad arguments, which `TestBrotliDecoder` had.
4. **One type for input.**
5. **Refusals as results.** `TestZstandardNativeRefusals` has guests that reach two of these: a corrupted
   block whose error depends on where dictionaries are, and whole frames given to a decoder that is within another. Guests that
   reach the other three (a Zstandard match from too far back, a Zstandard block that outputs too much, and a Brotli metablock that
   outlasts its only block) are added first where one is small enough to write, to hold the handlers to the same messages.
6. **The version of each library as an argument.** The handlers choose it from the runtime that is emulated.
7. **The new repository.** The files as they then are, under a new namespace. The build, CI, analysers, API baseline and packaging are
   `WoofWare.DeterministicCrypto`'s, with its test that the library's IL refers only to listed members of the base library. In addition:
   * the tests need .NET 11's `libSystem.IO.Compression.Native` as well as .NET 10's, so the devshell has both, and names the
     second in an environment variable. A test that needs it fails without it, rather than being skipped;
   * CI on Linux and on macOS, because the gzip header differs between them;
   * tests in Debug and Release.
8. **PawPrint takes the package**, and deletes its copy and the tests that moved. This needs the first version to be on nuget.org.
   Its pull request shows by script that nothing but names changed. It touches the project file, `nix/deps.json`,
   `scripts/package-dependencies.json` and the footprint, and closes Decision A of the compression plan. The guest tests and the tests
   of refusals stay.

Between stages 7 and 8 there are two copies, so no algorithm changes here in that time.

`WoofWare.DeterministicCrypto`'s repository, and #2668, by which PawPrint took it, are the pattern for stages 7 and 8.

## What only Patrick can do

* Create `WoofWare/WoofWare.DeterministicCompression` on GitHub, with a `main-deploy` environment and the `NUGET_USER` secret that the siblings' workflows use, and
  allow that workflow to publish the package on nuget.org, where nothing had the name on 2026-12-27. It publishes on every push to `main`, so the first is the first release.
