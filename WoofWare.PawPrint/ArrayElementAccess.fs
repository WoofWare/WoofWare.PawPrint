namespace WoofWare.PawPrint

/// The memory access an element opcode makes once its operands have been checked: every form of
/// `ldelem` and `stelem`, whether the element type is the opcode's own or its token's, and the
/// address that `ldelema` and a multi-dimensional array's `Address` give.
///
/// The type of the access is the instruction's. The array says only how many elements there are,
/// so the address is `index` times the size of the *instruction's* type, and the access there is
/// the one `ldobj` or `stobj` of that type would make. IL that verifies names a type the array's
/// elements can stand in for, which makes that address the element's own.
[<RequireQualifiedAccess>]
module internal ArrayElementAccess =

    let private elementTypeOf (operation : string) (shape : ArrayShape) : ConcreteTypeHandle =
        match shape.ConcreteType with
        | ConcreteTypeHandle.OneDimArrayZero element -> element
        | other ->
            failwith
                $"%s{operation} reached an array whose concrete type is not a single-dimension zero-based array (multi-dimensional accesses go through Array::Get and Array::Set): %O{other}"

    /// `value`, or the underlying primitive when it is an enum, which is what an instruction naming
    /// an enum accesses. An enum over `bool`, `char` or a native int is a value type here, and
    /// stays one on the evaluation stack.
    let private enumAsUnderlying (value : CliType) : CliType =
        match value with
        | CliType.ValueType vt when vt.IsEnum -> (CliValueType.EnumValueField vt).Contents
        | _ -> value

    /// Whether `value` is an object reference, as opposed to a value type holding one.
    let private isReference (value : CliType) : bool =
        match value with
        | CliType.ObjectRef _ -> true
        | _ -> false

    /// `value` as a value of `target`'s type.
    ///
    /// A native int, a pointer and an int64 are one 64-bit integer to the JIT, and a pointer stays
    /// that pointer whichever of the three it is held as.
    let private ofStack (target : CliType) (value : EvalStackValue) : CliType =
        let value =
            match CliType.unwrapPrimitiveLikeDeep (enumAsUnderlying target), value with
            | CliType.Numeric (CliNumericType.Int64 _), EvalStackValue.NativeInt _
            | CliType.Numeric (CliNumericType.Int64 _), EvalStackValue.ManagedPointer _ ->
                EvalStackValue.Int64 (EvalStackValue.convToInt64 value)
            | CliType.Numeric (CliNumericType.NativeInt _), EvalStackValue.Int64 _
            | CliType.RuntimePointer _, EvalStackValue.Int64 _ ->
                EvalStackValue.NativeInt (EvalStackValue.toNativeInt value)
            | _ -> value

        EvalStackValue.toCliTypeCoerced target value

    /// Whether moving a value between a cell holding `cell` and a value of `accessed`'s type, by
    /// way of the evaluation stack, moves exactly the bits a memory access would.
    ///
    /// Beyond the cells that are already of the accessed type, that is so of two integers of the
    /// same size, where a pointer counts as one of eight bytes: a conversion of one or two bytes
    /// keeps the low bits and extends as its target says, and `ofStack` describes the others.
    /// Neither argument may be an enum: see `enumAsUnderlying`.
    let private stackMovesTheBits (cell : CliType) (accessed : CliType) : bool =
        let integerSize (value : CliType) : int voption =
            match value with
            | CliType.Bool _
            | CliType.Numeric (CliNumericType.Int8 _)
            | CliType.Numeric (CliNumericType.UInt8 _) -> ValueSome 1
            | CliType.Char _
            | CliType.Numeric (CliNumericType.Int16 _)
            | CliType.Numeric (CliNumericType.UInt16 _) -> ValueSome 2
            | CliType.Numeric (CliNumericType.Int32 _) -> ValueSome 4
            | CliType.Numeric (CliNumericType.Int64 _)
            | CliType.Numeric (CliNumericType.NativeInt _)
            | CliType.RuntimePointer _ -> ValueSome 8
            | _ -> ValueNone

        isReference cell = isReference accessed
        && IlMachineState.cellStandsInFor cell accessed
        || match
            integerSize (CliType.unwrapPrimitiveLikeDeep cell), integerSize (CliType.unwrapPrimitiveLikeDeep accessed)
           with
           | ValueSome cellSize, ValueSome accessedSize -> cellSize = accessedSize
           | _ -> false

    /// The address `index * size` bytes into the data of `arr`, for an access of `size` bytes.
    let private addressOf
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (state : IlMachineState)
        (arr : ManagedHeapAddress)
        (shape : ArrayShape)
        (index : int)
        (size : int)
        : AddressedByref
        =
        let offset = int64<int> index * int64<int> size
        let stride = int64<int> shape.ElementStride
        let dataLength = int64<int> shape.Length * stride

        if offset + int64<int> size > dataLength then
            // Real .NET compares only the index with the array's length, and reads or overwrites
            // whatever the heap holds there.
            failwith
                $"%s{operation} of %d{size} bytes at index %d{index} runs past the end of the array's data: array %O{arr} of %O{shape.ConcreteType} holds %d{dataLength} bytes"

        // A byte view even where it starts an element, since it is through one that the writer finds
        // a field to write in an element that has no bytes as a whole.
        ManagedPointerSource.Byref
            {
                Root = ByrefRoot.ArrayElement (arr, int32<int64> (offset / stride))
                Projections = []
            }
        |> ManagedPointerByteView.anchorByteStrideOverArrayData baseClassTypes state
        |> ManagedPointerByteView.addByteOffsetToByteView state (int32<int64> (offset % stride))
        |> ManagedPointerSource.requireAddressed

    /// The field that the `size` bytes at `index * size` into the data of `arr` exactly are, if
    /// they lie in one element and it is a value type with such a field.
    let private coveredField
        (state : IlMachineState)
        (arr : ManagedHeapAddress)
        (shape : ArrayShape)
        (index : int)
        (size : int)
        : CliType option
        =
        match shape.ElementZero with
        | CliType.ValueType _ ->
            let offset = int64<int> index * int64<int> size
            let within = int32<int64> (offset % int64<int> shape.ElementStride)

            if within + size > shape.ElementStride then
                None
            else

            match IlMachineState.getArrayValue arr (int32<int64> (offset / int64<int> shape.ElementStride)) state with
            | CliType.ValueType element -> CliValueType.TryCellExactlyAt within size element
            | _ -> None
        | _ -> None

    /// Load a value of `accessed`'s type from element `index`, which must be within the array's
    /// length. Refuses a load that runs past the end of the array's data.
    let load
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (accessed : CliType)
        (arr : ManagedHeapAddress)
        (index : int)
        (state : IlMachineState)
        : CliType
        =
        let shape = ManagedHeap.getArrayShape arr state.ManagedHeap
        elementTypeOf operation shape |> ignore<ConcreteTypeHandle>

        let accessed = enumAsUnderlying accessed
        let size = CliType.sizeOf accessed

        let readThroughAddress () : CliType =
            let address = addressOf baseClassTypes operation state arr shape index size

            match coveredField state arr shape index size with
            | Some field when stackMovesTheBits (enumAsUnderlying field) accessed -> enumAsUnderlying field
            | _ -> IlMachineState.readManagedByrefAs baseClassTypes state accessed address

        if size = shape.ElementStride then
            let cell = IlMachineState.getArrayValue arr index state |> enumAsUnderlying

            if stackMovesTheBits cell accessed then
                cell
            else
                readThroughAddress ()
        else
            // Element `index` need not be among the bytes this accesses, so it is not read.
            readThroughAddress ()
        |> EvalStackValue.ofCliType
        |> ofStack accessed

    /// Store `value`, as a value of `accessed`'s type, to element `index`, which must be within the
    /// array's length. Every element keeps the type the array declares. Refuses a store that runs
    /// past the end of the array's data; one of an int32 as an int64, a native int or a pointer; one
    /// of a struct as a primitive; and one of a reference where the array holds values, or of a value where it holds references.
    let store
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (accessed : CliType)
        (arr : ManagedHeapAddress)
        (index : int)
        (value : EvalStackValue)
        (state : IlMachineState)
        : IlMachineState
        =
        let shape = ManagedHeap.getArrayShape arr state.ManagedHeap
        elementTypeOf operation shape |> ignore<ConcreteTypeHandle>

        let accessed = enumAsUnderlying accessed

        let value =
            match value with
            | EvalStackValue.UserDefinedValueType vt when vt.IsEnum ->
                CliType.ValueType vt |> enumAsUnderlying |> EvalStackValue.ofCliType
            | _ -> value

        if isReference accessed <> isReference shape.ElementZero then
            // Real .NET raises ArrayTypeMismatchException for a non-null reference stored among
            // values, and overwrites a reference with whatever bits a value has.
            failwith
                $"%s{operation} stores %O{value} as %O{accessed} in array %O{arr} of %O{shape.ConcreteType}: only one of the two is an object reference"

        // Unlike `stind`, `ret` and a call argument, an element store is imported with no cast from
        // int32 to 64 bits (`ARR_ST` in jit/importer.cpp), so the upper half of what it stores is
        // whatever the register held: on arm64, -1 is stored as 0x00000000ffffffff.
        match value, CliType.unwrapPrimitiveLikeDeep accessed with
        | EvalStackValue.Int32 _, CliType.Numeric (CliNumericType.NativeInt _)
        | EvalStackValue.Int32 _, CliType.Numeric (CliNumericType.Int64 _)
        | EvalStackValue.Int32 _, CliType.RuntimePointer _ ->
            failwith
                $"%s{operation} stores the int32 %O{value} as 8 bytes in array %O{arr} of %O{shape.ConcreteType}: the JIT does not extend it, so the upper 32 bits have no defined value"
        | EvalStackValue.UserDefinedValueType _, CliType.ValueType _ -> ()
        // A primitive-like struct is flattened on the stack, so this one is a struct to the JIT too.
        | EvalStackValue.UserDefinedValueType vt, primitive ->
            failwith
                $"%s{operation} stores a struct as the primitive %O{primitive} in array %O{arr} of %O{shape.ConcreteType}, which has no defined result: %O{vt.Declared}"
        | _ -> ()

        let size = CliType.sizeOf accessed

        if
            size = shape.ElementStride
            && stackMovesTheBits (enumAsUnderlying shape.ElementZero) accessed
        then
            IlMachineState.setArrayValue arr (ofStack shape.ElementZero value) index state
        else
            let address = addressOf baseClassTypes operation state arr shape index size

            match coveredField state arr shape index size with
            | Some field when stackMovesTheBits (enumAsUnderlying field) accessed ->
                IlMachineState.writeManagedByrefWithBase baseClassTypes state address (ofStack field value)
            | _ ->
                // A pointer that is a plain number has bytes only as the native int it is.
                let accessed =
                    match accessed with
                    | CliType.RuntimePointer _ ->
                        CliType.Numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))
                    | _ -> accessed

                IlMachineState.writeManagedByrefBytesOrTypedCell baseClassTypes state address (ofStack accessed value)

    /// `addressNamed`, in the array `arr` of shape `shape`, whose elements are of type `element`.
    let private addressOfElement
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (handle : ConcreteTypeHandle)
        (isReadonly : bool)
        (arr : ManagedHeapAddress)
        (shape : ArrayShape)
        (element : ConcreteTypeHandle)
        (index : int)
        (state : IlMachineState)
        : ManagedPointerSource option * IlMachineState
        =
        let elementItself =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (arr, index)
                    Projections = []
                }

        if element = handle then
            Some elementItself, state
        elif IlMachineState.isReferenceTypeHandle baseClassTypes operation state handle then
            // `CastHelpers.LdelemaRef`, which the JIT calls for a reference type unless the
            // instruction is prefixed, compares the two types for equality, not for compatibility.
            if not isReadonly then
                None, state
            elif isReference shape.ElementZero then
                Some elementItself, state
            else
                failwith
                    $"%s{operation} names a reference type, but the array holds values: %O{handle}, for element %d{index} of array %O{arr} of %O{shape.ConcreteType}"
        else
            // The JIT makes no check for any other type. IL that verifies gets here too: an `int[]`
            // may be a `uint[]`, or an array of an enum over either, that has been cast.
            let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes handle

            let address =
                addressOf baseClassTypes operation state arr shape index (CliType.sizeOf zero)
                |> ManagedPointerSource.Byref
                |> ManagedPointerSource.reinterpretAs handle

            Some address, state

    /// The address `ldelema` gives of element `index` as the type `handle` names, or `None` where
    /// the runtime raises `ArrayTypeMismatchException` instead. `isReadonly` is whether the
    /// instruction has the `readonly.` prefix.
    ///
    /// `index` must be within the array's length, and `handle` must not be a byref or `System.Void`.
    /// Refuses a multi-dimensional array, an address from which a value of the type runs past the
    /// end of the array's data, and, under `readonly.`, the address of a value as a reference.
    let addressNamed
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (handle : ConcreteTypeHandle)
        (isReadonly : bool)
        (arr : ManagedHeapAddress)
        (index : int)
        (state : IlMachineState)
        : ManagedPointerSource option * IlMachineState
        =
        let shape = ManagedHeap.getArrayShape arr state.ManagedHeap
        let element = elementTypeOf operation shape
        addressOfElement baseClassTypes operation handle isReadonly arr shape element index state

    /// The address the `Address` method of a multi-dimensional array gives, where `index` is the
    /// element's row-major position. Otherwise as `addressNamed`, but refuses a vector instead.
    let multiDimAddressNamed
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (handle : ConcreteTypeHandle)
        (isReadonly : bool)
        (arr : ManagedHeapAddress)
        (index : int)
        (state : IlMachineState)
        : ManagedPointerSource option * IlMachineState
        =
        let shape = ManagedHeap.getArrayShape arr state.ManagedHeap

        let element =
            match shape.ConcreteType with
            | ConcreteTypeHandle.Array (element, _) -> element
            | other -> failwith $"%s{operation}: array %O{arr} is not multi-dimensional: %O{other}"

        addressOfElement baseClassTypes operation handle isReadonly arr shape element index state

    /// Load a value of the type `handle` names from element `index`, which must be within the
    /// array's length. `handle` must not be a byref or `System.Void`.
    let loadNamed
        (baseClassTypes : BaseClassTypes<DumpedAssembly>)
        (operation : string)
        (handle : ConcreteTypeHandle)
        (arr : ManagedHeapAddress)
        (index : int)
        (state : IlMachineState)
        : CliType * IlMachineState
        =
        let element =
            ManagedHeap.getArrayShape arr state.ManagedHeap |> elementTypeOf operation

        if element = handle then
            IlMachineState.getArrayValue arr index state |> enumAsUnderlying, state
        elif IlMachineState.isReferenceTypeHandle baseClassTypes operation state handle then
            load baseClassTypes operation (CliType.ObjectRef None) arr index state, state
        else
            let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes handle
            load baseClassTypes operation zero arr index state, state
