namespace WoofWare.PawPrint

open Checked

type SizeofResult =
    {
        Alignment : int
        Size : int
    }

/// How CoreCLR's auto layout treats a single field. `MethodTableBuilder` splits fields into
/// "primitive" ones, bucketed by power-of-two size class, and value-class ones, placed after
/// every bucket (methodtablebuilder.cpp:4445 draws the split; :8433 and :8500 place the two
/// groups). The split follows the field's *normalised* metadata element type, so an enum counts
/// as its underlying integer and `IntPtr`/`UIntPtr` count as `ELEMENT_TYPE_I`; every other value
/// type is a value class, including single-field BCL wrappers such as `RuntimeTypeHandle`.
[<RequireQualifiedAccess>]
type FieldStorageClass =
    /// Occupies one slot of the size class its size names. Object references share the
    /// pointer-sized class with other pointer-sized primitives but are placed at its front.
    | Primitive of isObjectReference : bool
    /// Placed after every size-class bucket, in declaration order. `containsReferences` says
    /// whether an object reference is anywhere inside it.
    | ValueClass of containsReferences : bool

/// What placing a field needs to know about the field's type.
type FieldShape =
    {
        /// The type's size, and the alignment it demands of whatever contains it.
        Size : SizeofResult
        StorageClass : FieldStorageClass
    }

    /// Whether storage of the type holds an object reference. A byref is not one.
    member this.ContainsReferences : bool =
        match this.StorageClass with
        | FieldStorageClass.Primitive isObjectReference -> isObjectReference
        | FieldStorageClass.ValueClass containsReferences -> containsReferences

/// An instance field that has yet to be given an offset. `'field` identifies it to the caller.
type FieldToPlace<'field> =
    {
        Field : 'field
        Shape : FieldShape
        /// The raw offset of the field's FieldLayout row (ECMA-335 II.22.16), or `None` if it has none.
        /// Only explicit layout reads it.
        ConfiguredOffset : uint32 option
    }

/// An instance field at its offset from the start of the instance.
type PlacedField<'field> =
    {
        Field : 'field
        Shape : FieldShape
        Offset : int
    }

/// One type of a base chain, with the instance fields *it* declares.
type LevelToPlace<'field> =
    {
        Facts : DeclaredTypeFacts
        /// In declaration order. An inherited field belongs to the level that declares it.
        Fields : FieldToPlace<'field> list
        /// `Some N` for an `[InlineArray(N)]` value type, which must have exactly one field.
        ///
        /// Only the one field is placed. The other elements are not laid out at all: element `i` is
        /// `i` times the *field's* size from the start, because an element access is
        /// `Unsafe.Add(ref Unsafe.As<TBuffer, TElement>(ref buffer), i)`, which never consults the
        /// aggregate. The aggregate's size is a multiple of the rounded element instead, so
        /// `[Auto, InlineArray(3)] struct { S3 }`, over a 3-byte `S3`, is 12 bytes with its elements
        /// at 0, 3 and 6.
        InlineArrayLength : int option
    }

/// What one level of a base chain needs to know about the level below it.
type ParentLayout =
    {
        /// Where this level's own fields start: the parent's `GetNumInstanceFieldBytes()`
        /// (methodtable.inl:151).
        InstanceSize : int
        /// True when the parent ended up on the sequential path — declared `Sequential` *and* not
        /// promoted. CoreCLR's `MethodTable::IsManagedSequential`, which the promotion rule and
        /// `TryGetParentLayoutInfo` (classlayoutinfo.cpp:20-45) both read.
        IsManagedSequential : bool
        /// The parent's alignment requirement, contributed to a sequential or explicit child but
        /// only when the parent is managed-sequential or blittable-explicit (ibid).
        AlignmentRequirement : int
        /// True when the parent was bumped from a computed size of 0 up to 1. Such a parent
        /// contributes 0 to a derived type rather than its padded size, "but ONLY for inheritance
        /// situations" (`TryGetParentLayoutInfo`).
        IsZeroSized : bool
        /// True when the parent, or anything above it in the chain, holds an object reference.
        /// The promotion rule reads the *parent's* GC-ness as well as the type's own
        /// (`hasGCFields`, methodtablebuilder.cpp:8179).
        ContainsReferences : bool
    }

/// Why a type's instance fields cannot be placed. CoreCLR refuses to load the type, except in the last
/// case.
[<RequireQualifiedAccess>]
type InstancePlacementRefusal<'field> =
    /// An explicit-layout type's FieldLayout rows are refused.
    | ExplicitOffset of ExplicitFieldOffsetRefusal<'field>
    /// The instance is too large: `TypeLoadException`, `IDS_CLASSLOAD_FIELDTOOLARGE`, naming the type.
    ///
    /// An auto-layout type or an inline array may have at most `FIELD_OFFSET_LAST_REAL_OFFSET` bytes.
    /// Any other value type may have up to `Int32.MaxValue`, if none of its fields starts too far in.
    | InstanceTooLarge
    /// A field of a sequential-layout type starts beyond `FIELD_OFFSET_LAST_REAL_OFFSET`, the largest
    /// offset a `FieldDesc` can hold: a `TypeLoadException` carrying only `COR_E_TYPELOAD`
    /// (`FieldDesc::SetOffset`, from `SetFieldOffsets`).
    | OffsetTooLarge of field : 'field
    /// The end of a field of a sequential-layout type does not fit in 32 bits: `OutOfMemoryException`
    /// (`COMPlusThrowOM` in `CalculateOffsetsForSequentialLayout`).
    | SizeOverflows
    /// A field of a type with sequential or explicit layout demands an alignment that is not a power of
    /// two: `InvalidProgramException` (`InitializeLayoutFieldInfoArray`, classlayoutinfo.cpp). Only an
    /// auto-layout inline array demands one.
    | OddAlignment of field : 'field * alignment : int
    /// The `ClassLayout` row of a type with sequential or explicit layout gives a packing size that is neither
    /// zero nor a power of two up to 128: `BadImageFormatException`, or `TypeLoadException` if it does not
    /// fit in a byte (`HasLayoutMetadata`, methodtablebuilder.cpp).
    | InvalidPacking of packing : int
    /// PawPrint does not know what CoreCLR makes of a type this large.
    | Unmodelled of reason : string

[<RequireQualifiedAccess>]
module InstancePlacementRefusal =

    /// The same refusal, naming the field differently.
    let map (f : 'field -> 'other) (refusal : InstancePlacementRefusal<'field>) : InstancePlacementRefusal<'other> =
        match refusal with
        | InstancePlacementRefusal.ExplicitOffset refusal ->
            InstancePlacementRefusal.ExplicitOffset (ExplicitFieldOffsetRefusal.map f refusal)
        | InstancePlacementRefusal.InstanceTooLarge -> InstancePlacementRefusal.InstanceTooLarge
        | InstancePlacementRefusal.OffsetTooLarge field -> InstancePlacementRefusal.OffsetTooLarge (f field)
        | InstancePlacementRefusal.SizeOverflows -> InstancePlacementRefusal.SizeOverflows
        | InstancePlacementRefusal.OddAlignment (field, alignment) ->
            InstancePlacementRefusal.OddAlignment (f field, alignment)
        | InstancePlacementRefusal.InvalidPacking packing -> InstancePlacementRefusal.InvalidPacking packing
        | InstancePlacementRefusal.Unmodelled reason -> InstancePlacementRefusal.Unmodelled reason

    /// What CoreCLR does, for a refusal message naming the type as `typeName`.
    let describe (typeName : string) (refusal : InstancePlacementRefusal<string>) : string =
        match refusal with
        | InstancePlacementRefusal.ExplicitOffset refusal -> ExplicitFieldOffsetRefusal.describe id typeName refusal
        | InstancePlacementRefusal.InstanceTooLarge ->
            $"an instance of %s{typeName} is too large; CoreCLR refuses to load the type with TypeLoadException (IDS_CLASSLOAD_FIELDTOOLARGE)"
        | InstancePlacementRefusal.OffsetTooLarge field ->
            $"field %s{field} of %s{typeName} would start beyond FIELD_OFFSET_LAST_REAL_OFFSET (%d{FIELD_OFFSET_LAST_REAL_OFFSET}); CoreCLR refuses to load the type with TypeLoadException (COR_E_TYPELOAD, FieldDesc::SetOffset)"
        | InstancePlacementRefusal.SizeOverflows ->
            $"the size of %s{typeName} overflows 32 bits; CoreCLR refuses to load the type with OutOfMemoryException (CalculateOffsetsForSequentialLayout, classlayoutinfo.cpp)"
        | InstancePlacementRefusal.OddAlignment (field, alignment) ->
            $"field %s{field} of %s{typeName} demands an alignment of %d{alignment}, which is not a power of two; CoreCLR refuses to load the type with InvalidProgramException (InitializeLayoutFieldInfoArray, classlayoutinfo.cpp)"
        | InstancePlacementRefusal.InvalidPacking packing ->
            $"%s{typeName} declares a packing size of %d{packing}, which is neither zero nor a power of two up to 128; CoreCLR refuses to load the type with BadImageFormatException, or with TypeLoadException if it is over 255"
        | InstancePlacementRefusal.Unmodelled reason -> $"%s{typeName} has %s{reason}"

/// Where CoreCLR's `MethodTableBuilder` places a type's instance fields, and the size and alignment
/// that gives the type. This is arithmetic over the fields' shapes: it reads no metadata, and knows
/// nothing of the values the fields hold.
[<RequireQualifiedAccess>]
module InstanceFieldPlacement =

    /// How auto layout buckets a field: `FieldStorageClass`, with a primitive's size as the power of
    /// two that names its bucket.
    [<RequireQualifiedAccess>]
    type private AutoSizeClass =
        | Primitive of log2Size : int * isObjectReference : bool
        | ValueClass

    let private autoSizeClass (shape : FieldShape) : AutoSizeClass =
        match shape.StorageClass with
        | FieldStorageClass.ValueClass _ -> AutoSizeClass.ValueClass
        | FieldStorageClass.Primitive isObjectReference ->
            let log2Size =
                match shape.Size.Size with
                | 1 -> 0
                | 2 -> 1
                | 4 -> 2
                | 8 -> 3
                | other ->
                    failwith
                        $"InstanceFieldPlacement.autoSizeClass: a primitive field has %d{other} bytes, but CoreCLR's auto layout only buckets sizes 1, 2, 4 and 8 (MAX_LOG2_PRIMITIVE_FIELD_SIZE = %d{LOG2_NATIVE_INT_SIZE})"

            AutoSizeClass.Primitive (log2Size, isObjectReference)

    /// The alignment a field of this shape demands of a type with sequential or explicit layout, before
    /// `Pack` caps it (`GetFieldPlacementInfo`, classlayoutinfo.cpp). A value type holding references
    /// demands a pointer's, whatever its own alignment.
    let private fieldAlignment (shape : FieldShape) : int =
        match shape.StorageClass with
        | FieldStorageClass.ValueClass true -> NATIVE_INT_SIZE
        | FieldStorageClass.ValueClass false
        | FieldStorageClass.Primitive _ -> shape.Size.Alignment

    /// CoreCLR's `ALIGN_UP`, by which auto layout rounds.
    ///
    /// This is not `roundUpToAlignment` when `alignment` is not a power of two, which an auto-layout
    /// `[InlineArray(N)]` can make it (see `inlineArraySize`): `alignUp 3 1` is 1.
    let private alignUp (alignment : int) (value : int) : int =
        (value + (alignment - 1)) &&& ~~~(alignment - 1)

    /// Port of CoreCLR's `MethodTableBuilder::HandleAutoLayout` (methodtablebuilder.cpp:8266), without
    /// the 32-bit-only offset bias, the sizing at its tail (`autoLayoutSize`) or the inline-array
    /// extension (`inlineArraySize`).
    ///
    /// CoreCLR routes *every* value type containing GC references through auto layout, whatever
    /// `LayoutKind` the metadata declares (`PlaceInstanceFields`, methodtablebuilder.cpp:8212),
    /// which is why this takes no `Layout`: auto layout ignores both `Pack` and an explicit
    /// `Size`. Bucketing is not cosmetic — a declared-order walk cannot fit `{byte; object; byte}`
    /// into the 16 bytes CoreCLR gives it, because it has no way to make the two bytes adjacent,
    /// and the resulting size is visible to `sizeof` and to array element stride.
    let private placeAuto (startOffset : int) (fields : FieldToPlace<'field> list) : PlacedField<'field> list * int =
        let classified =
            fields
            |> List.map (fun field -> field, autoSizeClass field.Shape)
            |> Array.ofList

        // Object references share the pointer-sized class with other pointer-sized primitives,
        // so they are counted into it here and split back out below.
        let slotsInClass = Array.zeroCreate<int> (LOG2_NATIVE_INT_SIZE + 1)
        let mutable objectReferenceCount = 0

        for _, cls in classified do
            match cls with
            | AutoSizeClass.Primitive (log2Size, isObjectReference) ->
                slotsInClass.[log2Size] <- slotsInClass.[log2Size] + 1

                if isObjectReference then
                    objectReferenceCount <- objectReferenceCount + 1
            | AutoSizeClass.ValueClass -> ()

        // Fields the back-fill pass below places out of band, by index into `classified`.
        let backFilled : int option array = Array.create classified.Length None

        let mutable cursor = startOffset

        // "Place small fields first if the parent has a number of field bytes that is not aligned"
        // (methodtablebuilder.cpp:8347-8428). A derived type whose parent ends mid-word tries to
        // fill that gap with its own small fields before starting the largest-first regions, so
        // `class B { byte A; } class D : B { long L; byte C; int N; }` really does put `C` at 1.
        //
        // Only a chain reaches this: with no parent the cursor starts at 0, which is aligned.
        //
        // Note what this pass can *never* move: an object reference. The loop is bounded by
        // `i < MAX_LOG2_PRIMITIVE_FIELD_SIZE` and only ever narrows `i` downwards, so it considers
        // the byte, short and int classes and never the pointer-sized one. CoreCLR has two pieces
        // of machinery guarding exactly that case -- an `i == LOG2SLOT` check that aborts the whole
        // pass rather than reordering GC fields (:8391-8402), and an in-tree `TODO` at :8370-8379
        // about the class scan counting references it may not then use -- and on a 64-bit target
        // both are unreachable, because `LOG2SLOT` is `LOG2_PTRSIZE` = 3 and the loop bound is also
        // 3. They matter only where `LOG2SLOT < MAX_LOG2_PRIMITIVE_FIELD_SIZE`, i.e. on 32-bit.
        // Neither is ported: an unreachable branch is one no test can hold honest.
        if cursor % NATIVE_INT_SIZE <> 0 then
            let mutable i = 0
            let mutable exhausted = false

            while not exhausted && i < LOG2_NATIVE_INT_SIZE do
                if cursor % (1 <<< (i + 1)) = 0 then
                    i <- i + 1
                else

                // Nothing to gain unless some *bigger* field would otherwise be placed first.
                let mutable bigger = i + 1

                while bigger <= LOG2_NATIVE_INT_SIZE && slotsInClass.[bigger] = 0 do
                    bigger <- bigger + 1

                if bigger > LOG2_NATIVE_INT_SIZE then
                    exhausted <- true
                else

                // Fall back to the largest class that still fits in the gap.
                let mutable smaller = i

                while smaller >= 0 && slotsInClass.[smaller] = 0 do
                    smaller <- smaller - 1

                if smaller < 0 then
                    exhausted <- true
                else

                i <- smaller

                // The first unplaced field of that class. One exists: `slotsInClass` counts
                // exactly the unplaced ones, and the scan above chose `i` because that count is
                // non-zero -- so a miss here means the counter and the array have drifted apart,
                // which is a bug in this function rather than a shape to tolerate.
                let mutable chosen = -1
                let mutable candidate = 0

                while chosen < 0 && candidate < classified.Length do
                    if backFilled.[candidate].IsNone then
                        match snd classified.[candidate] with
                        | AutoSizeClass.Primitive (log2Size, _) when log2Size = i -> chosen <- candidate
                        | _ -> ()

                    candidate <- candidate + 1

                if chosen < 0 then
                    failwith
                        $"InstanceFieldPlacement.placeAuto: back-filling wanted a field of size class %d{i}, of which %d{slotsInClass.[i]} are recorded as unplaced, but none was found among the %d{classified.Length} fields"

                cursor <- alignUp (1 <<< i) cursor
                backFilled.[chosen] <- Some cursor
                cursor <- cursor + (1 <<< i)
                slotsInClass.[i] <- slotsInClass.[i] - 1
                i <- i + 1

        // Each size class gets one contiguous region, largest class first.
        let nextInClass = Array.zeroCreate<int> (LOG2_NATIVE_INT_SIZE + 1)

        for log2Size in LOG2_NATIVE_INT_SIZE .. -1 .. 0 do
            if slotsInClass.[log2Size] > 0 then
                let slotSize = 1 <<< log2Size
                let start = alignUp slotSize cursor
                nextInClass.[log2Size] <- start
                cursor <- start + (slotsInClass.[log2Size] * slotSize)

        // Object references take the front of the pointer-sized region; any non-GC pointer-sized
        // primitives follow them.
        let mutable nextObjectReference = nextInClass.[LOG2_NATIVE_INT_SIZE]

        nextInClass.[LOG2_NATIVE_INT_SIZE] <-
            nextInClass.[LOG2_NATIVE_INT_SIZE] + (objectReferenceCount * NATIVE_INT_SIZE)

        // Value-class fields follow every bucket, in declaration order.
        let mutable nextValueClass = cursor

        let placed =
            classified
            |> Array.mapi (fun index (field, cls) ->
                let size = field.Shape.Size

                let offset =
                    match backFilled.[index] with
                    | Some offset -> offset
                    | None ->

                    match cls with
                    | AutoSizeClass.Primitive (_, true) ->
                        let offset = nextObjectReference
                        nextObjectReference <- offset + NATIVE_INT_SIZE
                        offset
                    | AutoSizeClass.Primitive (log2Size, false) ->
                        let offset = nextInClass.[log2Size]
                        nextInClass.[log2Size] <- offset + (1 <<< log2Size)
                        offset
                    | AutoSizeClass.ValueClass ->
                    // A value class that itself contains GC references is placed at pointer
                    // alignment rather than at its own, possibly wider, alignment
                    // (methodtablebuilder.cpp:8523). That is what keeps a struct holding both a
                    // reference and an `Int128` on an 8-byte rather than 16-byte boundary inside
                    // its enclosing type.
                    //
                    // `Int128` demands 16 (`DeclaredTypeFacts.nominalAlignment`), so a struct
                    // holding both a reference and an `Int128` would land at 16 rather than 8 if
                    // this inherited the field's own alignment. `GcWideOuter` in
                    // `sourcesPure/StructLayoutInt128Alignment.cs` is 40 bytes on real .NET
                    // precisely because of this arm, and would be 48 without it.
                    let alignment =
                        if field.Shape.ContainsReferences then
                            NATIVE_INT_SIZE
                        else
                            size.Alignment

                    let offset = alignUp alignment nextValueClass
                    nextValueClass <- offset + size.Size
                    offset

                {
                    Field = field.Field
                    Shape = field.Shape
                    Offset = offset
                }
            )

        // `dwNumInstanceFieldBytes` before any value-class rounding (methodtablebuilder.cpp:8566):
        // the cursor after the last value class, or after the last primitive region if there are
        // none. Back-filled fields sit in a gap below it and so never extend it. Returned rather
        // than recomputed from the placements because a level that declares no fields of its own
        // must report its parent's size, and `max (offset + size)` over an empty list is 0.
        placed |> List.ofArray, nextValueClass

    /// The size and alignment CoreCLR gives an `[InlineArray(N)]` type, from the layout its one
    /// element received.
    ///
    /// CoreCLR never lays the slots out together. It lays out the single declared field, sizes
    /// *that* completely — the value-class rounding at the tail of `HandleAutoLayout` on the auto
    /// route (methodtablebuilder.cpp:8574-8607), `AlignSize` on the sequential one
    /// (classlayoutinfo.cpp) — and only then multiplies by N (`PlaceInstanceFields` :8612 and
    /// `HandleSequentialLayout` :8663). The size is therefore N copies of the *rounded* element,
    /// which differs from rounding the run once exactly when an element's size is not already a
    /// multiple of its alignment: three 3-byte elements are 12 bytes on the auto route rather than
    /// 9, and three of a `[StructLayout(Sequential, Size = 5)]` element are 24 rather than 15.
    ///
    /// Note this is the *size* only. Where the elements sit is a separate question with a different
    /// answer — `sizeof(element)` apart, so the last element can end well short of the size; see
    /// `LevelToPlace.InlineArrayLength`.
    ///
    /// The alignment is the subtler half, and only the auto route has anything to decide. A
    /// sequential type `HasLayout()`, so `MethodTable::GetFieldAlignmentRequirement`
    /// (methodtable.cpp:8853) answers from its `EEClassLayoutInfo` — derived from the one field,
    /// and untouched by the multiplication. An auto type has no layout metadata, so the same
    /// function answers from the *class*: the custom alignment if one was recorded, and otherwise
    /// `min(GetNumInstanceFieldBytes(), TARGET_POINTER_SIZE)`. Both halves of that matter
    /// here, because the recording test is `minAlign != min(elementSize, TARGET_POINTER_SIZE)`
    /// (:8598) and runs *before* the multiplication while the fallback reads the size *after* it:
    ///
    /// * `[Auto, InlineArray(3)] struct { S3 }` — element 3 bytes, `minAlign` 4, so 4 != 3 and the
    ///   custom alignment is recorded. The type is 4-aligned.
    /// * `[Auto, InlineArray(3)] struct { int }` — element 4 bytes, `minAlign` 4, so nothing is
    ///   recorded and the answer is `min(12, 8)` = 8. The type is 8-aligned despite every element
    ///   in it being 4-aligned, which moves it inside a containing struct.
    ///
    /// The fallback is not always a power of two: `[Auto, InlineArray(3)] struct { byte }` reports
    /// 3, and `{ short }` reports 6. Those really are the numbers real .NET computes — it then
    /// fails to *use* such a type, with `InvalidProgramException` from the JIT — so they are
    /// modelled rather than rounded away.
    /// PawPrint has no JIT to refuse them, so a guest that declares one gets the layout CoreCLR
    /// computed instead of the crash CoreCLR would produce; see `docs/divergences.md`.
    let private inlineArraySize
        (governedByAuto : bool)
        (elementUnrounded : int)
        (elementSize : int)
        (elementAlignment : int)
        (repeat : int)
        : int * int
        =
        let total = elementSize * repeat

        let alignment =
            if not governedByAuto then
                elementAlignment
            elif elementAlignment <> min elementUnrounded NATIVE_INT_SIZE then
                elementAlignment
            else
                min total NATIVE_INT_SIZE

        total, alignment

    /// Whether CoreCLR's auto-layout algorithm governs a type, given the layout kind PawPrint
    /// applies to it (`TypeLayoutKind.applied`), whether its own fields are placed at their
    /// FieldLayout rows, and two facts about its chain.
    ///
    /// Two routes reach auto layout (`MethodTableBuilder::PlaceInstanceFields`,
    /// methodtablebuilder.cpp:8212): the type declares it, or the type declares `Sequential` and
    /// holds GC references, which promotes it. Explicit layout is never promoted.
    ///
    /// An `[InlineArray(N)]` type is routed by this function like any other, because CoreCLR routes
    /// it like any other: the repeat count is applied to the size the chosen route computes for the
    /// type's *one* declared field (`inlineArraySize`), not to the choice of route.
    ///
    /// `containsReferences` is the *chain's* answer, not the level's: CoreCLR's `hasGCFields` is
    /// `(pParentMT && pParentMT->ContainsGCPointers()) || <own fields hold one>`
    /// (methodtablebuilder.cpp:8179), so a reference anywhere below promotes this level too.
    /// `parentIsNonSequential` is the other half of the same rule and has no counterpart in the
    /// fields at all: a `Sequential` type whose parent is not managed-sequential is promoted
    /// however blittable it is (:8213). `[Explicit] XB` -> `[Sequential] XD` is the shape, and it
    /// is the only route into that arm with no GC reference in sight.
    let private autoLayoutGoverns
        (layoutKind : TypeLayoutKind)
        (containsReferences : bool)
        (parentIsNonSequential : bool)
        : bool
        =
        match layoutKind with
        | TypeLayoutKind.Auto -> true
        | TypeLayoutKind.Sequential -> containsReferences || parentIsNonSequential
        | TypeLayoutKind.Explicit -> false

    /// The size and alignment CoreCLR's auto layout gives a value class, from the tail of
    /// `MethodTableBuilder::HandleAutoLayout` (methodtablebuilder.cpp:8500-8605).
    ///
    /// `Pack` and `Size` are not parameters because auto layout reads neither.
    ///
    /// <code>
    /// largestAlignmentRequirement = max over fields of
    ///     value class holding references -> TARGET_POINTER_SIZE   (:8523)
    ///     value class otherwise          -> its own alignment     (:8532)
    ///     anything else                  -> TARGET_POINTER_SIZE   (:8554, "non-value-type
    ///                                                              fields always require
    ///                                                              pointer alignment")
    /// size = max 1 (end of the last field)                        (:8572)
    /// minAlign = if size > POINTER then (holdsReferences ? POINTER : largestAlignmentRequirement)
    ///            else the smallest power of two >= size           (:8586)
    /// size = roundUp minAlign size                                (:8602)
    /// </code>
    ///
    /// The reported alignment is `minAlign`. `MethodTable::GetFieldAlignmentRequirement`
    /// (methodtable.cpp:8853) reads the recorded custom alignment when there is one and otherwise
    /// `min(size, POINTER)` — but the custom one is recorded exactly when those two differ
    /// (:8596), so `minAlign` is the answer either way. That first branch of
    /// `GetFieldAlignmentRequirement` — `HasLayout()` — never applies here: a type reaching auto
    /// layout by declaring it has no layout metadata at all (`HasLayoutMetadata` is false for
    /// `IsTdAutoLayout`, methodtablebuilder.cpp:12546), and one reaching it by GC promotion is
    /// sized by this same rule.
    ///
    /// The `largestAlignmentRequirement` value-class arm is the reason a type of all-value-class
    /// fields can stay narrowly aligned: `[Auto] struct { S3 x, y, z; }` over a 3-byte sequential
    /// `S3` is 9 bytes with alignment 1 on real .NET, where the same shape with a single `byte`
    /// field in it would be 16 with alignment 8.
    ///
    /// All of that rounding is inside `if (IsValueClass())` (:8574-8607), so a *reference* type's
    /// instance size is the raw cursor: `class B { byte A; } class M : B { int I; } class D : M {
    /// object O; byte Z; }` really is 17 bytes, and `M` really is 8 rather than 16. That is not a
    /// curiosity -- it is the number a derived type starts its own fields at, so rounding it would
    /// move every inherited field in the chain.
    let private autoLayoutSize (isValueType : bool) (unrounded : int) (fields : PlacedField<'field> list) : int * int =
        let largestAlignmentRequirement =
            (1, fields)
            ||> List.fold (fun acc field ->
                let required =
                    match field.Shape.StorageClass with
                    | FieldStorageClass.ValueClass true -> NATIVE_INT_SIZE
                    | FieldStorageClass.ValueClass false -> field.Shape.Size.Alignment
                    | FieldStorageClass.Primitive _ -> NATIVE_INT_SIZE

                max acc required
            )

        let holdsReferences =
            fields |> List.exists (fun field -> field.Shape.ContainsReferences)

        if not isValueType then
            unrounded, max 1 largestAlignmentRequirement
        else

        // "Like C++ we enforce that there can be no 0 length structures. Thus for a value class
        // with no fields, we 'pad' the length to be 1" (methodtablebuilder.cpp:8572).
        let unrounded = max 1 unrounded

        let minAlign =
            if unrounded > NATIVE_INT_SIZE then
                if holdsReferences then
                    NATIVE_INT_SIZE
                else
                    largestAlignmentRequirement
            else
                // "if the size is smaller than void* round it up to next power of two"
                let mutable candidate = 1

                while candidate < unrounded do
                    candidate <- candidate * 2

                candidate

        alignUp minAlign unrounded, minAlign

    /// Place one level of a base chain, starting at the parent's instance size, and report what
    /// the *next* level down needs to know.
    ///
    /// This is the whole of the base-chain fix: layout is per-declaring-type, so an inherited
    /// field's offset depends on the type that declares it and on the chain below it, never on
    /// what derives from it (issue #994).
    ///
    /// `parent` is `None` for a type with no base, and for one whose base is `System.Object` or
    /// `System.ValueType`: CoreCLR's `hasNonTrivialParent` (`PlaceInstanceFields`) counts neither.
    ///
    /// The `ParentLayout` is what the fields come to. `instanceSize` is what the type itself is, which can demand
    /// more alignment than its fields do.
    ///
    /// The placed fields are in declaration order. The error is the first refusal CoreCLR reaches. A
    /// level this does not know how to lay out, or that is not consistent with itself, stops the run;
    /// `describe` names it there.
    let placeLevel
        (describe : unit -> string)
        (parent : ParentLayout option)
        (level : LevelToPlace<'field>)
        : Result<PlacedField<'field> list * ParentLayout, InstancePlacementRefusal<'field>>
        =
        let layoutKind = level.Facts.LayoutKind
        let layout = level.Facts.Layout
        let fields = level.Fields

        let minimumSize, packingSize =
            match layout with
            | Layout.Custom (size = size ; packingSize = packing) ->
                size, if packing = 0 then DEFAULT_PACKING_SIZE else packing
            | Layout.Default -> 0, DEFAULT_PACKING_SIZE

        // An auto-layout type's row is not read.
        let packingIsValid =
            layoutKind = TypeLayoutKind.Auto
            || (packingSize <= 128 && System.Numerics.BitOperations.IsPow2 packingSize)

        if not packingIsValid then
            Error (InstancePlacementRefusal.InvalidPacking packingSize)
        else

        // Where this level's own fields begin. A parent that was bumped from a computed size of 0
        // up to 1 contributes 0 instead, "but ONLY for inheritance situations"
        // (`TryGetParentLayoutInfo`, classlayoutinfo.cpp:20-45).
        let startOffset =
            match parent with
            | None -> 0
            | Some parent -> if parent.IsZeroSized then 0 else parent.InstanceSize

        // What the parent is, padding included.
        let parentSize =
            match parent with
            | None -> 0
            | Some parent -> parent.InstanceSize

        let parentReferences =
            match parent with
            | None -> false
            | Some parent -> parent.ContainsReferences

        let parentIsNonSequential =
            match parent with
            | None -> false
            | Some parent -> not parent.IsManagedSequential

        // `TryGetParentLayoutInfo` (classlayoutinfo.cpp:20-45) hands the parent's alignment on only
        // when the parent `IsManagedSequential() || (HasExplicitFieldOffsetLayout() &&
        // IsBlittable())`. "Has layout metadata" is *not* the test: a type that declared
        // `Sequential` but was promoted to auto layout for holding references keeps its layout
        // metadata and still contributes nothing, because auto layout gave it no alignment
        // requirement to give.
        //
        // The blittable-explicit half is not modelled -- PawPrint has no blittability notion -- and
        // is unreachable from here anyway: a sequential or explicit child of an explicit parent is
        // promoted to auto (the parent is not managed-sequential), and auto layout never reads
        // this.
        //
        // As with `containsReferences` above, no test tells `IsManagedSequential` here apart from
        // "has layout metadata", and again it is the rule's shape rather than the corpus: reaching
        // the sequential path from a declared-`Sequential` level *requires* the parent to be
        // managed-sequential, so the two agree wherever this is read. They diverge only for a
        // declared-`Explicit` level over a promoted parent, which needs a three-level chain and a
        // measurement this branch does not have. `IsManagedSequential` is what CoreCLR tests.
        let parentAlignment =
            match parent with
            | None -> 0
            | Some parent ->
                if parent.IsManagedSequential then
                    parent.AlignmentRequirement
                else
                    0

        // The level's own fields when CoreCLR places them at their FieldLayout rows: exactly when the
        // type declares explicit layout. Auto- and sequential-layout types load with rows of any value
        // and ignore them (measured in `TestFabricatedFieldLayoutOffset`), so their fields are placed
        // as if they had none. An explicit-layout level with no instance fields of its own places nothing.
        let explicitFields =
            match layoutKind, fields with
            | TypeLayoutKind.Explicit, _ :: _ -> Some fields
            | TypeLayoutKind.Explicit, []
            | TypeLayoutKind.Auto, _
            | TypeLayoutKind.Sequential, _ -> None

        // `hasGCFields = (pParentMT && pParentMT->ContainsGCPointers()) || <own>`
        // (methodtablebuilder.cpp:8179).
        //
        // No test kills the `parentReferences` disjunct, and that is a property of the rule rather
        // than a gap in the corpus. For a declared-`Sequential` level it is strictly redundant: a
        // parent holding references was itself promoted to auto layout, so it is not
        // managed-sequential, so `parentIsNonSequential` below already fires. We follow the rule,
        // not the coincidence.
        let containsReferences =
            parentReferences
            || (fields |> List.exists (fun field -> field.Shape.ContainsReferences))

        // `ValidateExplicitLayout` (methodtablebuilder.cpp) sizes an explicit-layout class as its parent and its
        // own fields come to: neither a declared `Size`, nor rounding, nor the limits below apply. With no
        // fields it is its parent.
        if
            layoutKind = TypeLayoutKind.Explicit
            && not level.Facts.IsValueType
            && fields.IsEmpty
        then
            let next =
                {
                    InstanceSize = parentSize
                    IsManagedSequential = false
                    AlignmentRequirement = max 1 (min packingSize parentAlignment)
                    // Decided before `ValidateExplicitLayout`, and so with the declared size.
                    IsZeroSized = startOffset = 0 && minimumSize = 0
                    ContainsReferences = containsReferences
                }

            Ok ([], next)
        else

        let governedByAuto =
            autoLayoutGoverns layoutKind containsReferences parentIsNonSequential

        // CoreCLR lays out an `[InlineArray(N)]` type's one declared field, sizes that completely, and
        // multiplies the result by N: see `inlineArraySize`.
        match level.InlineArrayLength with
        | None -> ()
        | Some repeat ->
            if repeat < 1 then
                failwith
                    $"InstanceFieldPlacement.placeLevel: %s{describe ()} is an inline array of %d{repeat} elements; CoreCLR refuses to load such a type (IDS_CLASSLOAD_INLINE_ARRAY_LENGTH), so the caller should already have rejected it"

            match fields with
            | [ _ ] -> ()
            | _ ->
                failwith
                    $"InstanceFieldPlacement.placeLevel: %s{describe ()} is an inline array of %d{repeat} elements but has %d{fields.Length} instance fields to repeat, not one"

            if explicitFields.IsSome then
                failwith
                    $"InstanceFieldPlacement.placeLevel: %s{describe ()} is an inline array with explicit layout; CoreCLR refuses to load such a type (IDS_CLASSLOAD_INLINE_ARRAY_EXPLICIT), so the caller should already have rejected it"

            // A value type has no non-trivial parent, and CoreCLR refuses an inline array which
            // declares a `ClassSize`. Both would otherwise silently change what the multiplication is
            // applied to.
            if startOffset <> 0 then
                failwith
                    $"InstanceFieldPlacement.placeLevel: %s{describe ()} is an inline array but inherits %d{startOffset} bytes from a base chain; CoreCLR reads `[InlineArray]` only inside the value-type branch of PlaceInstanceFields, so such a type has no non-trivial parent"

            if minimumSize > 0 then
                failwith
                    $"InstanceFieldPlacement.placeLevel: %s{describe ()} is an inline array with a declared ClassLayout.Size of %d{minimumSize}; CoreCLR refuses to load such a type (IDS_CLASSLOAD_INLINE_ARRAY_EXPLICIT_SIZE), so the caller should already have rejected it"

        // CoreCLR looks at the alignments, each capped by `Pack`, before it places anything.
        let oddlyAligned =
            if governedByAuto then
                None
            else
                fields
                |> List.tryPick (fun field ->
                    let alignment = min (fieldAlignment field.Shape) packingSize

                    if System.Numerics.BitOperations.IsPow2 alignment then
                        None
                    else
                        Some (InstancePlacementRefusal.OddAlignment (field.Field, alignment))
                )

        match oddlyAligned with
        | Some refusal -> Error refusal
        | None ->

        let placed =
            match explicitFields with
            | None when governedByAuto ->
                // Either the type declares `LayoutKind.Auto`, or it declares `Sequential` and is
                // promoted -- for holding GC references, or for having a parent that is not
                // managed-sequential. Declared field order and any `Pack`/`Size` request are both
                // discarded here; explicit layout is never promoted.
                //
                // The sizes alone, without any padding, are as much as the instance can fall short of.
                // Within the limit, nothing below can overflow.
                let sizes =
                    (int64<int> startOffset, fields)
                    ||> List.fold (fun total field -> total + int64<int> field.Shape.Size.Size)

                // No field demands more than `DEFAULT_PACKING_SIZE`, so this bounds the padding too.
                let mostPadded =
                    sizes + int64<int> (fields.Length + 1) * int64<int> DEFAULT_PACKING_SIZE

                if mostPadded > int64<uint32> System.UInt32.MaxValue then
                    Error (
                        InstancePlacementRefusal.Unmodelled
                            $"auto layout and about %d{sizes} bytes of fields. CoreCLR adds them up in 32 bits without checking for overflow (HandleAutoLayout, methodtablebuilder.cpp), and PawPrint does not model what that gives"
                    )
                elif sizes > FIELD_OFFSET_LAST_REAL_OFFSET then
                    Error InstancePlacementRefusal.InstanceTooLarge
                else
                    let placed, unrounded = placeAuto startOffset fields
                    Ok (placed, int64<int> unrounded)
            | None ->
                // Sequential layout: declared order, each field at its own alignment capped by
                // `Pack`, continuing from where the parent's fields ended.
                let finalOffset, placed =
                    ((int64<int> startOffset, []), fields)
                    ||> List.fold (fun (currentOffset, acc) field ->
                        let size = field.Shape.Size
                        let alignmentCap = int64<int> (min (fieldAlignment field.Shape) packingSize)
                        let error = currentOffset % alignmentCap

                        let alignedOffset =
                            if error > 0L then
                                currentOffset + (alignmentCap - error)
                            else
                                currentOffset

                        alignedOffset + int64<int> size.Size, (field, alignedOffset) :: acc
                    )

                let placed = List.rev placed

                // CoreCLR checks every sum for overflow before it stores any field's offset.
                if finalOffset > int64<uint32> System.UInt32.MaxValue then
                    Error InstancePlacementRefusal.SizeOverflows
                else

                match
                    placed
                    |> List.tryFind (fun (_, offset) -> offset > FIELD_OFFSET_LAST_REAL_OFFSET)
                with
                | Some (field, _) -> Error (InstancePlacementRefusal.OffsetTooLarge field.Field)
                | None ->

                let placed =
                    placed
                    |> List.map (fun (field, offset) ->
                        {
                            Field = field.Field
                            Shape = field.Shape
                            Offset = int<int64> offset
                        }
                    )

                Ok (placed, finalOffset)

            | Some explicitFields ->
                // CoreCLR's own checks of the rows come first (`ReadOffsetsForExplicitLayout`, whose
                // parent size is this level's start).
                match
                    explicitFields
                    |> List.map (fun field -> field.Field, uint32 field.Shape.Size.Size, field.ConfiguredOffset)
                    |> ExplicitFieldOffsets.place (uint32 startOffset)
                with
                | Error refusal -> Error (InstancePlacementRefusal.ExplicitOffset refusal)
                | Ok offsets ->

                // Explicit layout. A declared `FieldOffset` is relative to this type's own
                // *instance slice*, so with a non-trivial parent it is biased -- but not by the
                // parent's size, which is what the obvious reading of
                // `ReadOffsetsForExplicitLayout` (classlayoutinfo.cpp) would give. Measured on
                // real .NET, `[Explicit] class D : P { [FieldOffset(0)] int A; }` puts `A` at
                // *twice* the parent's instance size:
                //
                //     parent 4 bytes  -> A@8       parent 8 bytes  -> A@16
                //     parent 16 bytes -> A@32      no parent       -> A@0
                //
                // and a further level below sees twice that again. CoreCLR appears to apply the
                // bias twice: once in `ReadOffsetsForExplicitLayout`, which adds
                // `cbAdjustedParentLayoutSize` to each declared offset, and again in
                // `ValidateExplicitLayout`'s "fixup the offset to include parent as current
                // offsets are relative to instance slice" (methodtablebuilder.cpp:9053-9125),
                // by which point they are already absolute.
                //
                // That is very likely an upstream bug, and reproducing a suspected upstream bug
                // from four data points -- in a shape no guest has ever reached here -- would be
                // guessing. Refuse instead.
                if parentSize <> 0 then
                    failwith
                        $"InstanceFieldPlacement.placeLevel: refusing to lay out explicit-layout type %s{describe ()}, which declares %d{explicitFields.Length} field offset(s) of its own and inherits %d{parentSize} bytes from its base chain. Real .NET biases such a type's declared offsets by *twice* the parent's instance size (measured: parent 4 -> first field at 8, parent 8 -> 16, parent 16 -> 32), which looks like a double-application of `cbAdjustedParentLayoutSize` between `ReadOffsetsForExplicitLayout` and `ValidateExplicitLayout`'s fixup (methodtablebuilder.cpp:9053-9125). PawPrint does not model that; see issue #994"

                let placed =
                    // `ExplicitFieldOffsets.place` keeps the fields' order.
                    (explicitFields, offsets)
                    ||> List.map2 (fun field (_, offset) ->
                        {
                            Field = field.Field
                            Shape = field.Shape
                            Offset = offset
                        }
                    )

                let finalOffset =
                    (int64<int> startOffset, placed)
                    ||> List.fold (fun maxEnd field ->
                        max maxEnd (int64<int> field.Offset + int64<int> field.Shape.Size.Size)
                    )

                Ok (placed, finalOffset)

        match placed with
        | Error refusal -> Error refusal
        | Ok (placed, unrounded) ->

        let roundUp (alignment : int) (value : int64) : int64 =
            let error = value % int64<int> alignment

            if error = 0L then
                value
            else
                value + (int64<int> alignment - error)

        let size, alignment, isZeroSized =
            if governedByAuto then
                // Within the limit but for the rounding, or placing would have refused it.
                let size, alignment =
                    autoLayoutSize level.Facts.IsValueType (int<int64> unrounded) placed

                int64<int> size, alignment, false
            else

            // `alignmentRequirement = max(max(1, min(packingSize, parentAlignmentRequirement)),
            // fieldsAlignmentRequirement)` (classlayoutinfo.cpp), shared by the sequential and
            // explicit paths.
            let alignment =
                placed
                |> List.fold (fun maxAlign field -> max maxAlign (min (fieldAlignment field.Shape) packingSize)) 1
                |> max (min packingSize parentAlignment)

            // A declared `ClassLayout.Size` and the alignment rounding are alternatives, and the
            // declared size is a floor *relative to the parent*:
            // `max(classSizeInMetadata + parentSize, lastFieldEnd)` (:326-341).
            let withFloor =
                if minimumSize > 0 then
                    max (int64<int> minimumSize + int64<int> startOffset) unrounded
                else
                    roundUp alignment unrounded

            // A type that `SetInstanceBytesSize` (class.h:497) will bump from no bytes to one is the
            // `IsZeroSized` a derived type must discount.
            let isZeroSized = withFloor = 0L

            // An explicit-layout class has a parent of no size here, or placing its fields was refused.
            let recomputed =
                if layoutKind = TypeLayoutKind.Explicit && not level.Facts.IsValueType then
                    unrounded
                else
                    max 1L withFloor

            // "The GC requires that all valuetypes containing orefs be sized to a multiple of
            // TARGET_POINTER_SIZE" (`ValidateExplicitLayout`, methodtablebuilder.cpp:9104), which
            // recomputes the size after layout and so applies on top of the floor. Only explicit
            // layout reaches this holding references: a sequential type that does is promoted.
            let sized, alignment =
                if containsReferences then
                    roundUp NATIVE_INT_SIZE recomputed, max alignment NATIVE_INT_SIZE
                else
                    recomputed, alignment

            sized, alignment, isZeroSized

        let tooLarge =
            // `size` is one element of an inline array, whose own limit is on the whole of it.
            if governedByAuto && size > FIELD_OFFSET_LAST_REAL_OFFSET then
                Some InstancePlacementRefusal.InstanceTooLarge
            elif not governedByAuto && size > int64<uint32> System.UInt32.MaxValue then
                Some InstancePlacementRefusal.SizeOverflows
            else

            match level.InlineArrayLength with
            | Some repeat when size * int64<int> repeat > FIELD_OFFSET_LAST_REAL_OFFSET ->
                Some InstancePlacementRefusal.InstanceTooLarge
            | Some _
            | None ->

            if size <= int64<int> System.Int32.MaxValue then
                None
            elif level.Facts.IsValueType then
                Some InstancePlacementRefusal.InstanceTooLarge
            else
                Some (
                    InstancePlacementRefusal.Unmodelled
                        $"%d{size} bytes of instance fields, which CoreCLR allows a class with sequential or explicit layout, and PawPrint does not"
                )

        match tooLarge with
        | Some refusal -> Error refusal
        | None ->

        let size = int<int64> size

        // Everything above sized one element of an inline array. `alignment` is the *type's* --
        // `minAlign` on the auto route, the layout info's on the sequential one -- not the element
        // field's own demand.
        let size, alignment =
            match level.InlineArrayLength with
            | None -> size, alignment
            | Some repeat -> inlineArraySize governedByAuto (int<int64> unrounded) size alignment repeat

        let next =
            {
                InstanceSize = size
                // `IsManagedSequential` is the kind after promotion, not the declared one.
                IsManagedSequential = layoutKind = TypeLayoutKind.Sequential && not governedByAuto
                AlignmentRequirement = alignment
                IsZeroSized = isZeroSized
                ContainsReferences = containsReferences
            }

        Ok (placed, next)

    /// The size of an instance of the type whose own level is `instance`, the outermost of its base
    /// chain, and the alignment it demands of whatever contains it. `describe` names the type if this
    /// stops the run.
    let instanceSize (describe : unit -> string) (facts : DeclaredTypeFacts) (instance : ParentLayout) : SizeofResult =
        match facts.NominalAlignment with
        | None ->
            {
                Size = instance.InstanceSize
                Alignment = instance.AlignmentRequirement
            }
        | Some alignment ->
            // A stamped alignment replaces the derived one but leaves the size alone: CoreCLR applies
            // it after sizing and never revisits the size (`CheckForSystemTypes`).
            //
            // Every type CoreCLR stamps happens to be a whole number of its stamp wide, so "round the
            // size to the stamp" and "leave the size alone" agree on all of them and no test could
            // distinguish the two. Rather than leave that a silent coin-flip, require the coincidence:
            // where it holds the choice does not matter, and a stamped type that broke it would need
            // this code to make a decision it has no evidence for.
            if instance.InstanceSize % alignment <> 0 then
                failwith
                    $"InstanceFieldPlacement.instanceSize: %s{describe ()} carries a nominal alignment of %d{alignment} but its fields derive a size of %d{instance.InstanceSize}, which is not a multiple of it"

            {
                Size = instance.InstanceSize
                Alignment = alignment
            }
