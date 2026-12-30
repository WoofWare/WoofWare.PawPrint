namespace WoofWare.PawPrint

/// The memory access an element opcode makes once its operands have been checked: every form of
/// `ldelem` and `stelem`, whether the element type is the opcode's own or its token's.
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

    /// Whether moving a value between a cell holding `cell` and a value of `accessed`'s type, by
    /// way of the evaluation stack, moves exactly the bits a memory access would.
    ///
    /// Beyond the cells that are already of the accessed type, that is so of two integers of one
    /// or two bytes, since each conversion keeps the low bits and extends as its target says; and
    /// of a pointer cell accessed as a native int, which on the stack is what a pointer is.
    let private stackMovesTheBits (cell : CliType) (accessed : CliType) : bool =
        let smallIntegerSize (value : CliType) : int voption =
            match value with
            | CliType.Bool _
            | CliType.Numeric (CliNumericType.Int8 _)
            | CliType.Numeric (CliNumericType.UInt8 _) -> ValueSome 1
            | CliType.Char _
            | CliType.Numeric (CliNumericType.Int16 _)
            | CliType.Numeric (CliNumericType.UInt16 _) -> ValueSome 2
            | _ -> ValueNone

        IlMachineState.cellStandsInFor cell accessed
        || (let cell = CliType.unwrapPrimitiveLikeDeep cell
            let accessed = CliType.unwrapPrimitiveLikeDeep accessed

            match smallIntegerSize cell, smallIntegerSize accessed with
            | ValueSome cellSize, ValueSome accessedSize -> cellSize = accessedSize
            | _ ->

            match cell, accessed with
            | CliType.RuntimePointer _, CliType.Numeric (CliNumericType.NativeInt _) -> true
            | _ -> false)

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

        let withinCell = int32<int64> (offset % stride)

        let cell =
            ManagedPointerSource.Byref
                {
                    Root = ByrefRoot.ArrayElement (arr, int32<int64> (offset / stride))
                    Projections = []
                }

        if withinCell = 0 then
            cell
        else
            cell
            |> ManagedPointerByteView.anchorByteStrideOverArrayData baseClassTypes state
            |> ManagedPointerByteView.addByteOffsetToByteView state withinCell
        |> ManagedPointerSource.requireAddressed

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

        let size = CliType.sizeOf accessed

        let readThroughAddress () : CliType =
            addressOf baseClassTypes operation state arr shape index size
            |> IlMachineState.readManagedByrefAs baseClassTypes state accessed

        if size = shape.ElementStride then
            let cell = IlMachineState.getArrayValue arr index state

            if stackMovesTheBits cell accessed then
                cell
            else
                readThroughAddress ()
        else
            // Element `index` need not be among the bytes this accesses, so it is not read.
            readThroughAddress ()
        |> EvalStackValue.ofCliType
        |> EvalStackValue.toCliTypeCoerced accessed

    /// Store `value`, as a value of `accessed`'s type, to element `index`, which must be within the
    /// array's length. Every element keeps the type the array declares. Refuses a store that runs
    /// past the end of the array's data, and one of an int32 as a native int or a pointer.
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

        // Unlike `stind`, `ret` and a call argument, an element store is imported with no cast from
        // int32 to native int (`ARR_ST` in jit/importer.cpp), so the upper half of what it stores is
        // whatever the register held: on arm64, -1 is stored as 0x00000000ffffffff.
        match value, CliType.unwrapPrimitiveLikeDeep accessed with
        | EvalStackValue.Int32 _, CliType.Numeric (CliNumericType.NativeInt _)
        | EvalStackValue.Int32 _, CliType.RuntimePointer _ ->
            failwith
                $"%s{operation} stores the int32 %O{value} as a native int in array %O{arr} of %O{shape.ConcreteType}: the JIT does not extend it, so the upper 32 bits have no defined value"
        | _ ->

        let size = CliType.sizeOf accessed

        if size = shape.ElementStride && stackMovesTheBits shape.ElementZero accessed then
            IlMachineState.setArrayValue arr (EvalStackValue.toCliTypeCoerced shape.ElementZero value) index state
        else
            match accessed with
            | CliType.ObjectRef _ ->
                failwith
                    $"%s{operation} stores an object reference, but array %O{arr} of %O{shape.ConcreteType} does not hold references"
            | _ ->

            IlMachineState.writeManagedByrefBytesOrTypedCell
                baseClassTypes
                state
                (addressOf baseClassTypes operation state arr shape index size)
                (EvalStackValue.toCliTypeCoerced accessed value)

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
            IlMachineState.getArrayValue arr index state, state
        elif IlMachineState.isReferenceTypeHandle baseClassTypes operation state handle then
            load baseClassTypes operation (CliType.ObjectRef None) arr index state, state
        else
            let zero, state = IlMachineState.cliTypeZeroOfHandle state baseClassTypes handle
            load baseClassTypes operation zero arr index state, state
