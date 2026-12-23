# Pointers And Byte Representations

*Authorship: LLM*

This document describes the model PawPrint currently uses for managed pointers, native-int-like pointer values, and byte views over managed storage.

## Object References And Byrefs

PawPrint keeps CLI object references and CLI managed pointers separate.

An object reference is a value whose identity is a heap object address. It is represented as `CliType.ObjectRef` and, on the evaluation stack, as `EvalStackValue.ObjectRef` or `EvalStackValue.NullObjectRef`. It is not a location that can be dereferenced with `ldind.*`.

A managed pointer, or byref, points at a storage location. It is represented by `ManagedPointerSource`:

- `ManagedPointerSource.Null` is the null byref.
- `ManagedPointerSource.Byref (root, projections)` identifies a root storage location and then applies zero or more navigation steps.

The root is a `ByrefRoot`: a local slot, argument slot, localloc byte, boxed value payload, object field, array element, PE byte range, static field, or string character. The projections are `ByrefProjection` values:

- `Field` navigates inside the current value.
- `ReinterpretAs` changes the type view while preserving the address.
- `ByteOffset` advances a byte cursor under a trailing reinterpret.

Do not introduce a bare "heap object byref" to stand in for an object reference. If code has an object reference, keep it as an object reference. If code has a byref into a heap object, say exactly which storage location it points at, such as `HeapObjectField`, `HeapValue`, or `ArrayElement`.

## Byte Cursors

A byte cursor is the trailing `ByteOffset` projection under a trailing `ReinterpretAs` projection. It means: "start at this typed storage cell, view it as bytes, and move this many bytes from the start of that cell."

For example, `Byref (ArrayElement (arr, 0), [ ReinterpretAs byte; ByteOffset 6 ])` is a byte view six bytes after `arr[0]`. If each array element is four bytes wide, normalisation rewrites this to `Byref (ArrayElement (arr, 1), [ ReinterpretAs byte; ByteOffset 2 ])`.

The invariant is that `ByteOffset` is only valid as the final projection, and only when immediately preceded by `ReinterpretAs`. Code that sees a `ByteOffset` elsewhere should treat that as an interpreter bug.

Normalisation is deliberately contextual:

- Array roots need the array element size, which requires heap/type state.
- String character roots have a fixed two-byte UTF-16 stride.
- Localloc byte roots have a fixed one-byte stride.

Use `ManagedPointerByteView.normalisationContextForPointer` or `normalisationContextForPointers` when heap state is available. APIs that compare byrefs structurally should require `NormalisedManagedPointerSource`, not raw `ManagedPointerSource`, so equivalent byte locations use one canonical representation.

## Reading And Writing Bytes

Typed byref reads and writes go through root/projection evaluation. Byte-view reads and writes go through `IlMachineState.readManagedByrefBytesAs` and `IlMachineState.writeManagedByrefBytes`.

The byte representation is not a process address. It is a deterministic reconstruction of storage bytes:

- Primitive `CliType` values use `CliType.ToBytes` and `CliType.ofBytesLike`.
- Byte-addressable value types use their materialised byte image. Field-backed value types preserve padding and trailing storage bytes explicitly; named field values are overlaid onto that preserved image, and byte-slice writes rebuild the value from the updated image.
- Arrays are treated as contiguous element cells. Byte reads and writes may span cells, and each touched element must be byte-addressable.
- Strings are treated as contiguous UTF-16 character cells. Byte writes reconstruct chars from two bytes.
- Localloc storage is already raw bytes.
- PE byte ranges expose read-only bytes from the loaded PE image.
- A byte of an object reference, of a pointer into storage or of a handle has no number, only a *name*: which identity it belongs to, and its position in it (`UInt8Source`). It can be read as a single unsigned byte and stored in a `byte` local, field or array element, and that is all. Assigning it through a `ref byte` (`stind.i1`), using it as a number, comparing it, or reading several of them as one value is refused, and so is writing bytes over the reference or pointer. (A load of a whole pointer, as a native int or an `int64`, hands over the pointer and is not a read of its bytes.) A named byte is always held as a `byte`, so a store that would change its location's type is refused in both directions: a named byte over an `sbyte`, and an `sbyte` over a named byte. `stind.i1` stores every number as an `sbyte`, so assigning a number through a `ref byte` over a named byte is refused too, except in an array, which knows its element type.
- An integer converted from a pointer has the pointer's bytes, so theirs have the same names. A null reference, a null pointer and a pointer of known bits have ordinary numeric bytes.
- Plain bytes can be read *as* a runtime pointer. All-zero bytes are the null pointer. Any others are `CliRuntimePointer.Verbatim`, the address a cast from that integer gives: a number that names no storage. Plain bytes are never read as an object reference, not even as null.

In the code, a value's *byte image* means its bytes as numbers, a `byte[]`. `CliType.ByteAddressability` says whether a value has one, or can only be read through `CliType.TryNamedBytesAt`.

Unrepresented storage and reference-containing values are intentionally not guessed. If a storage shape has bytes that PawPrint does not represent, the byte-view path should fail rather than silently inventing or dropping data. Padding bytes are usable only when they are part of the value type's preserved byte image.

## Pointer Arithmetic And Synthetic Distances

PawPrint does not model real machine addresses for managed objects, stack frames, or arrays. Pointer arithmetic therefore stays inside the byref model wherever possible.

For same-storage byte offsets, code computes deterministic byte positions from the storage identity and the in-storage byte offset. `ByteStorageIdentity` names the container: array, string, PE byte range, static field, localloc block, stack local, or stack argument.

For distinct storage containers there is no honest byte distance. `NativeIntSource.syntheticCrossStorageByteOffset` returns a deterministic tagged sentinel instead, a `SyntheticCrossArrayOffset`. It preserves anti-symmetry for `Unsafe.ByteOffset(a, b) = -Unsafe.ByteOffset(b, a)`, and an unsigned comparison takes the two containers to be more than 2^40 bytes apart, which avoids false overlap in `Memmove`-style checks. Arithmetic on one is refused unless it cancels out (`x - x`, or `x + -x`). So are equality with any number but 0, and every checked conversion that can overflow, at native-int and int64 width alike. All of these depend on where the containers really are. Two such offsets can be tested for equality only if they are between the same two containers, because then each includes the same unknown distance.

Two local variables or arguments of one thread are the exception. They are on one stack, so they cannot be far apart, and a guest that asks how far needs an answer that a real stack could give. `Unsafe.ByteOffset` between them carries a distance, measured on the stack that `StackSlotAddress` makes up (see "Narrowing A Byref"), and every comparison takes it for that number, as do `conv.ovf.u` and `conv.ovf.i.un`. It is worked out when the offset is, so it outlives the slots.

The distance is still not a plain number, and arithmetic on it is still refused. PawPrint keeps each slot in storage of its own, so moving a pointer to one slot by the distance does not reach the other: with a plain number, `Unsafe.AddByteOffset(ref a, distance)` would quietly name a place outside `a` where real .NET gives `ref b`.

Low address bits are only exposed for narrow cases where managed code masks alignment bits and the model can state a stable answer. Localloc and PE byte ranges can provide synthetic low bits directly; array elements and string characters can provide offsets from their container starts when their stride is known. Arbitrary byrefs and object fields cannot.

## Tag Bits On Opaque Handles

Managed code sometimes stores its own bits in a pointer's low, known-clear bits and strips them off again later. `System.WeakReference` keeps `handle | TracksResurrectionBit` in an `nint` field and masks the tag off on every read; `GCHandle` marks pinned handles with bit 0.

PawPrint answers those operations without inventing an address, by carrying the tag alongside the handle's identity: `NativeIntSource.GcHandlePtr` is a `GcHandleAddress` *plus* a tag. The value is modelled as `base ||| tag`, where `base` is unknown and non-zero but has its low bits clear by the runtime's own alignment guarantee, and `tag` is known.

`TaggedPointerBits` decides what such a model can say. A bitwise operation is answerable in exactly two shapes — the whole unknown base survives (so the result is the same handle with a new tag), or the whole unknown base is forced to a constant (so the result is a plain integer and no longer a pointer) — and is refused otherwise. Identity stays in `GcHandleAddress`; the tag is a view over it, so `PointerHashSynthesis` keys on the address alone and folds the tag into the low bits it already leaves free.

Consumers that dereference or free a handle require the tag to be zero. Real managed code always masks first, and a tagged dereference is a misaligned read.

The same model covers CoreCLR's `TypeHandle`, which wraps either a `MethodTable*` or a `TypeDesc*` and sets bit 1 in the latter case. `TypeHandleTag` is the single home for that rule, shared by the `and` arms in `NullaryIlOp` and the synthesised low bits in `PointerHashSynthesis`; the two must agree, because a tag is observable both by masking it directly and by comparing synthesised bits.

One difference matters. A GC handle's tag is *independent state* that managed code sets and clears at will, so any tag in the region is representable. A type handle's tag is a *function of its target* — `IsTypeDesc` is determined by what the handle points at — so a handle whose tag differs from its target's is not the same handle retagged, but a different kind of pointer. `TypeHandle.AsTypeDesc` (`handle & ~2`) is exactly that case, and `NativeIntSource.TypeDescPtr` is that other identity: the same base address with the tag clear. Masking a pointer that carries no tag to begin with (a `MethodTable*`, or a `TypeDesc*` already stripped) is the identity, so `AsTypeDesc` is idempotent as it is in reality.

The two identities are deliberately *not* aliased. They share a canonical key in `PointerHashSynthesis`, so they agree on every bit above the tag region, and `lowBitsForSource` separates them by exactly bit 1 — which is how they differ in CoreCLR. `equalsForCli` therefore reports them unequal, so `TypeHandle.AreSameType` cannot conflate a handle with the TypeDesc inside it.

Low bits are always computed from the *source*, never stored on the identity. That is what lets several views of one identity — a tagged and untagged GC handle, a type handle and its TypeDesc — share address bits while differing only in the tag region.

## Narrowing A Byref

Managed code asks whether a pointer is aligned by narrowing it and masking: `SpanHelpers.IndexOfNullCharacter` — which `String.wcslen`, and hence `new string(char*)`, runs first — opens with `((int)searchSpace & 1) != 0`. The mask is answerable, but only if the byref survives the `conv.i4`; an `int32` cannot carry one, and filling it with an address would be the fabrication this document forbids (with one exception, at the end of this section).

So the int32 evaluation-stack slot carries provenance: `EvalStackValue.Int32` holds an `Int32Source`, which is either an ordinary `Verbatim` number or a `NarrowedManagedPointer`. Byrefs whose bit pattern is exactly known — `Null`, and the `Unsafe.AsRef<T>((void*)bits)` placeholder — are values rather than addresses, so `Int32Source.narrowManagedPointer` truncates them to `Verbatim`; the narrowed case is only ever an *unknown* address.

Putting the case *here* rather than smuggling the narrowed pointer into the wider native-int slot is the whole point. A narrowed pointer in a native-int slot would be a lie about the value's width, and the argument for its safety would be a global one — "no operation that could observe the difference is reachable" — which decays silently the moment someone adds a catch-all. With `Int32Source`, the compiler visits every consumer of an int32: none of them can get at a number without saying what to do when there isn't one. Consumers that genuinely need a number call `Int32Source.value`, which names the opcode in its refusal, so a guest that reaches one fails precisely rather than somewhere downstream.

That mask is decided by pairing two halves of the byref model:

- `ManagedPointerSource.tryContainerAlignmentBits` states how many low bits of the *container start* the real runtime guarantees to be zero. Array data is 8-byte aligned, string character data only 4-byte (it begins at object + 12), `malloc` and `localloc` storage 8-byte, and a PE image's section RVAs page-aligned. Object fields, static fields and stack slots make no claim, and neither expose a stable offset. Nor does a `FieldSignatureBlob` PE range: it lives in the metadata `#Blob` heap and carries a placeholder RVA of 0, so its "low bits" belong to no address.
- `tryStableAddressBits` (and its array/string counterpart in `NullaryIlOp`) states the known in-container byte offset.

`TaggedPointerBits.bitAndOffsetFromAlignedBase` then reduces `(base + offset) & mask` to the tagged-pointer decision procedure above, because `base + offset = base' ||| (offset & lowBits)` for the equally admissible base `base' = base + (offset & ~lowBits)`. The mask is answerable when it selects nothing above the guaranteed alignment (the result is those low bits, as a `Verbatim` int32), or when it preserves every bit (the value is unchanged). Aligning *down* — `p & ~7`, whose answer is a different location in the same container — is refused rather than approximated, because PawPrint cannot yet re-express it as a byref.

A byref with no alignment claim, or no stable offset, is not outside this model: it is an unknown address with an empty tag region, so `p & 0` and `p & -1` are still answerable and everything else is refused. Declining those would be refusing a question the model can answer, which is the one thing the decision procedure must not do.

The exception is `mul`, which takes the narrowed address of a whole local variable or argument for a number. .NET 11's `System.Threading.Backoff.Exponential` multiplies the low 32 bits of its argument's address to get a number that differs from thread to thread, so threads that contend for a lock need an answer. `StackSlotAddress` makes the bits up: they are those of a stack that holds the arguments and local variables of the thread's frames and nothing else. This gives up nothing the model protects. Thirty-two bits can never be made a pointer again, so no provenance is lost; and because the bits belong to one possible stack, the same one that `Unsafe.ByteOffset` measures between two slots, whatever a guest works out from either about the slots in use could be true of real .NET. (The JIT does put a callee's slots right beside its caller's, as this stack does, when it inlines the call.) The rest of what a guest might do with a narrowed address is still refused. A mask would find every slot aligned to 8 bytes, where the JIT aligns an `int` only to 4; a checked multiplication asks how big the address is; and CoreLib needs no other.

## Extension Rules

When extending this area, keep the model honest:

- Represent identity as structured storage plus offset, not as fabricated host addresses. The stack `StackSlotAddress` makes up is only for hashing a slot's address and for comparing the distance between two slots: do not answer a mask or order two pointers from it, and do not hand out a distance as a plain number. Where managed code imposes a *view* on an identity (tag bits on a handle), carry the view beside the identity rather than collapsing both into a bit pattern.
- Keep object references out of `ManagedPointerSource`.
- Add roots or projections when the storage relationship is real; do not coerce one identity into another just to reuse a lookup.
- Normalise byte cursors before structural equality or `ceq`-style byref comparison.
- Never give a named byte a number, and fail loudly for byte views over unrepresented storage or unsupported field-layout cases. Preserved padding is represented storage; do not discard it.
- Extend the primitive boundary where the runtime primitive lives. Do not mock a higher-level managed method just because it happens to reach byte or pointer operations.
