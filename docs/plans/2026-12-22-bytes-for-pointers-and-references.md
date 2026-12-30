# Give pointers and references bytes

Status: Patrick chose option 1, staged, on 2026-12-22. Stage 1 is done.

Measured 2026-12-22 on .NET 10, macOS arm64, unless it says otherwise. "The experiment" is a throwaway version of
option 1, about 290 added lines over 13 files. It is on the local branch `spike/named-bytes-for-pointers` and is
evidence, not code to merge. It is built on the unmerged `e93529e0d` (branch `pointer-read-from-plain-bytes`), which
reads a null pointer out of zeroed raw memory, so a few of its gains may belong to that commit. "Before" in the table is
`c61d09bb1`, without either; for the existing suites it means that commit passed CI, not a local run. The default suite
was not run on the experiment, beyond the unit tests shown.

## The problem

PawPrint stores typed values, not bytes, and two things go wrong when a guest looks at storage another way.

1. **A store can change a location's type.** After `int x; *(S*)&x = s;`, the local holds an `S`. The same happens
   through `Unsafe.Write<T>`. Of 20,002 same-size stores, 2,432 were refused and 35 gave a silent wrong answer, all by
   this route.
2. **Pointers and references have no bytes.** Reading, copying or reinterpreting part of one is refused. Of 76
   hand-written pointer and reference guests, 24 were refused for this reason alone and one for both reasons.

The most ordinary guest affected is `MethodBase.Invoke` on a method with a `ref` parameter, given a struct whose first
field is a non-null reference. `RuntimeHelpers.Box` reads the first byte of whatever it copies. No consumer scenario is
known to hit either problem.

Seven more of the 76 need a *number* for an address: hashing a pointer, tagging it, aligning it, splitting it in half.
Those are a separate question, and only option 3 answers them.

## What exists already

PawPrint can already name a byte without knowing its value. `UInt8Source.NativeIntByte (source, index)` is "byte `index`
of this handle", and `CliType.TryNamedBytesAt` reads a value as such bytes. Three limits keep it from solving the
problem:

* only handles have names: managed pointers and object references do not;
* eight named bytes cannot be read back as the value they came from (`CliType.OfSymbolicBytesLike`);
* every write goes through a `byte[]`, so a named byte cannot be written except as a single `byte`.

## Options

### 1. Name every byte, and keep typed storage (recommended)

Lift those three limits. Storage stays as it is. Bytes are what a value is turned into when an access does not match the
cell it lands on, and every byte has either a value or a name.

The rules:

* Byte `i` of a pointer, a reference, a handle, or an integer converted from one is named by that source and `i`.
* Eight bytes naming one source, in order from 0, read back as that source in the shape of the type being read. A
  reference's bytes read back only as a reference.
* Two equal names are equal bytes. Any other comparison involving a name is refused, because the bytes might coincide.
* A name never becomes a number.
* A store writes bytes into a location, which keeps its declared type. This is what fixes problem 1.

What the experiment showed:

| Check | Before | With the experiment |
|---|---|---|
| Pointer and reference guests, of 76 | 38 pass | 62 pass, none regressed |
| of which refused for problem 2 alone, 24 | 0 pass | 20 pass |
| of which refused for problem 1, alone or with 2, 4 | 0 pass | 4 pass |
| The 35 silently wrong stores | 35 wrong | 35 right |
| 600 of the 2,432 refused stores, at random | 600 refused | 600 right |
| Parked guests these problems explain, 8 | 0 pass | 7 pass |
| Existing guests: `GuestPure` | all pass | all 1,270 pass |
| Existing guests: `GuestImpure` and `Guest` | all pass | all 585 pass |
| Byte and byref unit tests, 319 | all pass | 16 fail |

Of the 16 failing unit tests, 14 assert a refusal that this option removes, one gets the refusal it expects in different
words, and one asserts that an equal-size store replaces the whole slot, which is problem 1.

The parked guest that still fails is `PointerFieldAliasedWidthStore.cs`. It now gets as far as comparing a native int
with an `int64`.

* **For:** it is an extension of a mechanism already in use, it can land in small steps, and accesses that match their
  cell do not change. It gives option 2 the byte type it would need, so choosing it first closes nothing off.
* **Against:** values keep two forms, a typed cell and its bytes, and every conversion between them has to be right. The
  experiment got one wrong: a pointer written into a struct's *padding* read back as zero, silently, where `main`
  refuses. `CliFieldBackedStorage.PreservedBytes` is a `byte[]`, so it dropped the names. It has to hold names too.
* **Not measured:** the cost of building named images on the byte paths.

**A choice inside this option:** what an eight-byte cell does when it is half overwritten. Raw memory and `byte[]` can
hold a mixture, since they store single bytes. A pointer-typed local, field or element cannot. It refuses: of
the 76 guests only a hand-written byte-by-byte copy and a deliberate half-overwrite could need it, and block copies move
whole values.

### 2. Store bytes, and decode on load

Every location becomes a declared type and an array of named-or-valued bytes. A load decodes, a store encodes, and there
is no other form.

* **For:** both problems become impossible to express. The code that finds which cell an access lands on
  (`tryNameCellWith` and its callers) goes away, and so does the ordering of overlapping fields by `EditedAtTime`. Half
  overwritten pointers just work.
* **Against:** it replaces the interpreter's central type in one migration. `CliType.Numeric`, `CliType.ObjectRef` and
  `CliType.RuntimePointer` appear about 1,150 times across `WoofWare.PawPrint`. Every load of a local or field would
  build a value from bytes. Plain values gain little from it: outside the raw-pointer route in problem 1, every
  plain-value probe was already right, over 20,002 same-size and 3,212 mixed-width stores.
* **Not tried.** It needs option 1's byte type and reassembly rules either way.

### 3. Give everything a numeric address

Each object, stack slot and static gets a deterministic address when a guest first asks for one, with a map back from
address to storage. Pointers and references then have ordinary bytes.

* **For:** the only option that also answers the seven address cases, such as `Dictionary<IntPtr, ...>`. Native-heap
  blocks already have addresses (`NativeAddressSpace`), though only the futex code reads them.
* **Against:** an integer becomes enough to make a pointer, so arithmetic that leaves one object can land in another and
  read it. Today that is refused. Guests would also branch on addresses PawPrint invented.
  `2026-09-08-byref-alignment-bits.md` rejected this for that reason, and nothing measured here argues against it.
* **Not tried.**

### 4. Fix only the reflection case

Name the bytes of references and pointers, but only so that a single byte can be read and moved. That is the first stage
of option 1, stopping there. It makes `RuntimeHelpersBoxReferenceContainingStruct.cs` and
`ReflectionInvokeByRefNonNullReferenceStruct.cs` run. It leaves the silent wrong answers.

## Recommendation

Option 1, in these stages, each its own PR:

1. Name the bytes of references, pointers and integers converted from them. This alone is option 4.
2. Read eight named bytes back as a value, including through overlapping fields, and make `PreservedBytes` hold names.
3. Let raw memory hold named bytes, and let writes and block copies carry them.
4. Make a store keep its location's declared type. This replaces the `faithful-typed-stores` branch.
   It also lets a number be assigned through a `ref byte` over a named byte, which stage 1 refuses because the cell no
   longer says whether its location is a `byte` or an `sbyte`.
5. Delete what is then redundant: the parts of the cell-naming fallback that bytes now serve, and the parallel `byte[]`
   versions of the readers.

Stages 1 to 3 should each come with a property checked against real .NET: for any value and any way of cutting it into
reads and writes, PawPrint gives the same answer or refuses.

If the work stops after any stage, what has landed is still useful. Stage 4 is the one that removes silent wrong
answers, and it depends on 1 to 3: `faithful-typed-stores` tried it alone and regressed six guests, at least four of
them over values with no bytes.

This would not fix the `Interlocked` refusals at raw pointers (#2496), or anything that needs a numeric address.

`ldelem` and `stelem` of another width (#2313) are not part of these stages either. They make their access through the
same readers and writers as `ldobj` and `stobj` (`ArrayElementAccess`), so they gain whatever each stage lets those
serve.
