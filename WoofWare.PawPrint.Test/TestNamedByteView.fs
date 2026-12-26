namespace WoofWare.PawPrint.Test

open System.Collections.Immutable
open System.Runtime.InteropServices
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// A native int PawPrint models as an *identity* — a type handle, a method table pointer — has no
/// address, so it has never had a byte image either. `SignatureHelper.InternalAddRuntimeType` asks
/// for one anyway: with no module to spell a type as a metadata token it writes
/// `ELEMENT_TYPE_INTERNAL` and then copies the eight bytes of `type.TypeHandle.Value` into a
/// `Reflection.Emit` signature blob a byte at a time (SignatureHelper.cs:541-559), and hands the
/// blob straight back to the runtime.
///
/// So the bytes are only ever *moved*, never inspected — which is what makes naming them, rather
/// than inventing bits for them, an exact answer rather than an approximation. This file pins the
/// route those bytes travel: out of the handle through a byte cursor, across the evaluation stack
/// (which has no byte slot, so they widen to an int32 and back), and into a `byte[]` cell.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestNamedByteView =

    let private corelib : DumpedAssembly =
        let corelibPath = HostImage.coreLibPath
        let _, loggerFactory = LoggerFactory.makeTest ()
        Assembly.readFile loggerFactory corelibPath

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib corelib

    let private loadedAssemblies : LoadedAssemblies =
        LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

    let private concreteTypes : AllConcreteTypes =
        Corelib.concretizeAll loadedAssemblies baseClassTypes AllConcreteTypes.Empty

    let private handleOf (ty : TypeInfo<_, _>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes ty

    let private int32Handle : ConcreteTypeHandle = handleOf baseClassTypes.Int32
    let private byteHandle : ConcreteTypeHandle = handleOf baseClassTypes.Byte
    let private intPtrHandle : ConcreteTypeHandle = handleOf baseClassTypes.IntPtr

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

    /// The handle whose bytes every test below follows.
    let private handleSource : NativeIntSource =
        NativeIntSource.TypeHandlePtr (RuntimeTypeHandleTarget.Closed int32Handle)

    /// A second, distinct handle, so a test can tell "byte i of *this* handle" from "byte i of
    /// some handle".
    let private otherHandleSource : NativeIntSource =
        NativeIntSource.TypeHandlePtr (RuntimeTypeHandleTarget.Closed byteHandle)

    let private byteTemplate : CliType =
        CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 0uy))

    /// The shape the guest's `IntPtr handle = type.TypeHandle.Value` local has: a single-field
    /// struct whose field is the handle.
    let private intPtrHolding (source : NativeIntSource) : CliValueType =
        [
            {
                Id = FieldId.named "_value"
                Name = "_value"
                Contents = CliType.Numeric (CliNumericType.NativeInt source)
                Offset = None
                Type = intPtrHandle
                MarshallingDescriptor = None
            }
        ]
        |> SynthesisedLayoutKind.ofFields baseClassTypes concreteTypes intPtrHandle Layout.Default CharSet.Ansi

    /// `(byte*)&handle` — a byte cursor `offset` bytes into the value at `addr`.
    let private byteCursor (addr : ManagedHeapAddress) (offset : int) : ManagedPointerSource =
        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.HeapValue addr
                Projections = [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset offset ]
            }

    [<Test>]
    let ``a byte cursor into a handle reads back that byte of that handle`` () : unit =
        let addr, st =
            IlMachineState.allocateManagedObject intPtrHandle (intPtrHolding handleSource) (state ())

        for offset in 0..7 do
            IlMachineState.readManagedByrefBytesAs
                baseClassTypes
                st
                (ManagedPointerSource.requireAddressed (byteCursor addr offset))
                byteTemplate
            |> shouldEqual (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.NativeIntByte (handleSource, offset))))

    [<Test>]
    let ``the named byte identifies which handle it came from`` () : unit =
        // The discriminating check: an implementation that named the position but lost the source
        // would decode two different types to the same one, and `SignatureHelper` puts several
        // handles in one blob whenever a method has more than one non-primitive parameter.
        let addrA, st =
            IlMachineState.allocateManagedObject intPtrHandle (intPtrHolding handleSource) (state ())

        let addrB, st =
            IlMachineState.allocateManagedObject intPtrHandle (intPtrHolding otherHandleSource) st

        let readAt (addr : ManagedHeapAddress) (offset : int) : CliType =
            IlMachineState.readManagedByrefBytesAs
                baseClassTypes
                st
                (ManagedPointerSource.requireAddressed (byteCursor addr offset))
                byteTemplate

        readAt addrA 3
        |> shouldEqual (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.NativeIntByte (handleSource, 3))))

        readAt addrB 3
        |> shouldEqual (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.NativeIntByte (otherHandleSource, 3))))

        readAt addrA 3 |> shouldNotEqual (readAt addrB 3)

    [<Test>]
    let ``reading the whole handle still yields the handle, not eight named bytes`` () : unit =
        // The control that keeps the byte route to sub-width accesses. A read whose width matches
        // the cell has always been served structurally, and must stay that way: coming back as
        // eight named bytes would lose the ability to use the value as a handle at all.
        let addr, st =
            IlMachineState.allocateManagedObject intPtrHandle (intPtrHolding handleSource) (state ())

        let wholeCell =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.HeapValue addr
                    Projections = [ ByrefProjection.Field (FieldId.named "_value") ]
                }

        IlMachineState.readManagedByref baseClassTypes st (ManagedPointerSource.requireAddressed wholeCell)
        |> shouldEqual (CliType.Numeric (CliNumericType.NativeInt handleSource))

    /// A byte of a handle and one of a reference, each as a cell holds it and as the evaluation
    /// stack does. Neither is byte 0, so that an index reset on the way shows.
    let private namedBytes : (UInt8Source * Int32Source) list =
        let target = ManagedHeapAddress.ManagedHeapAddress 11

        [
            UInt8Source.NativeIntByte (handleSource, 5), Int32Source.NativeIntByte (handleSource, 5)
            UInt8Source.ReferenceByte (target, 3), Int32Source.ReferenceByte (target, 3)
        ]

    [<Test>]
    let ``a named byte survives the evaluation stack round trip`` () : unit =
        // `ldind.u1` pushes an int32 and `stelem.i1` narrows it back, so a byte that has no number
        // has to cross a slot that only holds numbers. This is the pair that carries it.
        for inCell, onStack in namedBytes do
            let stored = CliType.Numeric (CliNumericType.UInt8 inCell)
            let pushed = EvalStackValue.ofCliType stored

            pushed |> shouldEqual (EvalStackValue.Int32 onStack)
            EvalStackValue.toCliTypeCoerced byteTemplate pushed |> shouldEqual stored

    [<Test>]
    let ``a named byte on the stack has no number for anything that wants one`` () : unit =
        for _, onStack in namedBytes do
            let pushed = EvalStackValue.Int32 onStack

            (fun () -> Int32Source.value "test" onStack |> ignore) |> shouldFail<exn>

            // Storing it anywhere wider is refused: the widening would need the seven bytes either
            // side, which belong to the same handle or reference but are not this value.
            (fun () ->
                EvalStackValue.toCliTypeCoerced (CliType.Numeric (CliNumericType.Int16 0s)) pushed
                |> ignore
            )
            |> shouldFail<exn>

            (fun () ->
                EvalStackValue.toCliTypeCoerced (CliType.Numeric (CliNumericType.Int32 0)) pushed
                |> ignore
            )
            |> shouldFail<exn>

    /// Two equal names are not compared either: the refusal is of the operand, whatever it is
    /// compared with, and says which byte it is and why it has no answer.
    [<Test>]
    let ``every comparison of a named byte says that it has no number`` () : unit =
        let comparisons : (string * (EvalStackValue -> EvalStackValue -> bool)) list =
            [
                "ceq", EvalStackValueComparisons.ceq PointerHashState.empty
                "clt", EvalStackValueComparisons.clt
                "cgt", EvalStackValueComparisons.cgt
                "clt.un", EvalStackValueComparisons.cltUn
                "cgt.un", EvalStackValueComparisons.cgtUn
            ]

        for _, onStack in namedBytes do
            let named = EvalStackValue.Int32 onStack

            let others =
                [
                    EvalStackValue.Int32 (Int32Source.Verbatim 255)
                    EvalStackValue.NativeInt (NativeIntSource.Verbatim 0L)
                    named
                ]

            for other in others do
                for left, right in [ named, other ; other, named ] do
                    for opcode, compare in comparisons do
                        let message =
                            Assert.Throws<exn>(fun () -> compare left right |> ignore<bool>).Message

                        message |> shouldContainText $"%s{opcode}: refusing to compare"
                        message |> shouldContainText (string<Int32Source> onStack)
                        message |> shouldContainText "has no number"

    [<Test>]
    let ``conversions carry a named byte exactly as far as their return type allows`` () : unit =
        // `conv.i4`/`conv.u4` return an `EvalStackValue`, and the value is already a zero-extended
        // byte in a 32-bit slot, so both are the identity on it.
        for _, onStack in namedBytes do
            let pushed = EvalStackValue.Int32 onStack

            EvalStackValue.convToUInt32 pushed PointerHashState.empty
            |> fst
            |> shouldEqual pushed

            EvalStackValue.convToInt32 pushed PointerHashState.empty
            |> fst
            |> shouldEqual pushed

        // The narrow conversions return a bare `int32`, so they can carry no provenance at all and
        // refuse. That is the shape of the conversion layer rather than anything about this case:
        // `Int32Source.NarrowedManagedPointer` is refused by the same call for the same reason,
        // which is what the second half of each iteration below pins. Widening those signatures
        // would make `conv.u1`/`conv.u2`/`conv.i2` identities on a named byte -- but never
        // `conv.i1`, whose sign extension changes the value of a byte at or above 128, and PawPrint
        // does not know which byte this is.
        let narrowedByref =
            EvalStackValue.Int32 (
                Int32Source.NarrowedManagedPointer (
                    ManagedPointerSource.Byref
                        {
                            Root = ByrefRoot.HeapValue (ManagedHeapAddress.ManagedHeapAddress 1)
                            Projections = []
                        }
                )
            )

        for convert in
            [
                EvalStackValue.convToUInt8
                EvalStackValue.convToUInt16
                EvalStackValue.convToInt8
                EvalStackValue.convToInt16
            ]
            |> List.map (fun convert -> convert (NarrowFloatConversion.ofRuntime (FrameworkUnderTest.runtime ()))) do
            for _, onStack in namedBytes do
                (fun () -> convert (EvalStackValue.Int32 onStack) PointerHashState.empty |> ignore)
                |> shouldFail<exn>

            (fun () -> convert narrowedByref PointerHashState.empty |> ignore)
            |> shouldFail<exn>

    /// `stind.i1` brings a number as an `sbyte`. Over a named byte that must not decide how the
    /// location is read afterwards: an array element takes the number in the array's own type, and a
    /// field, whose cell no longer says whether it was a `byte` or an `sbyte`, refuses it.
    [<Test>]
    let ``a number stored indirectly over a named byte keeps an element's type and is refused by a field`` () : unit =
        let minusFour = CliType.Numeric (CliNumericType.Int8 -4y)

        for named, _ in namedBytes do
            let named = CliType.Numeric (CliNumericType.UInt8 named)

            let arr, st =
                IlMachineState.allocateArray
                    (ConcreteTypeHandle.OneDimArrayZero byteHandle)
                    (fun () -> byteTemplate)
                    2
                    (state ())

            let element =
                {
                    Root = ByrefRoot.ArrayElement (arr, 1)
                    Projections = []
                }

            // The element as itself, and as a pinned `byte*` to the array's start reaches it.
            for destination in
                [
                    element
                    {
                        Root = ByrefRoot.ArrayElement (arr, 0)
                        Projections = [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset 1 ]
                    }
                ] do
                IlMachineState.setArrayValue arr named 1 st
                |> fun st -> IlMachineState.writeIndirectPrimitiveStore baseClassTypes st destination minusFour
                |> fun st -> IlMachineState.readManagedByref baseClassTypes st element
                |> shouldEqual (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 252uy)))

            let fieldId = FieldId.named "B"

            let boxed =
                [
                    {
                        Id = fieldId
                        Name = "B"
                        Contents = named
                        Offset = None
                        Type = byteHandle
                        MarshallingDescriptor = None
                    }
                ]
                |> SynthesisedLayoutKind.ofFields baseClassTypes concreteTypes intPtrHandle Layout.Default CharSet.Ansi

            let addr, st = IlMachineState.allocateManagedObject intPtrHandle boxed st

            let field =
                {
                    Root = ByrefRoot.HeapObjectField (addr, fieldId)
                    Projections = []
                }

            let ex =
                Assert.Throws<System.Exception> (fun () ->
                    IlMachineState.writeIndirectPrimitiveStore baseClassTypes st field minusFour
                    |> ignore
                )

            ex.Message |> shouldContainText "cannot keep the location's type"

            // A store that says it is of a `byte` leaves a `byte`.
            let seven = CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 7uy))

            IlMachineState.writeIndirectPrimitiveStore baseClassTypes st field seven
            |> fun st -> IlMachineState.readManagedByref baseClassTypes st field
            |> shouldEqual seven

    /// A store over the whole of a location puts the value there as it is, so a named byte over an
    /// `sbyte` would leave a `byte`, and a number held as an `sbyte` over a named byte an `sbyte`.
    /// However the byte is dressed, and however the field is named, it replaces and is replaced by
    /// only a `byte`.
    ///
    /// The one store of another type that is served is of a number over a named byte in a `byte`
    /// field, through a `Field` step: the struct says what the field declares, so the field takes
    /// the number's byte as a `byte`.
    [<Test>]
    let ``a named byte is stored whole only over a byte, and only a byte is stored whole over it`` () : unit =
        let fieldId = FieldId.named "B"

        let holding (declared : ConcreteTypeHandle) (fieldType : ConcreteTypeHandle) (contents : CliType) =
            [
                {
                    Id = fieldId
                    Name = "B"
                    Contents = contents
                    Offset = None
                    Type = fieldType
                    MarshallingDescriptor = None
                }
            ]
            |> SynthesisedLayoutKind.ofFields baseClassTypes concreteTypes declared Layout.Default CharSet.Ansi

        let sbyteHandle =
            AllConcreteTypes.getRequiredNonGenericHandle concreteTypes baseClassTypes.SByte

        for named, _ in namedBytes do
            let bare = CliType.Numeric (CliNumericType.UInt8 named)
            let wrapped = CliType.ValueType (holding intPtrHandle byteHandle bare)

            for value in [ bare ; wrapped ] do
                for projected in [ false ; true ] do
                    let storeAndRead (fieldType : ConcreteTypeHandle) (contents : CliType) (value : CliType) : CliType =
                        let addr, st =
                            IlMachineState.allocateManagedObject
                                intPtrHandle
                                (holding intPtrHandle fieldType contents)
                                (state ())

                        let field =
                            if projected then
                                {
                                    Root = ByrefRoot.HeapValue addr
                                    Projections = [ ByrefProjection.Field fieldId ]
                                }
                            else
                                {
                                    Root = ByrefRoot.HeapObjectField (addr, fieldId)
                                    Projections = []
                                }

                        IlMachineState.writeManagedByrefWithBase baseClassTypes st field value
                        |> fun st -> IlMachineState.readManagedByref baseClassTypes st field

                    let store (fieldType : ConcreteTypeHandle) (contents : CliType) (value : CliType) : unit =
                        storeAndRead fieldType contents value |> shouldEqual value

                    let signed = CliType.Numeric (CliNumericType.Int8 -1y)

                    let numberOverTheNamedByte : (unit -> unit) list =
                        match projected, value with
                        | true, CliType.Numeric _ ->
                            storeAndRead byteHandle value signed
                            |> shouldEqual (CliType.Numeric (CliNumericType.UInt8 (UInt8Source.Verbatim 255uy)))

                            []
                        | _, _ ->
                            [
                                fun () -> store byteHandle value signed
                            ]

                    for refused in
                        [
                            yield fun () -> store sbyteHandle signed value
                            yield! numberOverTheNamedByte
                            // A wrapper such as an enum is another type than what it wraps.
                            yield
                                fun () ->
                                    store
                                        intPtrHandle
                                        (CliType.ValueType (holding sbyteHandle byteHandle byteTemplate))
                                        value
                        ] do
                        let ex = Assert.Throws<System.Exception> (fun () -> refused ())
                        ex.Message |> shouldContainText "cannot keep the location's type"

                    match value with
                    | CliType.Numeric _ ->
                        store byteHandle byteTemplate value
                        store byteHandle value byteTemplate
                    | _ ->
                        let zero = CliType.ValueType (holding intPtrHandle byteHandle byteTemplate)
                        store intPtrHandle zero value
                        store intPtrHandle value zero

    [<Test>]
    let ``a named byte stored in a byte array reads back through the array byte view`` () : unit =
        // `m_signature[m_currSig++] = phandle[i]` puts the byte here, and PawPrint's QCall
        // boundary reads the blob back out through exactly this route.
        let st = state ()

        let arrayAddr, st =
            IlMachineState.allocateArray (ConcreteTypeHandle.OneDimArrayZero byteHandle) (fun () -> byteTemplate) 4 st

        let named =
            CliType.Numeric (CliNumericType.UInt8 (UInt8Source.NativeIntByte (handleSource, 6)))

        let st = IlMachineState.setArrayValue arrayAddr named 2 st

        let cursor =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (arrayAddr, 2)
                    Projections = [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset 0 ]
                }

        IlMachineState.readManagedByrefBytesAs
            baseClassTypes
            st
            (ManagedPointerSource.requireAddressed cursor)
            byteTemplate
        |> shouldEqual named

        // The cells either side are untouched ordinary zero bytes, so the array is not wholly
        // poisoned by one named cell.
        let plainCursor (index : int) : ManagedPointerSource =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (arrayAddr, index)
                    Projections = [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset 0 ]
                }

        IlMachineState.readManagedByrefBytesAs
            baseClassTypes
            st
            (ManagedPointerSource.requireAddressed (plainCursor 1))
            byteTemplate
        |> shouldEqual byteTemplate

        IlMachineState.readManagedByrefBytesAs
            baseClassTypes
            st
            (ManagedPointerSource.requireAddressed (plainCursor 3))
            byteTemplate
        |> shouldEqual byteTemplate

    [<Test>]
    let ``a whole-cell read of a handle out of an array still yields the handle`` () : unit =
        // A cell holding a bare handle, read at its own width. This has always been served by the
        // array whole-cell shortcut, whose stated reason is that the byte-scatter path cannot
        // serve such a cell without losing provenance -- which is exactly as true of a cell whose
        // bytes are only nameable, so the shortcut has to recognise that case too.
        let st = state ()

        let cell = CliType.Numeric (CliNumericType.NativeInt handleSource)

        let arrayAddr, st =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero intPtrHandle)
                (fun () -> CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
                2
                st

        let st = IlMachineState.setArrayValue arrayAddr cell 1 st

        let wholeCellCursor =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (arrayAddr, 1)
                    Projections = [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset 0 ]
                }

        IlMachineState.readManagedByrefBytesAs
            baseClassTypes
            st
            (ManagedPointerSource.requireAddressed wholeCellCursor)
            (CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
        |> shouldEqual cell

    [<Test>]
    let ``a wrapper-shaped template over an array cell holding a handle still yields the handle`` () : unit =
        // The array whole-cell shortcut's shape gate is `haveSameCliShape`, which bridges a
        // primitive-like wrapper and the thing it wraps, so an `IntPtr[]` cell holding a bare
        // handle answers an `IntPtr`-struct template. Nothing else in the read path will: the
        // `tryNameCellForByrefAccess` fallback gates on `isCellIdentityCompatible`, which refuses
        // a `Numeric` cell against a `ValueType` template, and the byte walk would hand back eight
        // named bytes with nowhere to put them. Measured against this branch's parent, where the
        // shortcut fired because the cell was refused outright.
        let st = state ()

        let arrayAddr, st =
            IlMachineState.allocateArray
                (ConcreteTypeHandle.OneDimArrayZero intPtrHandle)
                (fun () -> CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L)))
                2
                st

        let st =
            IlMachineState.setArrayValue arrayAddr (CliType.Numeric (CliNumericType.NativeInt handleSource)) 1 st

        let cursor =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (arrayAddr, 1)
                    Projections = [ ByrefProjection.ReinterpretAs byteHandle ; ByrefProjection.ByteOffset 0 ]
                }

        IlMachineState.readManagedByrefBytesAs
            baseClassTypes
            st
            (ManagedPointerSource.requireAddressed cursor)
            (CliType.ValueType (intPtrHolding (NativeIntSource.Verbatim 0L)))
        |> shouldEqual (CliType.Numeric (CliNumericType.NativeInt handleSource))
