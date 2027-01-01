namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A byref names a byte address. The width and shape of an access come from the access — the value
/// being stored, or the type being loaded — and never from the storage the byref happens to be
/// rooted at.
///
/// The byte-addressable half of that rule is reachable from C# and is pinned end to end by
/// `sourcesPure/NarrowStructStoreThroughWideSlot.cs`. This file exists for the other half: storage
/// whose value has no byte image, because it holds managed pointers. No C# source can name such a
/// struct — `MethodBaseInvoker`'s `StackAllocatedByRefs` is an `[InlineArray(4)]` of `ref byte`,
/// which C# only tolerates behind `#pragma warning disable CS9184` inside CoreLib — so the shapes
/// below are built by hand.
///
/// `sourcesPure/ReflectionInvokeMethodMultipleArguments.cs` does exercise them end to end, via the
/// guest that builds that very buffer; these tests are what say *which* byte moved, and what the
/// bytes either side of it did, when that guest goes wrong.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNarrowByrefAccess =

    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib corelib

    let private loadedAssemblies : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    /// `System.ByReference` is not one of the types `Corelib.concretizeAll` registers up front — in
    /// a real run it is concretized on demand, which `ByReference.Create` always does long before
    /// anything reads the buffer back. Register it here so these tests can name the same type the
    /// guest does.
    let private concreteTypes : AllConcreteTypes =
        let baseline =
            Corelib.concretizeAll loadedAssemblies baseClassTypes AllConcreteTypes.Empty

        match baseClassTypes.ByReference with
        | None -> failwith "this corelib has no System.ByReference; these tests have no subject"
        | Some byReference ->

        let ctx : TypeConcretization.ConcretizationContext<DumpedAssembly> =
            {
                TypeConcretization.ConcretizationContext.ConcreteTypes = baseline
                TypeConcretization.ConcretizationContext.LoadedAssemblies = loadedAssemblies
                TypeConcretization.ConcretizationContext.BaseTypes = baseClassTypes
            }

        let signatureTypeKind =
            LoadedTypeInfo.signatureTypeKind baseClassTypes loadedAssemblies byReference

        let _handle, ctx =
            TypeConcretization.concretizeType
                ctx
                IAssemblyLoad.alreadyLoadedOnly
                byReference.AssemblyFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (byReference.Identity, signatureTypeKind))

        ctx.ConcreteTypes

    let private handleOf (typeInfo : TypeInfo<GenericParamFromMetadata, TypeDefn>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes typeInfo

    let private int32Handle : ConcreteTypeHandle = handleOf baseClassTypes.Int32
    let private int64Handle : ConcreteTypeHandle = handleOf baseClassTypes.Int64
    let private intPtrHandle : ConcreteTypeHandle = handleOf baseClassTypes.IntPtr

    /// The concrete type of `System.ByReference`, the single-field wrapper CoreLib stores a
    /// managed pointer in. `PrimitiveLikeStruct.kind` classifies it `FlattenToManagedPointer`
    /// (Corelib.fs:325), which is the equivalence the write path leans on to put one of these into
    /// a cell declared as a bare `ref byte`.
    let private byReferenceHandle : ConcreteTypeHandle =
        match baseClassTypes.ByReference with
        | None -> failwith "this corelib has no System.ByReference; these tests have no subject"
        | Some ty -> handleOf ty

    let private byteType : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes baseClassTypes.Byte

    let private state () : IlMachineState =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let initialState =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        { initialState with
            TypeSystem =
                { initialState.TypeSystem with
                    ConcreteTypes = concreteTypes
                }
        }

    let private field (name : string) (ty : ConcreteTypeHandle) (contents : CliType) : CliField =
        {
            Id = FieldId.named name
            Name = name
            Contents = contents
            Offset = None
            Type = ty
            MarshallingDescriptor = None
        }

    let private structOf (declared : ConcreteTypeHandle) (fields : CliField list) : CliValueType =
        fields
        |> SynthesisedLayoutKind.ofFields baseClassTypes concreteTypes declared Layout.Default CharSet.Ansi

    /// A stand-in for `MethodBaseInvoker.StackAllocatedByRefs`: `slots` managed-pointer cells laid
    /// out end to end. A managed pointer is a root plus projections in this interpreter, not a bit
    /// pattern, so this whole value has no byte image — which is exactly what makes it interesting,
    /// since the byte machinery that serves every ordinary narrow write cannot serve this one.
    let private pointerSlots (slots : ManagedPointerSource list) : CliValueType =
        slots
        |> List.mapi (fun i slot ->
            field $"_arg%d{i}" intPtrHandle (CliType.RuntimePointer (CliRuntimePointer.Managed slot))
        )
        |> structOf int32Handle

    /// A `System.ByReference` holding `target`: an 8-byte single-field wrapper whose one field is a
    /// managed pointer, so it too has no byte image.
    let private byReferenceTo (target : ManagedPointerSource) : CliType =
        [
            field "Value" intPtrHandle (CliType.RuntimePointer (CliRuntimePointer.Managed target))
        ]
        |> structOf byReferenceHandle
        |> CliType.ValueType

    let private somewhere (n : int) : ManagedPointerSource =
        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.HeapValue (ManagedHeapAddress.ManagedHeapAddress n)
                Projections = []
            }

    /// Allocate `contents` on the heap; a byref rooted there names its first byte.
    let private storageAt (contents : CliValueType) : IlMachineState * ManagedHeapAddress =
        let addr, state =
            IlMachineState.allocateManagedObject int32Handle contents (state ())

        state, addr

    let private contentsOf (state : IlMachineState) (addr : ManagedHeapAddress) : CliValueType =
        (ManagedHeap.get addr state.ManagedHeap).Contents

    let private slotPointer (value : CliValueType) (index : int) : CliRuntimePointer =
        match CliValueType.DereferenceField $"_arg%d{index}" value with
        | CliType.RuntimePointer p -> p
        | other -> failwith $"slot %d{index} held %O{other}, not a runtime pointer"

    /// Guard the premise of every test below: if this storage were ever a `byte[]`, the tests would
    /// still pass while covering the ordinary byte path instead of the cell-naming one.
    [<Test>]
    let ``the storage these tests use really is not a byte array`` () : unit =
        let storage = pointerSlots [ for i in 1..4 -> somewhere i ]

        match CliValueType.ByteAddressability storage with
        | CliByteAddressability.SymbolicallyAddressable _ -> ()
        | other -> failwith $"a value type holding managed pointers must not be byte-addressable, got %O{other}"

        match CliType.ByteAddressability (byReferenceTo (somewhere 1)) with
        | CliByteAddressability.SymbolicallyAddressable _ -> ()
        | other -> failwith $"System.ByReference must not be byte-addressable, got %O{other}"

    /// The shape `*(ByReference*)(p + 0) = ...` produces: `p + 0` is `p` (BinaryArithmetic.fs:347),
    /// so the destination byref carries no projections at all and the write must take its width
    /// from the value rather than from the slot.
    [<Test>]
    let ``a narrow write through a bare byref touches only the bytes it covers`` () : unit =
        let state, addr =
            storageAt (pointerSlots [ for _ in 1..4 -> ManagedPointerSource.Null ])

        let destination =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = []
                }

        let payload = somewhere 42

        let state =
            IlMachineState.writeManagedByrefWithBase
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed destination)
                (byReferenceTo payload)

        let after = contentsOf state addr

        // The slot is still four pointers wide and still declares the type it was allocated as.
        // Getting this wrong is not a wrong number but a wrong *shape*: the 32-byte slot would
        // become an 8-byte `ByReference` and the three cells after it would cease to exist.
        CliType.sizeOf (CliType.ValueType after) |> shouldEqual 32
        after.Declared |> shouldEqual (pointerSlots []).Declared

        slotPointer after 0 |> shouldEqual (CliRuntimePointer.Managed payload)

        for i in 1..3 do
            slotPointer after i
            |> shouldEqual (CliRuntimePointer.Managed ManagedPointerSource.Null)

    /// The shape `*(ByReference*)(p + 1) = ...` produces. Pointer arithmetic on a byref is a byte
    /// cursor, so the destination is `[ReinterpretAs System.Byte; ByteOffset 8]` — and the width of
    /// the store is emphatically not one byte.
    [<Test>]
    let ``a narrow write through a byte cursor touches only the bytes it covers`` () : unit =
        let state, addr =
            storageAt (pointerSlots [ for _ in 1..4 -> ManagedPointerSource.Null ])

        let destination =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = [ ByrefProjection.ReinterpretAs byteType ; ByrefProjection.ByteOffset 8 ]
                }

        let payload = somewhere 43

        let state =
            IlMachineState.writeManagedByrefWithBase
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed destination)
                (byReferenceTo payload)

        let after = contentsOf state addr

        CliType.sizeOf (CliType.ValueType after) |> shouldEqual 32
        slotPointer after 1 |> shouldEqual (CliRuntimePointer.Managed payload)

        for i in [ 0 ; 2 ; 3 ] do
            slotPointer after i
            |> shouldEqual (CliRuntimePointer.Managed ManagedPointerSource.Null)

    /// The destination cell is declared `ref byte`, so it holds a bare `CliType.RuntimePointer`; the
    /// value stored is a `System.ByReference`, a single-field wrapper around exactly that. The two
    /// are the same eight bytes on a real runtime, and PawPrint already says so — the eval stack
    /// flattens a `ByReference` to a managed pointer. The cell must keep its own declared shape:
    /// restamping it as a `ByReference` would change what the *next* read of that field flattens
    /// to.
    [<Test>]
    let ``storing a wrapper into a bare pointer cell keeps the cell's shape`` () : unit =
        let state, addr =
            storageAt (pointerSlots [ for _ in 1..4 -> ManagedPointerSource.Null ])

        let destination =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = []
                }

        let state =
            IlMachineState.writeManagedByrefWithBase
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed destination)
                (byReferenceTo (somewhere 44))

        match CliValueType.DereferenceField "_arg0" (contentsOf state addr) with
        | CliType.RuntimePointer _ -> ()
        | CliType.ValueType vt ->
            failwith $"the cell was restamped as %O{vt.Declared} instead of keeping its bare pointer shape"
        | other -> failwith $"the cell became %O{other}"

    /// The read direction of the same rule, and the one `NativeReflectionInvocation.readArgument`
    /// depends on: `args[i]` is a `ByReference` reached through a `System.Byte` cursor, so the
    /// pointer's own type view is a byte and the width has to come from the caller instead.
    [<Test>]
    let ``a narrow read takes its width from the template, not from the pointer`` () : unit =
        let first = somewhere 45
        let second = somewhere 46

        let state, addr =
            storageAt (pointerSlots [ first ; second ; ManagedPointerSource.Null ; ManagedPointerSource.Null ])

        let template = byReferenceTo ManagedPointerSource.Null

        let bare =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = []
                }

        let cursor =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = [ ByrefProjection.ReinterpretAs byteType ; ByrefProjection.ByteOffset 8 ]
                }

        let readPointer (src : ManagedPointerSource) : ManagedPointerSource =
            match
                IlMachineState.readManagedByrefAs
                    baseClassTypes
                    state
                    template
                    (ManagedPointerSource.requireAddressed src)
            with
            | CliType.RuntimePointer (CliRuntimePointer.Managed p) -> p
            | CliType.ValueType vt ->
                match CliValueType.DereferenceField "Value" vt with
                | CliType.RuntimePointer (CliRuntimePointer.Managed p) -> p
                | other -> failwith $"wrapper field held %O{other}"
            | other -> failwith $"read gave %O{other}"

        // A byref that already names one pointer cell, rather than the buffer containing it. There
        // is nothing to name *inside* such a cell, so the access either is the whole cell or has no
        // answer — and it has to be the former, because a `System.ByReference` is read out of
        // exactly this: a slot declared `ref byte`, holding what the wrapper wraps.
        let namedCell =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = [ ByrefProjection.Field (FieldId.named "_arg1") ]
                }

        readPointer bare |> shouldEqual first
        readPointer cursor |> shouldEqual second
        readPointer namedCell |> shouldEqual second

    /// `System.ByReference::Value`, keyed as `ldfld` keys it: on its concretized declaring type.
    let private byReferenceValue : FieldId =
        match baseClassTypes.ByReference with
        | None -> failwith "this corelib has no System.ByReference; these tests have no subject"
        | Some ty ->
            let value =
                ty.Fields
                |> List.filter (fun f -> f.Name = "Value" && not f.IsStatic)
                |> List.exactlyOne

            FieldId.metadata byReferenceHandle value.Handle value.Name

    /// `ldfld ByReference::Value` through `(IntPtr*)&byrefs + i`, which is how CoreLib's emitted
    /// `RefArgs` invoke stub reads argument `i` (`InvokerEmitUtil.CreateInvokeDelegate_RefArgs`).
    /// The pointer's referent is not a `ByReference`: it is the whole buffer for `i = 0`, whose
    /// spelling carries no projections at all, and a `System.Byte` cursor for every later `i`. The
    /// field's declaring type, not the pointer, says what the bytes there are read as, so each
    /// spelling must read slot `i`'s pointer and no other.
    [<Test>]
    let ``ldfld of ByReference.Value through a pointer into pointer slots reads that slot`` () : unit =
        let property (slotCount : int) (index : int) (byteViewAtZero : bool) : bool =
            let slotCount = 1 + abs (slotCount % 6)
            let index = abs (index % slotCount)
            let targets = [ for i in 0 .. slotCount - 1 -> somewhere (100 + i) ]
            let state, addr = storageAt (pointerSlots targets)

            let projections =
                match index, byteViewAtZero with
                | 0, false -> []
                | 0, true -> [ ByrefProjection.ReinterpretAs byteType ]
                | i, _ -> [ ByrefProjection.ReinterpretAs byteType ; ByrefProjection.ByteOffset (8 * i) ]

            let src : AddressedByref =
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = projections
                }

            match IlMachineState.readManagedByrefField baseClassTypes state src byReferenceValue with
            | CliType.RuntimePointer (CliRuntimePointer.Managed p) -> p = targets.[index]
            | other -> failwith $"ldfld ByReference::Value through %O{src} read %O{other}, not a managed pointer"

        Check.QuickThrowOnFailure property

    /// The narrow route must not swallow the whole-slot one. A same-size store through a bare byref
    /// replaces the slot outright, including its declared type — `stobj IntPtr` over a bare
    /// `NativeInt` cell relies on exactly that restamp (IlMachineManagedByref.fs:415-429).
    [<Test>]
    let ``an equal-size write through a bare byref still replaces the whole slot`` () : unit =
        let state, addr = storageAt (pointerSlots [ ManagedPointerSource.Null ])

        let destination =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = []
                }

        let replacement = byReferenceTo (somewhere 47)

        let state =
            IlMachineState.writeManagedByrefWithBase
                baseClassTypes
                state
                (ManagedPointerSource.requireAddressed destination)
                replacement

        let after = contentsOf state addr
        after.Declared |> shouldEqual byReferenceHandle

    /// A store wider than the slot it addresses is not a narrow write with a sign flipped: it runs
    /// past the end of the slot. A value holding pointers has no bytes to put there, so there is no
    /// honest thing to do with the excess. (A value with a byte image is written bytewise into
    /// whatever holds the slot; `TestStoreWidthThroughFieldByref` covers that.)
    [<Test>]
    let ``a write wider than the slot fails loudly`` () : unit =
        let state, addr = storageAt (pointerSlots [ ManagedPointerSource.Null ])

        let destination =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = []
                }

        let tooWide = CliType.ValueType (pointerSlots [ somewhere 48 ; somewhere 49 ])

        let outcome =
            try
                IlMachineState.writeManagedByrefWithBase
                    baseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed destination)
                    tooWide
                |> ignore

                Choice1Of2 ()
            with e ->
                Choice2Of2 e

        match outcome with
        | Choice1Of2 () -> failwith "expected a 16-byte store into an 8-byte slot to be refused"
        | Choice2Of2 _ -> ()

    /// The frame condition, over the byte-addressable storage where an independent oracle exists: a
    /// narrow store through a bare byref must leave the byte image equal to the original with
    /// exactly the leading bytes replaced. A byte array spliced by hand is that oracle; it knows
    /// nothing about cells, so an implementation that got the extent from the storage rather than
    /// from the value cannot agree with it.
    [<Test>]
    let ``a narrow write splices the byte image and changes nothing else`` () : unit =
        let property (wideFieldCount : int) (narrowFieldCount : int) (seed : int) : bool =
            // Strictly narrower: an equal-size store is the whole-slot write, which deliberately
            // restamps the slot's declared type and so is a different claim (pinned separately by
            // "an equal-size write through a bare byref still replaces the whole slot").
            let wideFieldCount = 2 + abs (wideFieldCount % 5)
            let narrowFieldCount = 1 + abs (narrowFieldCount % (wideFieldCount - 1))

            let wide =
                [
                    for i in 0 .. wideFieldCount - 1 ->
                        field
                            $"W%d{i}"
                            int64Handle
                            (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim (int64 (seed + i)))))
                ]
                |> structOf int32Handle

            let narrow =
                [
                    for i in 0 .. narrowFieldCount - 1 ->
                        field
                            $"N%d{i}"
                            int64Handle
                            (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim (int64 (seed * 31 + i + 1)))))
                ]
                |> structOf int64Handle

            let state, addr = storageAt wide

            let destination =
                ManagedPointerSource.Byref
                    {
                        Root = ByrefRoot.HeapValue addr
                        Projections = []
                    }

            let before = CliType.ToBytes (CliType.ValueType wide)
            let payload = CliType.ToBytes (CliType.ValueType narrow)

            let expected = Array.copy before
            System.Array.Copy (payload, 0, expected, 0, payload.Length)

            let state =
                IlMachineState.writeManagedByrefWithBase
                    baseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed destination)
                    (CliType.ValueType narrow)

            let after = contentsOf state addr

            CliType.ToBytes (CliType.ValueType after) = expected
            && after.Declared = wide.Declared

        Check.QuickThrowOnFailure property

    /// A byte-addressable cell `width` bytes wide whose bytes are the low bytes of `seed`, and the
    /// type a field holding it declares.
    let private cellOfWidth (width : int) (seed : int64) : ConcreteTypeHandle * CliType =
        match width with
        | 1 -> byteType, CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim (byte<int64> seed)))
        | 2 -> handleOf baseClassTypes.Int16, CliType.Numeric (CliNumericType.Int16 (int16<int64> seed))
        | 4 -> int32Handle, CliType.Numeric (CliNumericType.Int32 (int32<int64> seed))
        | 8 -> int64Handle, CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim seed))
        | other -> failwith $"no primitive cell is %d{other} bytes wide"

    /// A zero of each shape an `ldind` can ask for, by index.
    let private loadTemplates : CliType list =
        [
            CliType.Numeric (CliNumericType.Int8 0y)
            CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy))
            CliType.Numeric (CliNumericType.Int16 0s)
            CliType.Numeric (CliNumericType.UInt16 0us)
            CliType.Numeric (CliNumericType.Int32 0)
            CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))
            CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
            CliType.Numeric (CliNumericType.Float32 0.0f)
            CliType.Numeric (CliNumericType.Float64 0.0)
        ]

    /// Up to six fields `F0`, `F1`, ..., each one, two, four or eight bytes wide as `widthSeeds`
    /// chooses, holding bytes derived from `seed`.
    let private numericFields (widthSeeds : int list) (seed : int64) : CliField list =
        let widths =
            match widthSeeds |> List.truncate 6 with
            | [] -> [ 1 ]
            | seeds -> seeds |> List.map (fun w -> [ 1 ; 2 ; 4 ; 8 ].[abs (w % 4)])

        widths
        |> List.mapi (fun i width ->
            let ty, cell =
                cellOfWidth width (seed * 1000003L + int64<int> (i + 1) * 0x0123456789ABCDEFL)

            field $"F%d{i}" ty cell
        )

    /// `inner` as the middle field, `Inner`, of a struct with an `int` either side of it.
    let private between (seed : int64) (inner : CliValueType) : CliValueType =
        [
            field "Before" int32Handle (CliType.Numeric (CliNumericType.Int32 (int32<int64> seed)))
            field "Inner" int64Handle (CliType.ValueType inner)
            field "After" int32Handle (CliType.Numeric (CliNumericType.Int32 (int32<int64> (seed >>> 32))))
        ]
        |> structOf int64Handle

    /// The storage to put on the heap, the projections that name field `fieldId` of `inner` within
    /// it, and that field's byte offset from the start of the storage. With `nested`, the storage
    /// is `between seed inner`; otherwise it is `inner` itself.
    let private fieldWithin
        (nested : bool)
        (seed : int64)
        (inner : CliValueType)
        (fieldId : FieldId)
        : CliValueType * ByrefProjection list * int
        =
        let offsetInInner, _ = CliValueType.GetFieldLayoutById fieldId inner

        if nested then
            let outer = between seed inner
            let innerId = FieldId.named "Inner"
            let offsetOfInner, _ = CliValueType.GetFieldLayoutById innerId outer

            outer, [ ByrefProjection.Field innerId ; ByrefProjection.Field fieldId ], offsetOfInner + offsetInInner
        else
            inner, [ ByrefProjection.Field fieldId ], offsetInInner

    /// Load a `template` through a byref to the field `projections` names in `storage`, which is
    /// put on the heap: the value loaded, or the exception that refused the load.
    let private loadThroughField
        (storage : CliValueType)
        (projections : ByrefProjection list)
        (template : CliType)
        : Choice<CliType, exn>
        =
        let state, addr = storageAt storage

        let src : AddressedByref =
            {
                Root = ByrefRoot.HeapValue addr
                Projections = projections
            }

        try
            IlMachineState.readManagedByrefBytesAs baseClassTypes state src template
            |> Choice1Of2
        with e ->
            Choice2Of2 e

    /// The read half of the rule for a byref that names a *field*, over storage with a byte image,
    /// where an independent oracle exists: the storage's own bytes, sliced by hand. A load through
    /// the address of a field reads as many bytes as the load asks for, starting at the field, and
    /// so runs on into the fields after it, and out of a nested struct into the one holding it. The
    /// field's own width decides nothing, which a load wider than the field shows and a load no
    /// wider than it cannot. A load that runs past the end of the whole storage has no answer here
    /// and must be refused.
    [<Test>]
    let ``a load through a byref to a field reads the bytes at the field, however many it asks for`` () : unit =
        let property
            (widthSeeds : int list)
            (nested : bool)
            (fieldIndex : int)
            (templateIndex : int)
            (seed : int64)
            : bool
            =
            let fields = numericFields widthSeeds seed
            let inner = fields |> structOf int32Handle
            let fieldId = fields.[abs (fieldIndex % fields.Length)].Id
            let template = loadTemplates.[abs (templateIndex % loadTemplates.Length)]
            let storage, projections, offset = fieldWithin nested seed inner fieldId

            let image = CliType.ToBytes (CliType.ValueType storage)
            let count = CliType.sizeOf template

            match loadThroughField storage projections template with
            | Choice1Of2 loaded ->
                offset + count <= image.Length
                && CliType.sizeOf loaded = count
                && CliType.ToBytes loaded = image.[offset .. offset + count - 1]
            | Choice2Of2 _ -> offset + count > image.Length

        Check.QuickThrowOnFailure property

    /// What a load beside a pointer must sometimes be for the property below to have tested it.
    [<RequireQualifiedAccess>]
    type private LoadBesideAPointer =
        | Served
        | ServedBeyondItsField
        | RefusedForThePointer

    /// The same rule where one of the fields is a managed pointer. A pointer's bytes have names but
    /// no numbers, so the struct holding it is no `byte[]` as a whole; but a load that reaches none
    /// of the pointer's bytes asks for none of them, and is answered from the bytes it does reach. A
    /// load that reaches the pointer is refused, as is one that runs past the end of the storage.
    /// Every load here starts at a number, so one that reaches the pointer is of several bytes and
    /// cannot be answered with the name of one.
    ///
    /// The oracle is a twin of the storage holding an integer where the pointer is: it has a byte
    /// image, and every byte outside the pointer is the same in both.
    [<Test>]
    let ``a load beside a pointer reads the bytes it reaches, and is refused only if it reaches the pointer``
        ()
        : unit
        =
        let property
            (cover : LoadBesideAPointer -> unit)
            (widthSeeds : int list)
            (pointerIndex : int)
            (nested : bool)
            (justBeforeThePointer : bool)
            (fieldIndex : int)
            (templateIndex : int)
            (seed : int64)
            : bool
            =
            let fields = numericFields widthSeeds seed
            let pointerIndex = abs (pointerIndex % (fields.Length + 1))

            let structWith (inPointersPlace : CliType) : CliValueType =
                fields
                |> List.insertAt pointerIndex (field "P" intPtrHandle inPointersPlace)
                |> structOf int32Handle

            let inner =
                structWith (CliType.RuntimePointer (CliRuntimePointer.Managed (somewhere 7)))

            let twin =
                structWith (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))

            // Half the loads start at the field just before the pointer, where one wider than
            // the field is likeliest to reach it.
            let loadedField =
                if justBeforeThePointer && pointerIndex > 0 then
                    fields.[pointerIndex - 1]
                else
                    fields.[abs (fieldIndex % fields.Length)]

            let pointerId = FieldId.named "P"
            let template = loadTemplates.[abs (templateIndex % loadTemplates.Length)]
            let storage, projections, offset = fieldWithin nested seed inner loadedField.Id
            let twinStorage, _, twinOffset = fieldWithin nested seed twin loadedField.Id
            let _, _, pointerStart = fieldWithin nested seed inner pointerId
            let _, _, twinPointerStart = fieldWithin nested seed twin pointerId
            let pointerSize = CliType.sizeOf (CliValueType.DereferenceField "P" inner)

            if offset <> twinOffset || pointerStart <> twinPointerStart then
                failwith
                    $"the twin is laid out differently: field at %d{offset} against %d{twinOffset}, pointer at %d{pointerStart} against %d{twinPointerStart}"

            let image = CliType.ToBytes (CliType.ValueType twinStorage)
            let count = CliType.sizeOf template
            let fits = offset + count <= image.Length

            let reachesPointer =
                offset < pointerStart + pointerSize && pointerStart < offset + count

            match loadThroughField storage projections template with
            | Choice1Of2 loaded ->
                cover LoadBesideAPointer.Served

                if count > CliType.sizeOf loadedField.Contents then
                    cover LoadBesideAPointer.ServedBeyondItsField

                fits
                && not reachesPointer
                && CliType.sizeOf loaded = count
                && CliType.ToBytes loaded = image.[offset .. offset + count - 1]
            | Choice2Of2 e ->
                if fits then
                    cover LoadBesideAPointer.RefusedForThePointer

                not fits || (reachesPointer && e.Message.Contains "refusing byte view")

        let coverage =
            CoverageSample.checkProperty
                (Config.QuickThrowOnFailure.WithMaxTest 500)
                (fun cover -> Prop.ofTestable (property cover))

        let counts =
            [
                LoadBesideAPointer.Served
                LoadBesideAPointer.ServedBeyondItsField
                LoadBesideAPointer.RefusedForThePointer
            ]
            |> List.map (fun outcome -> outcome, coverage.Count outcome)

        // Counted over a fixed sample, so a run cannot fall short by chance. The sample is served
        // 420 times, 211 of them beyond the field it starts at, and refused for the pointer 67
        // times; the floor catches only a generator that has lost one of them.
        for outcome, count in counts do
            if count < 30 then
                failwith $"a load beside a pointer was %A{outcome} only %d{count} times in 500: %A{counts}"

    /// Two `int`s, so that byte 0 and byte 4 hold distinguishable values.
    let private twoWords () : CliValueType =
        [
            field "A" int32Handle (CliType.Numeric (CliNumericType.Int32 0x11111111))
            field "B" int32Handle (CliType.Numeric (CliNumericType.Int32 0x22222222))
        ]
        |> structOf int64Handle

    /// A chain of byte cursors totalling `n` bytes from the root. Built directly, because
    /// `appendProjection` coalesces adjacent `ByteOffset`s and would refuse a total this size;
    /// the shape a guest reaches by putting a `Field` between two cursors is covered end to end
    /// by `sourcesImpure/UnsafeByteOffsetInt32Overflow.cs`.
    let private cursors (offsets : int list) : ByrefProjection list =
        offsets
        |> List.collect (fun n -> [ ByrefProjection.ReinterpretAs byteType ; ByrefProjection.ByteOffset n ])

    /// The control for the test below: an ordinary multi-cursor chain, whose total is a real
    /// in-container offset, still reads the byte it names. Without this the refusal could be
    /// "any chain carrying two cursors fails", which would be a much bigger and quite wrong
    /// change.
    [<Test>]
    let ``a byte-view read through several cursors reads the byte they total to`` () : unit =
        let state, addr = storageAt (twoWords ())

        let src =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = cursors [ 6 ; -2 ]
                }

        IlMachineState.readManagedByrefBytesAs
            baseClassTypes
            state
            (ManagedPointerSource.requireAddressed src)
            (CliType.Numeric (CliNumericType.Int32 0))
        |> shouldEqual (CliType.Numeric (CliNumericType.Int32 0x22222222))

    /// Issue #993 on the read path, and the sharpest form of it: a coordinate of exactly 2^32.
    ///
    /// Narrowed into an `int` that is *zero*, so the read did not fail — it succeeded, quietly
    /// serving the first four bytes of the object to a byref pointing 4 GiB past it. That is the
    /// failure mode the walk's `int64` accumulator plus an explicit range check at this boundary
    /// exists to prevent: a coordinate that no container can hold is refused, not folded into
    /// one that plausibly can.
    [<Test>]
    let ``a byte-view read whose coordinate is 2^32 is refused, not served from byte zero`` () : unit =
        let state, addr = storageAt (twoWords ())

        let src =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = cursors [ System.Int32.MaxValue ; System.Int32.MaxValue ; 2 ]
                }

        let exn =
            Assert.Throws (fun () ->
                IlMachineState.readManagedByrefBytesAs
                    baseClassTypes
                    state
                    (ManagedPointerSource.requireAddressed src)
                    (CliType.Numeric (CliNumericType.Int32 0))
                |> ignore
            )

        exn.Message
        |> shouldContainText "outside any storage container PawPrint can allocate"
