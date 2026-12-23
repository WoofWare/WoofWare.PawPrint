namespace WoofWare.PawPrint

/// A struct of the guest's that a native reads and writes through a pointer to it.
type internal GuestStruct =
    {
        /// The native.
        Operation : string
        /// What the struct is to the guest's caller: `stream`, say.
        Name : string
        /// What the native declares it as.
        Declared : string
        /// What CoreLib declares it as.
        CoreLib : string
        Address : AddressedByref
        /// The zero value of the struct by which the guest declares it.
        Shape : CliValueType
    }

[<RequireQualifiedAccess>]
module internal GuestStruct =
    /// The struct that the guest's `argument` points to, which is declared as a pointer to `shape`. Refuses one that is
    /// not of `size` bytes.
    let ofArgument
        (ctx : NativeCallContext)
        (operation : string)
        (name : string)
        (declared : string)
        (coreLib : string)
        (size : int)
        (shape : ConcreteTypeHandle)
        (argument : CliType)
        (state : IlMachineState)
        : GuestStruct * IlMachineState
        =
        let zero, state = IlMachineState.cliTypeZeroOfHandle state ctx.BaseClassTypes shape

        match zero with
        | CliType.ValueType shape when CliType.sizeOf zero = size ->
            {
                Operation = operation
                Name = name
                Declared = declared
                CoreLib = coreLib
                Shape = shape
                Address =
                    NativeSystemNative.bufferPointerArgument operation name argument
                    |> NativeSystemNative.requireUnscreenedStorage operation name
                    |> ManagedPointerSource.requireAddressed
            },
            state
        | _ ->
            failwith
                $"%s{operation}: refusing a %s{name} declared as something of %d{CliType.sizeOf zero} bytes, where %s{declared} is a struct of %d{size}. A guest's own declaration must be laid out as CoreLib's %s{coreLib} is."

    /// The field of `size` bytes at `offset`. Found by where it is, because that is all the native goes by, and a
    /// guest's own declaration may call it anything.
    let private fieldAt (target : GuestStruct) (offset : int) (size : int) : CliConcreteField =
        match
            CliValueType.FieldsAt offset target.Shape
            |> List.filter (fun field -> field.Size = size)
        with
        | [ field ] -> field
        | found ->
            failwith
                $"%s{target.Operation}: refusing a %s{target.Name} declared with %d{List.length found} fields of %d{size} bytes at offset %d{offset}, where %s{target.Declared} has one. A guest's own declaration must be laid out as CoreLib's %s{target.CoreLib} is."

    // Each field is reached by its own address, as the guest's `ldflda` gives it. A pointer has no bytes here for a
    // byte offset to address, and the struct cannot be read whole if some of it has never been written.

    let load
        (ctx : NativeCallContext)
        (target : GuestStruct)
        (offset : int)
        (size : int)
        (state : IlMachineState)
        : CliType
        =
        target.Address
        |> AddressedByref.appendProjection (ByrefProjection.Field (fieldAt target offset size).Id)
        |> IlMachineState.readManagedByref ctx.BaseClassTypes state

    let store
        (ctx : NativeCallContext)
        (target : GuestStruct)
        (offset : int)
        (size : int)
        (value : EvalStackValue)
        (state : IlMachineState)
        : IlMachineState
        =
        let field = fieldAt target offset size

        IlMachineState.writeManagedByrefWithBase
            ctx.BaseClassTypes
            state
            (AddressedByref.appendProjection (ByrefProjection.Field field.Id) target.Address)
            (EvalStackValue.toCliTypeCoerced field.Contents value)
