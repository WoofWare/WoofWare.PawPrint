namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Reading a pointer-typed field of a struct through a byte view of the struct, which is what
/// `Unsafe.ReadUnaligned<IntPtr>(ref Unsafe.As<S, byte>(ref s))` does.
///
/// A pointer field has no byte image, and nor does a struct holding one, so such a view reaches the
/// field only by naming it. The only reads it can serve are the ones that cover exactly one pointer
/// field, as a native int or as an `int64`: those hand back the pointer the field holds, provenance
/// and all. `sourcesPure/PointerFieldThroughByteView.cs` checks the guest sees the right pointee from
/// every root a struct can live in. This file checks the two things a guest cannot: that the value
/// read is *the same value* a plain read of the field would push, and that the reads which would
/// need the field's bytes are still refused rather than answered with invented ones. Real .NET
/// answers those, so a differential guest could only ever be parked.
///
/// `TestPointerArrayCellByteView` is the same set of properties for a pointer that is an array
/// element rather than a field.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestPointerFieldByteView =

    // Factory intentionally undisposed: corelib.Logger outlives this scope.
    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private loaded : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    /// `System.ByReference`: a struct of CoreLib's whose only field, `Value`, is a pointer cell.
    let private byReference : TypeInfo<GenericParamFromMetadata, TypeDefn> =
        bct.ByReference
        |> Option.defaultWith (fun () -> failwith "this CoreLib has no System.ByReference")

    let private concreteTypes : AllConcreteTypes =
        // `Corelib.concretizeAll` does not register `System.ByReference`.
        let ctx : TypeConcretization.ConcretizationContext<DumpedAssembly> =
            {
                TypeConcretization.ConcretizationContext.ConcreteTypes =
                    Corelib.concretizeAll loaded bct AllConcreteTypes.Empty
                TypeConcretization.ConcretizationContext.LoadedAssemblies = loaded
                TypeConcretization.ConcretizationContext.BaseTypes = bct
            }

        let _handle, ctx =
            TypeConcretization.concretizeType
                ctx
                IAssemblyLoad.alreadyLoadedOnly
                byReference.AssemblyFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (byReference.Identity, LoadedTypeInfo.signatureTypeKind bct loaded byReference))

        ctx.ConcreteTypes

    let private preparedState : IlMachineState =
        let initialState =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        { initialState with
            TypeSystem =
                { initialState.TypeSystem with
                    ConcreteTypes = concreteTypes
                }
        }

    let private int32Handle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes bct.Int32

    let private byteHandle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes bct.Byte

    let private intPtrHandle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes bct.IntPtr

    let private int64Handle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes bct.Int64

    let private objectHandle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes bct.Object

    let private byReferenceHandle : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes byReference

    /// `System.ByReference::Value`, keyed as `ldfld` and `ldflda` key it.
    let private byReferenceValue : FieldId =
        let value =
            byReference.Fields
            |> List.filter (fun field -> field.Name = "Value" && not field.IsStatic)
            |> List.exactlyOne

        FieldId.metadata byReferenceHandle value.Handle value.Name

    let private storageDeclared : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle preparedState.TypeSystem.ConcreteTypes bct.TypedReference

    let private pointerSize : int = 8

    let private nativeIntTemplate : CliType =
        CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))

    let private pointerTemplate : CliType =
        CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null)

    /// `System.IntPtr` as `Unsafe.ReadUnaligned<IntPtr>` asks for it: the wrapper, not the bare
    /// native int it flattens to.
    let private intPtrTemplate : CliType =
        fst (IlMachineState.cliTypeZeroOfHandle preparedState bct intPtrHandle)

    let private pointerGen : Gen<CliRuntimePointer> =
        let local =
            gen {
                let! frame = Gen.choose (0, 20)
                let! slot = Gen.choose (0, 5)

                return
                    ManagedPointerSource.Byref
                        {
                            Root =
                                ByrefRoot.LocalVariable (ThreadId.ThreadId 0, FrameId.FrameId frame, uint16<int> slot)
                            Projections = []
                        }
                    |> CliRuntimePointer.Managed
            }

        Gen.oneof
            [
                ArbMap.defaults |> ArbMap.generate<int64> |> Gen.map CliRuntimePointer.Verbatim
                ArbMap.defaults
                |> ArbMap.generate<int64>
                |> Gen.map CliRuntimePointer.FieldRegistryHandle
                Gen.constant (CliRuntimePointer.Managed ManagedPointerSource.Null)
                local
                Gen.constant (CliRuntimePointer.TypeHandlePtr (RuntimeTypeHandleTarget.Closed int32Handle))
            ]

    let private leadId : FieldId = FieldId.named "Lead"
    let private refId : FieldId = FieldId.named "Ref"
    let private innerId : FieldId = FieldId.named "Inner"
    let private pointerId (i : int) : FieldId = FieldId.named $"P%d{i}"

    let private field (id : FieldId) (handle : ConcreteTypeHandle) (contents : CliType) : CliField =
        {
            Id = id
            Name = id.Name
            Contents = contents
            Offset = None
            Type = handle
            MarshallingDescriptor = None
        }

    let private synthesise (fields : CliField list) : CliValueType =
        SynthesisedLayoutKind.ofFields
            bct
            preparedState.TypeSystem.ConcreteTypes
            storageDeclared
            Layout.Default
            CharSet.Ansi
            fields

    /// `{ byte Lead; int* P0; ...; object Ref }`, or the same without `Lead` or `Ref`. `Lead` puts
    /// every pointer at a non-zero offset; `Ref` gives the storage a reason other than its pointers
    /// to have no byte image.
    let private storageOf (withLead : bool) (withReference : bool) (pointers : CliRuntimePointer list) : CliValueType =
        [
            if withLead then
                yield field leadId byteHandle (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0xA5uy)))
            for i, pointer in List.indexed pointers do
                yield field (pointerId i) (ConcreteTypeHandle.Pointer int32Handle) (CliType.RuntimePointer pointer)
            if withReference then
                yield field refId objectHandle (CliType.ObjectRef (Some (ManagedHeapAddress.ManagedHeapAddress 7)))
        ]
        |> synthesise

    type private Root =
        /// The storage is a boxed value: `ByrefRoot.HeapValue`.
        | Boxed
        /// The storage is element 1 of a two-element array: `ByrefRoot.ArrayElement`.
        | ArrayElement

    /// A byte cursor `byteOffset` bytes into the storage, rooted as `root` says: the shape
    /// `Unsafe.Add(ref Unsafe.As<S, byte>(ref s), byteOffset)` produces. A `nested` storage sits in
    /// the root as the only field of an enclosing struct, so the byref steps into it with a `Field`
    /// before the view, as it does for `ref outer.Inner`.
    let private cursorAt
        (root : Root)
        (nested : bool)
        (storage : CliValueType)
        (byteOffset : int)
        : IlMachineState * ManagedPointerSource
        =
        let storage, prefix =
            if nested then
                synthesise [ field innerId storageDeclared (CliType.ValueType storage) ],
                [ ByrefProjection.Field innerId ]
            else
                storage, []

        let byrefRoot, state =
            match root with
            | Root.Boxed ->
                let addr, state =
                    IlMachineState.allocateManagedObject storageDeclared storage preparedState

                ByrefRoot.HeapValue addr, state
            | Root.ArrayElement ->
                let arr, state =
                    IlMachineState.allocateArray
                        (ConcreteTypeHandle.OneDimArrayZero storageDeclared)
                        (fun () -> CliType.ValueType storage)
                        2
                        preparedState

                ByrefRoot.ArrayElement (arr, 1), state

        let projections =
            prefix
            @ [
                ByrefProjection.ReinterpretAs byteHandle
                ByrefProjection.ByteOffset byteOffset
            ]

        let src =
            (ManagedPointerSource.Byref
                {
                    Root = byrefRoot
                    Projections = []
                },
             projections)
            ||> List.fold (fun src proj -> ManagedPointerSource.appendProjection proj src)

        state, src

    type private Case =
        {
            Pointers : CliRuntimePointer list
            Target : int
            WithLead : bool
            WithReference : bool
            Root : Root
            Nested : bool
        }

        member this.Storage : CliValueType =
            storageOf this.WithLead this.WithReference this.Pointers

        member this.FieldIds : FieldId list =
            [
                if this.WithLead then
                    yield leadId
                for i in 0 .. this.Pointers.Length - 1 do
                    yield pointerId i
                if this.WithReference then
                    yield refId
            ]

        member this.TargetOffset : int =
            fst (CliValueType.GetFieldLayoutById (pointerId this.Target) this.Storage)

        member this.CursorAt (byteOffset : int) : IlMachineState * ManagedPointerSource =
            cursorAt this.Root this.Nested this.Storage byteOffset

    let private caseGen : Gen<Case> =
        gen {
            let! count = Gen.choose (1, 3)
            let! pointers = Gen.listOfLength count pointerGen
            let! target = Gen.choose (0, count - 1)
            let! withLead = Gen.elements [ true ; false ]
            let! withReference = Gen.elements [ true ; false ]
            let! root = Gen.elements [ Root.Boxed ; Root.ArrayElement ]
            let! nested = Gen.elements [ true ; false ]

            return
                {
                    Pointers = pointers
                    Target = target
                    WithLead = withLead
                    WithReference = withReference
                    Root = root
                    Nested = nested
                }
        }

    let private config : Config = Config.QuickThrowOnFailure.WithMaxTest 200

    let private messageOf (f : unit -> 'a) : string =
        let outcome =
            try
                f () |> ignore
                None
            with e ->
                Some e.Message

        match outcome with
        | None -> failwith "expected the access to be refused, but it succeeded"
        | Some message -> message

    /// The read agrees with a plain read of the target field, which pushes `ofCliType field` — so
    /// the pointer's provenance survives — and it comes back in the *template's* shape, so a caller
    /// asking for an `IntPtr` gets an `IntPtr` rather than the field's `RuntimePointer`. Both ways a
    /// byte view is read are held to it: with the opcode's own template (`ldind.i`,
    /// `Unsafe.ReadUnaligned<IntPtr>`) and with a template the pointer's view does not dictate
    /// (`ldobj`).
    [<TestCase true>]
    [<TestCase false>]
    let ``a field-aligned native-int read through a byte view hands over the pointer`` (wrapped : bool) : unit =
        let template = if wrapped then intPtrTemplate else nativeIntTemplate

        let property (case : Case) : unit =
            let state, cursor = case.CursorAt case.TargetOffset

            let expected =
                CliType.RuntimePointer case.Pointers.[case.Target]
                |> EvalStackValue.ofCliType
                |> EvalStackValue.toCliTypeCoerced template

            IlMachineState.readManagedByrefBytesAs bct state (ManagedPointerSource.requireAddressed cursor) template
            |> shouldEqual expected

            IlMachineState.readManagedByrefAs bct state template (ManagedPointerSource.requireAddressed cursor)
            |> shouldEqual expected

        Check.One (config, Prop.forAll (Arb.fromGen caseGen) property)

    /// The bytes of the storage, padding included.
    let private image (case : Case) : UInt8Source[] =
        let storage = case.Storage

        let bytes =
            Array.create (CliValueType.SizeOf(storage).Size) (UInt8Source.Verbatim 0uy)

        let write (id : FieldId) (contents : UInt8Source[]) : unit =
            let offset = fst (CliValueType.GetFieldLayoutById id storage)
            Array.blit contents 0 bytes offset contents.Length

        if case.WithLead then
            write leadId [| UInt8Source.Verbatim 0xA5uy |]

        for i, pointer in List.indexed case.Pointers do
            write (pointerId i) (PointerByteModel.bytesOf pointer)

        if case.WithReference then
            write refId (Array.init 8 (fun i -> UInt8Source.ReferenceByte (ManagedHeapAddress.ManagedHeapAddress 7, i)))

        bytes

    /// Which way a load went.
    [<RequireQualifiedAccess>]
    type private LoadKind =
        | Number
        | NamedByte
        | RefusedForAName
        | RefusedPastTheEnd

    /// A load that covers no field exactly at a native int's width reads the bytes it reaches: as a
    /// number if they all are numbers, as a name if it is of one byte, and otherwise not at all.
    [<Test>]
    let ``a load that is not of a whole pointer reads its bytes, or is refused`` () : unit =
        let gen =
            gen {
                let! case = caseGen

                let! template, residues =
                    Gen.elements
                        [
                            // At residue 0 these two are the whole field, which is handed over as such.
                            nativeIntTemplate, (1, pointerSize - 1)
                            CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L)), (1, pointerSize - 1)
                            CliType.Numeric (CliNumericType.Int32 0), (0, pointerSize - 1)
                            CliType.Numeric (CliNumericType.UInt16 0us), (0, pointerSize - 1)
                            CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)), (0, pointerSize - 1)
                        ]

                let! residue = Gen.choose residues
                return case, template, residue
            }

        let property (cover : LoadKind -> unit) (case : Case, template : CliType, residue : int) : unit =
            let offset = case.TargetOffset + residue
            let state, cursor = case.CursorAt offset

            let load () =
                IlMachineState.readManagedByrefBytesAs bct state (ManagedPointerSource.requireAddressed cursor) template

            let image = image case
            let size = CliType.sizeOf template

            if offset + size > image.Length then
                cover LoadKind.RefusedPastTheEnd
                messageOf load |> ignore<string>
            else

            match PointerByteModel.load template image.[offset .. offset + size - 1] with
            | Some expected ->
                match expected with
                | CliType.Numeric (CliNumericType.UInt8 (UInt8Source.NativeIntByte _)) -> cover LoadKind.NamedByte
                | _ -> cover LoadKind.Number

                load () |> shouldEqual expected
            | None ->
                cover LoadKind.RefusedForAName
                messageOf load |> shouldContainText "refusing byte view"

        let coverage =
            CoverageSample.check (config.WithMaxTest 500) (Arb.fromGen gen) property

        // Counted over a fixed sample: a run cannot miss one by chance.
        for kind in
            [
                LoadKind.Number
                LoadKind.NamedByte
                LoadKind.RefusedForAName
                LoadKind.RefusedPastTheEnd
            ] do
            if coverage.Count kind = 0 then
                failwith $"the property never reached %A{kind}"

    /// A read of a pointer field as an `int64` agrees with a plain `ldind.i` of the field followed by
    /// `conv.i8`, which widens the pointer without losing its provenance.
    [<Test>]
    let ``a field-aligned int64 read of a pointer field hands over the widened pointer`` () : unit =
        let property (case : Case) : unit =
            let state, cursor = case.CursorAt case.TargetOffset

            let expected =
                match
                    CliType.RuntimePointer case.Pointers.[case.Target]
                    |> EvalStackValue.ofCliType
                    |> EvalStackValue.toCliTypeCoerced nativeIntTemplate
                with
                | CliType.Numeric (CliNumericType.NativeInt source) ->
                    CliType.Numeric (CliNumericType.Int64 (Int64Source.widenedNativeInt source true))
                | other -> failwith $"expected a native int, got %O{other}"

            IlMachineState.readManagedByrefBytesAs
                bct
                state
                (ManagedPointerSource.requireAddressed cursor)
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L)))
            |> shouldEqual expected

        Check.One (config, Prop.forAll (Arb.fromGen caseGen) property)

    /// A `delegate*` field holds a native int naming its method rather than a `RuntimePointer`, and
    /// an `nint` field can hold one naming a handle. Such a field has named bytes but no number, so
    /// a byte view can hand it over only as a whole native int — the same value a plain read of the
    /// field pushes — and it does so whether the storage's other fields have a byte image, hold a
    /// reference, or hold a pointer. Read as an `int64` it is that native int, widened.
    ///
    /// Compared as the evaluation stack sees it: a top-level field of a box is served by a reader
    /// that hands back the field in its own shape rather than the template's, which flattens to the
    /// same stack value.
    [<TestCase true>]
    [<TestCase false>]
    let ``a native int naming a handle is handed over through a byte view whatever its siblings``
        (wrapped : bool)
        : unit
        =
        let template = if wrapped then intPtrTemplate else nativeIntTemplate

        let siblings : CliField list list =
            [
                []
                [
                    field refId objectHandle (CliType.ObjectRef (Some (ManagedHeapAddress.ManagedHeapAddress 7)))
                ]
                [
                    field
                        refId
                        (ConcreteTypeHandle.Pointer int32Handle)
                        (CliType.RuntimePointer (CliRuntimePointer.Verbatim 0x1000L))
                ]
            ]

        let gen =
            gen {
                let! case = caseGen
                let! handle = ArbMap.defaults |> ArbMap.generate<int64>

                let! source =
                    Gen.elements
                        [
                            NativeIntSource.FieldHandlePtr handle
                            NativeIntSource.MethodHandlePtr handle
                            NativeIntSource.TypeHandlePtr (RuntimeTypeHandleTarget.Closed int32Handle)
                        ]

                let! sibling = Gen.elements siblings
                return case, source, sibling
            }

        let property (case : Case, source : NativeIntSource, sibling : CliField list) : unit =
            let handleCell = CliType.Numeric (CliNumericType.NativeInt source)

            let storage =
                [
                    if case.WithLead then
                        yield
                            field leadId byteHandle (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)))
                    yield field (pointerId 0) intPtrHandle handleCell
                    yield! sibling
                ]
                |> synthesise

            let offset = fst (CliValueType.GetFieldLayoutById (pointerId 0) storage)
            let state, cursor = cursorAt case.Root case.Nested storage offset

            IlMachineState.readManagedByrefBytesAs bct state (ManagedPointerSource.requireAddressed cursor) template
            |> EvalStackValue.ofCliType
            |> shouldEqual (EvalStackValue.ofCliType handleCell)

            IlMachineState.readManagedByrefBytesAs
                bct
                state
                (ManagedPointerSource.requireAddressed cursor)
                (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L)))
            |> shouldEqual (CliType.Numeric (CliNumericType.Int64 (Int64Source.widenedNativeInt source true)))

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    /// `cursor` viewed as a struct whose only field is a pointer: what the guest's
    /// `(Lone*)cursor` is once something has dereferenced or indexed it as a `Lone`.
    let private asPointerStruct (cursor : ManagedPointerSource) : AddressedByref =
        cursor
        |> ManagedPointerSource.appendProjection (ByrefProjection.ReinterpretAs byReferenceHandle)
        |> ManagedPointerSource.requireAddressed

    /// What `ldfld` of `ByReference`'s field gives where the storage holds `pointer`. The field is a
    /// `ref byte`, so the pointer is viewed as one, whatever it was a pointer to.
    let private asRefByte (pointer : CliRuntimePointer) : CliType =
        match pointer with
        | CliRuntimePointer.Managed managed ->
            CliRuntimePointer.Managed (ManagedPointerSource.reinterpretAs byteHandle managed)
        | _ -> pointer
        |> CliType.RuntimePointer

    /// `ldfld` of a `ref byte` field through a byte view hands over the pointer the storage holds
    /// there, viewed as a `ref byte`. An indirect load of the field's address, which says nothing of
    /// what the pointer is to, hands it over as it is.
    [<Test>]
    let ``ldfld of a pointer field through a byte view hands over the pointer`` () : unit =
        let property (case : Case) : unit =
            let state, cursor = case.CursorAt case.TargetOffset
            let src = asPointerStruct cursor
            let pointer = case.Pointers.[case.Target]

            IlMachineState.readManagedByrefField bct state src byReferenceValue
            |> shouldEqual (asRefByte pointer)

            src
            |> AddressedByref.appendProjection (ByrefProjection.Field byReferenceValue)
            |> IlMachineState.readManagedByref bct state
            |> shouldEqual (CliType.RuntimePointer pointer)

        Check.One (config, Prop.forAll (Arb.fromGen caseGen) property)

    /// An `ldfld` starting partway into a stored pointer names no cell. It reads the pointer with
    /// the bits it finds there where those bytes all have numbers, and is refused where any has
    /// only a name or lies past the end of the storage.
    [<Test>]
    let ``ldfld of a pointer field misaligned with the stored pointer reads the bits there`` () : unit =
        let gen =
            gen {
                let! case = caseGen
                let! residue = Gen.choose (1, pointerSize - 1)
                return case, residue
            }

        let property (case : Case, residue : int) : unit =
            let state, cursor = case.CursorAt (case.TargetOffset + residue)

            let read () : CliType =
                IlMachineState.readManagedByrefField bct state (asPointerStruct cursor) byReferenceValue

            let image = image case
            let start = case.TargetOffset + residue

            if start + pointerSize > image.Length then
                messageOf read |> ignore<string>
            else

            match PointerByteModel.load pointerTemplate image.[start .. start + pointerSize - 1] with
            | Some expected -> read () |> shouldEqual expected
            | None -> messageOf read |> shouldContainText "refusing byte view"

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    /// Storage which holds a number where the view has a pointer holds that number's bits, and a
    /// pointer with those bits is what the view reads.
    [<Test>]
    let ``ldfld of a pointer field over a number is the pointer with its bits`` () : unit =
        let gen =
            gen {
                let! case = caseGen

                let! number = Gen.oneof [ Gen.constant 0L ; ArbMap.defaults |> ArbMap.generate<int64> ]

                let! besidePointer = Gen.elements [ true ; false ]
                return case, number, besidePointer
            }

        let property (case : Case, number : int64, besidePointer : bool) : unit =
            let numberId = FieldId.named "Number"

            let storage =
                [
                    if case.WithLead then
                        yield
                            field leadId byteHandle (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy)))
                    yield
                        field
                            numberId
                            int64Handle
                            (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim number)))
                    if besidePointer then
                        yield
                            field
                                (pointerId 0)
                                (ConcreteTypeHandle.Pointer int32Handle)
                                (CliType.RuntimePointer case.Pointers.[0])
                ]
                |> synthesise

            let offset = fst (CliValueType.GetFieldLayoutById numberId storage)
            let state, cursor = cursorAt case.Root case.Nested storage offset

            IlMachineState.readManagedByrefField bct state (asPointerStruct cursor) byReferenceValue
            |> Some
            |> shouldEqual (
                GuestBytes.GetBytes number
                |> Array.map UInt8Source.Verbatim
                |> PointerByteModel.load pointerTemplate
            )

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    [<RequireQualifiedAccess>]
    type private UnionStore =
        | Pointer of CliRuntimePointer
        /// Over all of the pointer's bytes.
        | Bits of int64
        /// Over the upper half of the pointer's bytes.
        | High of int32

    /// Explicit layout lets a number share a pointer's bytes, and then the last store to each byte
    /// says what it is. The pointer is read back when it was stored last, and otherwise the slot is
    /// the pointer with the bits the numbers left there. Where a number replaced only half of a
    /// pointer whose bytes are only named, there is no such pointer, and the one stored before is
    /// not an answer.
    [<Test>]
    let ``ldfld of a pointer field in a boxed union reads what was stored last over each byte`` () : unit =
        let bitsId = FieldId.named "Bits"
        let highId = FieldId.named "High"

        let storeGen =
            Gen.oneof
                [
                    pointerGen |> Gen.map UnionStore.Pointer
                    ArbMap.defaults |> ArbMap.generate<int64> |> Gen.map UnionStore.Bits
                    ArbMap.defaults |> ArbMap.generate<int32> |> Gen.map UnionStore.High
                ]

        let gen =
            gen {
                let! declarationOrder =
                    Gen.shuffle
                        [
                            { field
                                  (pointerId 0)
                                  (ConcreteTypeHandle.Pointer int32Handle)
                                  (CliType.RuntimePointer (CliRuntimePointer.Managed ManagedPointerSource.Null)) with
                                Offset = Some 0u
                            }
                            { field
                                  bitsId
                                  int64Handle
                                  (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))) with
                                Offset = Some 0u
                            }
                            { field highId int32Handle (CliType.Numeric (CliNumericType.Int32 0)) with
                                Offset = Some 4u
                            }
                        ]

                let! stores = Gen.nonEmptyListOf storeGen
                return List.ofArray declarationOrder, stores
            }

        let served = ref 0
        let assembled = ref 0
        let refused = ref 0

        let property (declarationOrder : CliField list, stores : UnionStore list) : unit =
            let union =
                (synthesise declarationOrder, stores)
                ||> List.fold (fun union store ->
                    match store with
                    | UnionStore.Pointer pointer ->
                        CliValueType.WithFieldSetById (pointerId 0) (CliType.RuntimePointer pointer) union
                    | UnionStore.Bits bits ->
                        CliValueType.WithFieldSetById
                            bitsId
                            (CliType.Numeric (CliNumericType.Int64 (Int64Source.Verbatim bits)))
                            union
                    | UnionStore.High high ->
                        CliValueType.WithFieldSetById highId (CliType.Numeric (CliNumericType.Int32 high)) union
                )

            let state, cursor = cursorAt Root.Boxed false union 0

            let read () : CliType =
                IlMachineState.readManagedByrefField bct state (asPointerStruct cursor) byReferenceValue

            let slot =
                (Array.create 8 (UInt8Source.Verbatim 0uy), stores)
                ||> List.fold (fun slot store ->
                    match store with
                    | UnionStore.Pointer pointer -> PointerByteModel.bytesOf pointer
                    | UnionStore.Bits bits -> GuestBytes.GetBytes bits |> Array.map UInt8Source.Verbatim
                    | UnionStore.High high ->
                        Array.append slot.[0..3] (GuestBytes.GetBytes high |> Array.map UInt8Source.Verbatim)
                )

            match List.last stores, PointerByteModel.load pointerTemplate slot with
            | UnionStore.Pointer pointer, _ ->
                served.Value <- served.Value + 1
                read () |> shouldEqual (asRefByte pointer)
            | _, Some expected ->
                assembled.Value <- assembled.Value + 1
                read () |> shouldEqual expected
            | _, None ->
                refused.Value <- refused.Value + 1
                messageOf read |> ignore<string>

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

        served.Value |> shouldBeGreaterThan 20
        assembled.Value |> shouldBeGreaterThan 20
        refused.Value |> shouldBeGreaterThan 0

    /// `&((Lone*)cursor)->P`, where `P` is the pointer that is `Lone`'s only field.
    let private pointerFieldOfView (cursor : ManagedPointerSource) : AddressedByref =
        asPointerStruct cursor
        |> AddressedByref.appendProjection (ByrefProjection.Field byReferenceValue)

    /// The storage `cursor` views, as the struct it is.
    let private readStorage (state : IlMachineState) (cursor : ManagedPointerSource) : CliType =
        let cursor = ManagedPointerSource.requireAddressed cursor

        let beforeTheView =
            cursor.Projections
            |> List.takeWhile (fun projection ->
                match projection with
                | ByrefProjection.ReinterpretAs _ -> false
                | ByrefProjection.Field _
                | ByrefProjection.ByteOffset _ -> true
            )

        { cursor with
            Projections = beforeTheView
        }
        |> IlMachineState.readManagedByref bct state

    /// `stind.i` into a pointer field through a byte view leaves the storage as `stfld` of the same
    /// value leaves it: the field holds a pointer, and nothing else has changed.
    [<TestCase true>]
    [<TestCase false>]
    let ``stind.i into a pointer field through a byte view stores the pointer`` (storesNull : bool) : unit =
        let gen =
            gen {
                let! case = caseGen
                let! stored = pointerGen
                return case, stored
            }

        let property (case : Case, stored : CliRuntimePointer) : unit =
            let payload =
                if storesNull then
                    CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
                else
                    CliType.RuntimePointer stored
                    |> EvalStackValue.ofCliType
                    |> EvalStackValue.toCliTypeCoerced nativeIntTemplate

            let fieldAfterwards =
                EvalStackValue.ofCliType payload
                |> EvalStackValue.toCliTypeCoerced (CliType.RuntimePointer case.Pointers.[case.Target])

            match fieldAfterwards with
            | CliType.RuntimePointer _ -> ()
            | other -> failwith $"expected stfld to leave a pointer in the field, got %O{other}"

            let expected =
                CliValueType.WithFieldSetById (pointerId case.Target) fieldAfterwards case.Storage

            let state, cursor = case.CursorAt case.TargetOffset

            let state =
                IlMachineState.writeIndirectPrimitiveStore bct state (pointerFieldOfView cursor) payload

            match readStorage state cursor with
            | CliType.ValueType actual ->
                for id in case.FieldIds do
                    CliValueType.DereferenceFieldById id actual
                    |> shouldEqual (CliValueType.DereferenceFieldById id expected)
            | other -> failwith $"expected the storage to be a struct still, got %O{other}"

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)

    /// An `int64` or a `double` is as wide as a pointer and is not one, so storing it over a pointer
    /// field would leave a number where the next load of the field expects a pointer.
    [<Test>]
    let ``a store of a number over a pointer field through a byte view is refused`` () : unit =
        let gen =
            gen {
                let! case = caseGen
                // An array clears a cell with no byte image when the bytes stored are all zero.
                let! bits = ArbMap.defaults |> ArbMap.generate<int64> |> Gen.filter (fun bits -> bits <> 0L)

                let! payload =
                    Gen.elements
                        [
                            CliNumericType.Int64 (Int64Source.Verbatim bits)
                            CliNumericType.Float64 (System.BitConverter.Int64BitsToDouble bits)
                        ]

                return case, CliType.Numeric payload
            }

        let property (case : Case, payload : CliType) : unit =
            let state, cursor = case.CursorAt case.TargetOffset

            messageOf (fun () ->
                IlMachineState.writeIndirectPrimitiveStore bct state (pointerFieldOfView cursor) payload
            )
            |> shouldContainText "refusing byte view"

        Check.One (config, Prop.forAll (Arb.fromGen gen) property)
