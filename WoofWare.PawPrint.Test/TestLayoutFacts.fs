namespace WoofWare.PawPrint.Test

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open FsCheck
open FsCheck.FSharp
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `LayoutFacts.ofValueType` checked against the host's CoreCLR, over generated value types.
///
/// The host exposes three of the facts more or less directly, and the rest only in combination:
/// * `IsBlittable`, for a type that is neither generic nor an enum, and holds no GC pointers (whose
///   cleanup stub would free what a dirty reference slot points at): only the struct stub of a
///   non-blittable type runs a Cleanup pass, and that zeroes the image, so
///   `Marshal.DestroyStructure` over a dirty buffer leaves it dirty exactly when the type is
///   blittable; and `Marshal.SizeOf` refuses only a type that is not blittable.
/// * `ContainsGcPointers`: `GCHandle.Alloc` pins a boxed value exactly when its `MethodTable` does
///   not `ContainsGCPointers` (`Marshal.IsPinnable`).
/// * Everything else, through `RuntimeHelpers.PrepareMethod` on an `[UnmanagedCallersOnly]` method
///   taking the type, with runtime marshalling on and off: CoreCLR raises
///   `InvalidProgramException` exactly when `PInvoke::MarshalingRequired` holds
///   (`COMDelegate::ThrowIfInvalidUnmanagedCallersOnlyUsage`). That verdict combines the facts by
///   the rule `marshalingRequired` mirrors.
///
/// The oracle is the test host's own runtime, in process, over the test host's own CoreLib
/// (`HostImage`): PawPrint reads the image the host runs. Run the test host on another runtime
/// (`DOTNET_ROLL_FORWARD=LatestMajor`, with `DOTNET_ROLL_FORWARD_TO_PRERELEASE=1` for a preview) to
/// check that runtime.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestLayoutFacts =

    let private loggerFactory = snd (LoggerFactory.makeTest ())

    let private corelib : DumpedAssembly =
        Assembly.readFile loggerFactory HostImage.coreLibPath

    let private bct : BaseClassTypes<DumpedAssembly> = BaseClassTypes.ofCorelib corelib

    let private baseState : Lazy<TypeSystemState> =
        lazy
            (let loaded =
                LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

             (TypeSystemState.Empty HostImage.nativeRuntime).WithContext
                 loaded
                 (Corelib.concretizeAll loaded bct AllConcreteTypes.Empty))

    /// CoreLib's IEEE 754 decimal floating-point types, which .NET 11 adds. CoreCLR refuses to
    /// marshal them by value, as it does `Int128`.
    let private decimalFloatingPointTypes : Type list =
        [ "Decimal32" ; "Decimal64" ; "Decimal128" ]
        |> List.choose (fun name -> typeof<obj>.Assembly.GetType ("System.Numerics." + name) |> Option.ofObj)

    /// The named value types generated as fields: every primitive arm of `IsFieldBlittable`, the
    /// CoreLib types CoreCLR treats specially, and a struct from another assembly.
    let private valueTypeLeaves : Type list =
        [
            typeof<int>
            typeof<int64>
            typeof<byte>
            typeof<int16>
            typeof<float32>
            typeof<float>
            typeof<nativeint>
            typeof<bool>
            typeof<char>
            typeof<decimal>
            typeof<DateTime>
            typeof<Int128>
            // A struct of another assembly, whose base type is named through a facade.
            typeof<ImmutableArray<int>>
        ]
        @ decimalFloatingPointTypes

    /// `delegate*<void>`, which reflection cannot construct but can read off a field C# declares.
    let private functionPointerType : Lazy<Type> =
        lazy
            (let image =
                Roslyn.compileAssembly
                    "LayoutFactsFunctionPointer"
                    Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
                    []
                    [ "public unsafe struct Holder { public delegate*<void> F; }" ]

             (System.Reflection.Assembly.Load image).GetType("Holder").GetField("F").FieldType)

    [<RequireQualifiedAccess>]
    type private Layout =
        | Sequential
        | Auto
        | Explicit

    [<RequireQualifiedAccess>]
    type private CharSetChoice =
        | Ansi
        | Unicode
        | Auto

    [<RequireQualifiedAccess>]
    type private EnumOver =
        | Int32
        | Byte
        | Char
        | Boolean

    [<RequireQualifiedAccess>]
    type private BufferElement =
        | Byte
        | Char
        | Int32

    /// One of the assembly's generic wrappers `Wrap<T> { T X; }`, which differ in layout and charset.
    [<RequireQualifiedAccess>]
    type private Wrapper =
        | SequentialAnsi
        | SequentialUnicode
        | Auto

    [<RequireQualifiedAccess>]
    type private Kind =
        /// A CoreLib type: a primitive, `decimal`, `DateTime`, `Int128`, `string`, or a decimal
        /// floating-point type.
        | Named of Type
        | Enum of EnumOver
        /// `int*`.
        | Pointer
        /// `delegate*<void>`.
        | FunctionPointer
        | Struct of Shape
        | Generic of Wrapper * Kind
        /// What C# emits for a `fixed` buffer: a sequential struct of the buffer's size, holding one
        /// element.
        | FixedBuffer of BufferElement * length : int * CharSetChoice
        /// `[InlineArray(length)]` over one field, of sequential layout as C# emits it. CoreCLR refuses
        /// explicit layout on one, and the host refuses some of auto layout as corrupt metadata.
        | InlineArray of Kind * length : int * CharSetChoice

    and private Field =
        {
            Kind : Kind
            MarshalAs : UnmanagedType option
        }

    and private Shape =
        {
            Layout : Layout
            CharSet : CharSetChoice
            Fields : Field list
        }

    /// `[MarshalAs]` values over every arm of `IsFieldBlittable` (fieldmarshaler.cpp), and some
    /// that no arm accepts.
    let private marshalAsChoices : UnmanagedType list =
        [
            UnmanagedType.I1
            UnmanagedType.U1
            UnmanagedType.I2
            UnmanagedType.U2
            UnmanagedType.I4
            UnmanagedType.U4
            UnmanagedType.I8
            UnmanagedType.U8
            UnmanagedType.R4
            UnmanagedType.R8
            UnmanagedType.SysInt
            UnmanagedType.SysUInt
            UnmanagedType.Bool
            UnmanagedType.Struct
            UnmanagedType.Error
            UnmanagedType.FunctionPtr
            UnmanagedType.LPStr
        ]

    /// For a field of `kind`, the `[MarshalAs]` values `IsFieldBlittable` accepts for its element
    /// type, and one it does not: each arm's own list, which a uniform choice from
    /// `marshalAsChoices` meets too rarely to test.
    let private marshalAsNear (kind : Kind) : UnmanagedType list =
        match kind with
        | Kind.Named t when t = typeof<int> ->
            [ UnmanagedType.I4 ; UnmanagedType.U4 ; UnmanagedType.Error ; UnmanagedType.I8 ]
        | Kind.Enum EnumOver.Int32 -> [ UnmanagedType.I4 ; UnmanagedType.U4 ; UnmanagedType.Error ; UnmanagedType.I2 ]
        | Kind.Named t when t = typeof<int64> -> [ UnmanagedType.I8 ; UnmanagedType.U8 ; UnmanagedType.I4 ]
        | Kind.Named t when t = typeof<byte> -> [ UnmanagedType.I1 ; UnmanagedType.U1 ; UnmanagedType.I2 ]
        | Kind.Enum EnumOver.Byte -> [ UnmanagedType.I1 ; UnmanagedType.U1 ; UnmanagedType.Bool ]
        | Kind.Named t when t = typeof<int16> -> [ UnmanagedType.I2 ; UnmanagedType.U2 ; UnmanagedType.I4 ]
        | Kind.Named t when t = typeof<float32> -> [ UnmanagedType.R4 ; UnmanagedType.R8 ]
        | Kind.Named t when t = typeof<float> -> [ UnmanagedType.R8 ; UnmanagedType.R4 ]
        | Kind.Named t when t = typeof<nativeint> -> [ UnmanagedType.SysInt ; UnmanagedType.SysUInt ; UnmanagedType.I8 ]
        | Kind.Named t when t = typeof<char> -> [ UnmanagedType.I2 ; UnmanagedType.U2 ; UnmanagedType.U1 ]
        | Kind.Enum EnumOver.Char -> [ UnmanagedType.I2 ; UnmanagedType.U2 ; UnmanagedType.I1 ]
        | Kind.Named t when t = typeof<bool> -> [ UnmanagedType.Bool ; UnmanagedType.U1 ; UnmanagedType.I1 ]
        | Kind.Enum EnumOver.Boolean -> [ UnmanagedType.U1 ; UnmanagedType.I1 ]
        | Kind.Pointer -> [ UnmanagedType.SysInt ; UnmanagedType.I8 ]
        | Kind.FunctionPointer -> [ UnmanagedType.FunctionPtr ; UnmanagedType.SysInt ]
        | Kind.Named t when t = typeof<string> -> [ UnmanagedType.LPStr ; UnmanagedType.Struct ]
        | Kind.Named _
        | Kind.Struct _
        | Kind.Generic _
        | Kind.FixedBuffer _
        | Kind.InlineArray _ -> [ UnmanagedType.Struct ; UnmanagedType.I4 ]

    /// Per-case weights, themselves generated, so that runs cover sparse and dense regimes.
    type private Bias =
        {
            MarshalAsWeight : int
            NestingWeight : int
            /// The most fields a generated struct has. With few, a struct's verdicts turn on each one.
            MaxFields : int
        }

    let private genCharSet : Gen<CharSetChoice> =
        Gen.elements [ CharSetChoice.Ansi ; CharSetChoice.Unicode ; CharSetChoice.Auto ]

    let rec private genKind (bias : Bias) (depth : int) (allowPointer : bool) (allowReference : bool) : Gen<Kind> =
        let leaves =
            [
                yield! valueTypeLeaves |> List.map Kind.Named
                yield Kind.Enum EnumOver.Int32
                yield Kind.Enum EnumOver.Byte
                yield Kind.Enum EnumOver.Char
                yield Kind.Enum EnumOver.Boolean
                if allowPointer then
                    yield Kind.Pointer
                    yield Kind.FunctionPointer
                if allowReference then
                    yield Kind.Named typeof<string>
            ]

        let fixedBuffer =
            gen {
                let! element = Gen.elements [ BufferElement.Byte ; BufferElement.Char ; BufferElement.Int32 ]
                let! length = Gen.choose (1, 4)
                let! charSet = genCharSet
                return Kind.FixedBuffer (element, length, charSet)
            }

        if depth <= 0 then
            Gen.frequency [ 6, Gen.elements leaves ; 1, fixedBuffer ]
        else
            Gen.frequency
                [
                    6, Gen.elements leaves
                    1, fixedBuffer
                    bias.NestingWeight, genShape bias (depth - 1) |> Gen.map Kind.Struct
                    bias.NestingWeight,
                    gen {
                        let! wrapper =
                            Gen.elements [ Wrapper.SequentialAnsi ; Wrapper.SequentialUnicode ; Wrapper.Auto ]
                        // A pointer cannot be a generic argument.
                        let! argument = genKind bias (depth - 1) false true
                        return Kind.Generic (wrapper, argument)
                    }
                    bias.NestingWeight,
                    gen {
                        let! element = genKind bias (depth - 1) true true
                        let! length = Gen.choose (1, 3)
                        let! charSet = genCharSet
                        return Kind.InlineArray (element, length, charSet)
                    }
                ]

    and private genShape (bias : Bias) (depth : int) : Gen<Shape> =
        gen {
            let! layout =
                Gen.frequency
                    [
                        3, Gen.constant Layout.Sequential
                        1, Gen.constant Layout.Auto
                        1, Gen.constant Layout.Explicit
                    ]

            let! charSet = genCharSet
            let! count = Gen.choose (0, bias.MaxFields)

            let genField =
                gen {
                    let! kind = genKind bias depth true true

                    let! marshalAs =
                        Gen.frequency
                            [
                                4, Gen.constant None
                                bias.MarshalAsWeight, Gen.elements marshalAsChoices |> Gen.map Some
                                2 * bias.MarshalAsWeight, Gen.elements (marshalAsNear kind) |> Gen.map Some
                            ]

                    return
                        {
                            Kind = kind
                            MarshalAs = marshalAs
                        }
                }

            let! fields = Gen.listOfLength count genField

            return
                {
                    Layout = layout
                    CharSet = charSet
                    Fields = fields
                }
        }

    /// The type an `[UnmanagedCallersOnly]` method takes: a value type, mostly a generated struct.
    let private genTop : Gen<Kind> =
        gen {
            let! marshalAsWeight = Gen.choose (0, 4)
            let! nestingWeight = Gen.choose (1, 4)
            let! maxFields = Gen.choose (1, 4)

            let bias =
                {
                    MarshalAsWeight = marshalAsWeight
                    NestingWeight = nestingWeight
                    MaxFields = maxFields
                }

            return!
                Gen.frequency
                    [
                        4, genShape bias 2 |> Gen.map Kind.Struct
                        1, genKind bias 2 false false
                        // An enum parameter, which `IsEnum` exempts; a field of enum type is judged as its primitive.
                        1,
                        Gen.elements [ EnumOver.Int32 ; EnumOver.Byte ; EnumOver.Char ; EnumOver.Boolean ]
                        |> Gen.map Kind.Enum
                    ]
        }

    /// An upper bound on the size of a value of `kind`, rounded up to 16, so that consecutive
    /// explicit offsets that far apart never overlap and keep every reference aligned.
    let rec private sizeBound (kind : Kind) : int =
        let round16 (n : int) = max 16 ((n + 15) / 16 * 16)

        match kind with
        | Kind.Named _
        | Kind.Enum _
        | Kind.Pointer
        | Kind.FunctionPointer -> 16
        | Kind.Struct shape -> shape.Fields |> List.sumBy (fun field -> sizeBound field.Kind) |> round16
        | Kind.Generic (_, argument) -> sizeBound argument
        | Kind.FixedBuffer (_, length, _) -> round16 (4 * length)
        | Kind.InlineArray (element, length, _) -> length * sizeBound element

    let private charSetAttributes (charSet : CharSetChoice) : TypeAttributes =
        match charSet with
        | CharSetChoice.Ansi -> TypeAttributes.AnsiClass
        | CharSetChoice.Unicode -> TypeAttributes.UnicodeClass
        | CharSetChoice.Auto -> TypeAttributes.AutoClass

    let private structAttributes (layout : Layout) (charSet : CharSetChoice) : TypeAttributes =
        let layout =
            match layout with
            | Layout.Sequential -> TypeAttributes.SequentialLayout
            | Layout.Auto -> TypeAttributes.AutoLayout
            | Layout.Explicit -> TypeAttributes.ExplicitLayout

        TypeAttributes.Public
        ||| TypeAttributes.Sealed
        ||| layout
        ||| charSetAttributes charSet

    let private attribute (ty : Type) (argumentTypes : Type[]) (arguments : obj[]) : CustomAttributeBuilder =
        match ty.GetConstructor argumentTypes with
        | null -> failwith $"%s{ty.FullName} has no constructor over %A{argumentTypes}"
        | ctor -> CustomAttributeBuilder (ctor, arguments)

    /// An assembly holding the types `top` names, and `Ucos`, whose `[UnmanagedCallersOnly]`
    /// methods `Direct` and `Wrapped` take `top` and `Wrap<top>` (the sequential, ANSI wrapper).
    let private emit (name : string) (disableRuntimeMarshalling : bool) (top : Kind) : byte[] =
        let builder = PersistedAssemblyBuilder (AssemblyName name, typeof<obj>.Assembly)

        if disableRuntimeMarshalling then
            builder.SetCustomAttribute (attribute typeof<DisableRuntimeMarshallingAttribute> [||] [||])

        let md = builder.DefineDynamicModule name
        let mutable counter = 0

        let fresh (prefix : string) : string =
            counter <- counter + 1
            $"%s{prefix}%d{counter}"

        let enums = Dictionary<EnumOver, Type> ()

        let enumType (over : EnumOver) : Type =
            match enums.TryGetValue over with
            | true, t -> t
            | false, _ ->
                let underlying =
                    match over with
                    | EnumOver.Int32 -> typeof<int>
                    | EnumOver.Byte -> typeof<byte>
                    | EnumOver.Char -> typeof<char>
                    | EnumOver.Boolean -> typeof<bool>

                let e = md.DefineEnum (fresh "E", TypeAttributes.Public, underlying)
                e.DefineLiteral ("One", Convert.ChangeType (1, underlying)) |> ignore
                let t = e.CreateType ()
                enums.[over] <- t
                t

        let wrappers = Dictionary<Wrapper, Type> ()

        let wrapperType (wrapper : Wrapper) : Type =
            match wrappers.TryGetValue wrapper with
            | true, t -> t
            | false, _ ->
                let layout, charSet =
                    match wrapper with
                    | Wrapper.SequentialAnsi -> Layout.Sequential, CharSetChoice.Ansi
                    | Wrapper.SequentialUnicode -> Layout.Sequential, CharSetChoice.Unicode
                    | Wrapper.Auto -> Layout.Auto, CharSetChoice.Ansi

                let tb =
                    md.DefineType (fresh "Wrap", structAttributes layout charSet, typeof<ValueType>)

                let parameters = tb.DefineGenericParameters [| "T" |]
                tb.DefineField ("X", parameters.[0], FieldAttributes.Public) |> ignore
                let t = tb.CreateType ()
                wrappers.[wrapper] <- t
                t

        let rec typeOf (kind : Kind) : Type =
            match kind with
            | Kind.Named t -> t
            | Kind.Enum over -> enumType over
            | Kind.Pointer -> typeof<int>.MakePointerType ()
            | Kind.FunctionPointer -> functionPointerType.Force ()
            | Kind.Struct shape ->
                let fieldTypes = shape.Fields |> List.map (fun field -> typeOf field.Kind)

                let tb =
                    md.DefineType (fresh "S", structAttributes shape.Layout shape.CharSet, typeof<ValueType>)

                let mutable offset = 0

                List.zip shape.Fields fieldTypes
                |> List.iteri (fun i (field, fieldType) ->
                    let fb = tb.DefineField ($"F%d{i}", fieldType, FieldAttributes.Public)

                    match field.MarshalAs with
                    | None -> ()
                    | Some u ->
                        fb.SetCustomAttribute (
                            attribute typeof<MarshalAsAttribute> [| typeof<UnmanagedType> |] [| box u |]
                        )

                    if shape.Layout = Layout.Explicit then
                        fb.SetOffset offset
                        offset <- offset + sizeBound field.Kind
                )

                tb.CreateType ()
            | Kind.Generic (wrapper, argument) -> (wrapperType wrapper).MakeGenericType (typeOf argument)
            | Kind.FixedBuffer (element, length, charSet) ->
                let elementType, elementSize =
                    match element with
                    | BufferElement.Byte -> typeof<byte>, 1
                    | BufferElement.Char -> typeof<char>, 2
                    | BufferElement.Int32 -> typeof<int>, 4

                let tb =
                    md.DefineType (
                        fresh "Buffer",
                        structAttributes Layout.Sequential charSet,
                        typeof<ValueType>,
                        PackingSize.Unspecified,
                        elementSize * length
                    )

                tb.DefineField ("FixedElementField", elementType, FieldAttributes.Public)
                |> ignore

                tb.CreateType ()
            | Kind.InlineArray (element, length, charSet) ->
                let elementType = typeOf element

                let tb =
                    md.DefineType (fresh "Inline", structAttributes Layout.Sequential charSet, typeof<ValueType>)

                tb.SetCustomAttribute (attribute typeof<InlineArrayAttribute> [| typeof<int> |] [| box length |])
                tb.DefineField ("Element", elementType, FieldAttributes.Public) |> ignore
                tb.CreateType ()

        let topType = typeOf top
        let wrappedType = (wrapperType Wrapper.SequentialAnsi).MakeGenericType topType

        let ucos =
            md.DefineType ("Ucos", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

        for methodName, parameter in [ "Direct", topType ; "Wrapped", wrappedType ] do
            let mb =
                ucos.DefineMethod (
                    methodName,
                    MethodAttributes.Public ||| MethodAttributes.Static,
                    typeof<Void>,
                    [| parameter |]
                )

            mb.SetCustomAttribute (attribute typeof<UnmanagedCallersOnlyAttribute> [||] [||])
            mb.GetILGenerator().Emit OpCodes.Ret

        ucos.CreateType () |> ignore

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    /// What the host's CoreCLR says about one generated case.
    type private HostAnswer =
        {
            /// Whether `PrepareMethod` refuses `Direct`, then `Wrapped`, with runtime marshalling on.
            RequiredOn : bool * bool
            /// The same, with runtime marshalling off.
            RequiredOff : bool * bool
            /// Whether `top` is blittable, where the host can say: not for a generic type, an enum, or a
            /// type holding GC pointers, whose cleanup stub would free what a dirty buffer points at.
            Blittable : bool option
            /// Whether a boxed `top` can be pinned.
            Pinnable : bool
        }

    /// Whether compiling `method` raises `InvalidProgramException`. Any other failure fails the test:
    /// it means the generated assembly is not one CoreCLR loads.
    let private refused (method : System.Reflection.MethodInfo) : bool =
        try
            RuntimeHelpers.PrepareMethod method.MethodHandle
            false
        with :? InvalidProgramException ->
            true

    let private hostBlittable (pinnable : bool) (t : Type) : bool option =
        if t.IsGenericType || t.IsEnum || not pinnable then
            None
        else

        match
            (try
                Some (Marshal.SizeOf t)
             with :? ArgumentException ->
                 None)
        with
        | None -> Some false
        | Some size ->
            let dirty = 0xABuy
            let buffer = Marshal.AllocHGlobal size

            try
                for i in 0 .. size - 1 do
                    Marshal.WriteByte (buffer, i, dirty)

                // A blittable type has no struct stub, so this does nothing to its image; a
                // non-blittable type's stub may raise instead of cleaning, which says the same.
                try
                    Marshal.DestroyStructure (buffer, t)
                    Some ([ 0 .. size - 1 ] |> List.forall (fun i -> Marshal.ReadByte (buffer, i) = dirty))
                with _ ->
                    Some false
            finally
                Marshal.FreeHGlobal buffer

    let private hostPinnable (t : Type) : bool =
        let boxed = RuntimeHelpers.GetUninitializedObject t

        try
            let handle = GCHandle.Alloc (boxed, GCHandleType.Pinned)
            handle.Free ()
            true
        with :? ArgumentException ->
            false

    let private hostAnswer (on : byte[]) (off : byte[]) : HostAnswer =
        let context =
            Runtime.Loader.AssemblyLoadContext ("LayoutFacts", isCollectible = true)

        try
            let ucosOf (image : byte[]) : Type =
                (context.LoadFromStream (new MemoryStream (image))).GetType "Ucos"
                |> Option.ofObj
                |> Option.defaultWith (fun () -> failwith "the generated assembly has no Ucos")

            let verdicts (ucos : Type) : bool * bool =
                refused (ucos.GetMethod "Direct"), refused (ucos.GetMethod "Wrapped")

            let ucosOn = ucosOf on
            let ucosOff = ucosOf off
            let top = (ucosOn.GetMethod "Direct").GetParameters().[0].ParameterType
            let pinnable = hostPinnable top

            {
                RequiredOn = verdicts ucosOn
                RequiredOff = verdicts ucosOff
                Blittable = hostBlittable pinnable top
                Pinnable = pinnable
            }
        finally
            context.Unload ()

    /// PawPrint's facts for the types `Direct` and `Wrapped` take, in the assembly `image`.
    let private pawPrintFacts (name : string) (image : byte[]) : ValueTypeLayoutFacts * ValueTypeLayoutFacts =
        let dumped =
            Assembly.read loggerFactory (Some $"%s{name}.dll") (new MemoryStream (image))

        let state = baseState.Force().WithLoadedAssembly dumped

        let parameterOf (methodName : string) : TypeDefn =
            dumped.Methods.Values
            |> Seq.filter (fun m -> m.Name = methodName)
            |> Seq.exactlyOne
            |> fun m -> List.exactlyOne m.Signature.ParameterTypes

        let factsOf (state : TypeSystemState) (methodName : string) : TypeSystemState * ValueTypeLayoutFacts =
            let state, handle =
                TypeSystemState.concretizeType
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    state
                    dumped.DefinitionFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (parameterOf methodName)
                |> BindingResult.bound

            let state, facts =
                LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle
                |> BindingResult.bound

            match facts with
            | Some facts -> state, facts
            | None -> failwith $"LayoutFacts says the parameter of %s{methodName} is not a value type"

        let state, direct = factsOf state "Direct"
        let _, wrapped = factsOf state "Wrapped"
        direct, wrapped

    /// `PInvoke::MarshalingRequired` (dllimport.cpp:3322 on .NET 10, 3450 on .NET 11) for one
    /// parameter of value type, from the facts it reads.
    ///
    /// `IsValidForGenericMarshalling` (mlinfo.cpp:582) also refuses an instantiation of `Nullable`,
    /// `Span`, `ReadOnlySpan` or a vector type; no generated case is one, so `instantiation` says
    /// only whether the type is generic. On .NET 10 CoreCLR does not read the decimal
    /// floating-point fact, which is false there because CoreLib has no such type.
    let private marshalingRequired (runtimeMarshalling : bool) (instantiation : bool) (facts : ValueTypeLayoutFacts) =
        let validForGenericMarshalling =
            not instantiation || not runtimeMarshalling || facts.IsBlittable

        not validForGenericMarshalling
        || facts.IsInt128OrHasInt128Fields
        || facts.IsDecimalFloatingPointOrHasDecimalFloatingPointFields
        || (if runtimeMarshalling then
                not facts.IsBlittable && not facts.IsEnum
            else
                not facts.IsEnum
                && (facts.ContainsGcPointers || facts.IsAutoLayoutOrHasAutoLayoutField))

    /// Emit `top` into assemblies named after `name`, and fail unless the host's answers are those
    /// PawPrint's facts predict; return the host's answers and the facts of `top`.
    let private check (name : string) (top : Kind) : HostAnswer * ValueTypeLayoutFacts =
        let on = emit (name + "On") false top
        let off = emit (name + "Off") true top
        let host = hostAnswer on off
        let direct, wrapped = pawPrintFacts (name + "On") on
        let directOff, wrappedOff = pawPrintFacts (name + "Off") off

        let topIsGeneric =
            match top with
            | Kind.Generic _ -> true
            | _ -> false

        let expected =
            {
                RequiredOn = marshalingRequired true topIsGeneric direct, marshalingRequired true true wrapped
                RequiredOff = marshalingRequired false topIsGeneric directOff, marshalingRequired false true wrappedOff
                Blittable = host.Blittable |> Option.map (fun _ -> direct.IsBlittable)
                Pinnable = not direct.ContainsGcPointers
            }

        if (direct, wrapped) <> (directOff, wrappedOff) then
            failwith
                $"the facts depend on DisableRuntimeMarshalling: %A{(direct, wrapped)} against %A{(directOff, wrappedOff)}"

        if host <> expected then
            failwith
                $"%A{top}\n  host:     %A{host}\n  PawPrint: %A{expected}\n  facts of Direct: %A{direct}\n  facts of Wrapped: %A{wrapped}"

        host, direct

    [<Test>]
    let ``Layout facts agree with the host's CoreCLR over generated value types`` () : unit =
        // Numbers each case's assemblies, so that every case's names are distinct.
        let mutable cases = 0

        let property (cover : string -> unit) (top : Kind) : unit =
            cases <- cases + 1
            let host, direct = check $"LayoutFacts%d{cases}" top

            cover $"requiredOn=%b{fst host.RequiredOn}"
            cover $"requiredOff=%b{fst host.RequiredOff}"
            cover $"wrappedOn=%b{snd host.RequiredOn}"
            cover $"blittable=%A{host.Blittable}"
            cover $"pinnable=%b{host.Pinnable}"
            cover $"hasLayout=%b{direct.HasLayout}"
            cover $"autoLayoutOrHasAutoLayoutField=%b{direct.IsAutoLayoutOrHasAutoLayoutField}"
            cover $"int128=%b{direct.IsInt128OrHasInt128Fields}"
            cover $"decimalFloatingPoint=%b{direct.IsDecimalFloatingPointOrHasDecimalFloatingPointFields}"
            cover $"enum=%b{direct.IsEnum}"

            if fst host.RequiredOn <> fst host.RequiredOff then
                cover "onDiffersFromOff"

            // A runtime with no decimal floating-point types has no value type holding one.
            if decimalFloatingPointTypes.IsEmpty then
                direct.IsDecimalFloatingPointOrHasDecimalFloatingPointFields
                |> shouldEqual false

        let coverage =
            CoverageSample.check (Config.QuickThrowOnFailure.WithMaxTest 1000) (Arb.fromGen genTop) property

        // Each answer the host gives, and each fact, was exercised both ways.
        for key in
            [
                "requiredOn=true"
                "requiredOn=false"
                "requiredOff=true"
                "requiredOff=false"
                "wrappedOn=true"
                "wrappedOn=false"
                "blittable=Some true"
                "blittable=Some false"
                "pinnable=true"
                "pinnable=false"
                "hasLayout=true"
                "hasLayout=false"
                "autoLayoutOrHasAutoLayoutField=true"
                "autoLayoutOrHasAutoLayoutField=false"
                "int128=true"
                "int128=false"
                "enum=true"
                "enum=false"
                "onDiffersFromOff"
            ] do
            if coverage.Count key < 5 then
                failwith $"only %d{coverage.Count key} cases of the fixed sample had %s{key}: %A{coverage.Reached}"

        // The decimal floating-point fact is exercised where the runtime has the types.
        if not decimalFloatingPointTypes.IsEmpty then
            coverage.Count "decimalFloatingPoint=true" |> shouldBeGreaterThan 4

    /// Every leaf field kind under every `[MarshalAs]` value (and none), in a sequential struct of
    /// each charset that holds that one field: each arm of `IsFieldBlittable` and each native type it
    /// accepts or refuses, which the generated cases meet too rarely to settle on every run.
    [<Test>]
    let ``Layout facts agree with the host's CoreCLR on every one-field struct`` () : unit =
        let leaves =
            [
                yield! valueTypeLeaves |> List.map Kind.Named
                yield Kind.Named typeof<string>
                yield Kind.Enum EnumOver.Int32
                yield Kind.Enum EnumOver.Byte
                yield Kind.Enum EnumOver.Char
                yield Kind.Enum EnumOver.Boolean
                yield Kind.Pointer
                yield Kind.FunctionPointer
            ]

        let answers =
            [
                for kind in leaves do
                    for marshalAs in None :: List.map Some marshalAsChoices do
                        for charSet in [ CharSetChoice.Ansi ; CharSetChoice.Unicode ; CharSetChoice.Auto ] do
                            yield
                                Kind.Struct
                                    {
                                        Layout = Layout.Sequential
                                        CharSet = charSet
                                        Fields =
                                            [
                                                {
                                                    Kind = kind
                                                    MarshalAs = marshalAs
                                                }
                                            ]
                                    }
            ]
            |> List.mapi (fun i top -> check $"LayoutFactsSweep%d{i}" top)

        // Both answers came up, so the sweep separated blittable fields from the rest.
        let blittable =
            answers |> List.countBy (fun (host, _) -> host.Blittable) |> Map.ofList

        blittable.GetValueOrDefault (Some true) |> shouldBeGreaterThan 0
        blittable.GetValueOrDefault (Some false) |> shouldBeGreaterThan 0

    let private enumNames : string list =
        [
            "SelfEnum"
            "CycleA"
            "CycleB"
            "EnumOfEnum"
            "StructEnum"
            "ImmutableEnum"
            "SequentialEnum"
            "MethodHandleEnum"
            "FieldHandleEnum"
        ]

    /// A CoreLib type by name, for one F# cannot name in `typeof`: byref-like or internal.
    let private coreLibType (name : string) : Type =
        typeof<obj>.Assembly.GetType name
        |> Option.ofObj
        |> Option.defaultWith (fun () -> failwith $"CoreLib has no %s{name}")

    /// Value types CoreCLR may refuse to load, each with a struct holding it.
    ///
    /// Enums whose one instance field is not of a primitive type: `SelfEnum`'s field is of
    /// `SelfEnum` itself, `CycleA`'s and `CycleB`'s are of each other, `EnumOfEnum`'s is of an
    /// ordinary enum, `StructEnum`'s is of a struct, and `ImmutableEnum`'s is of a struct in another
    /// assembly. `SequentialEnum` is over `int` but declares sequential layout. `MethodHandleEnum`'s
    /// field is of CoreLib's `RuntimeMethodHandleInternal`, and `FieldHandleEnum`'s of
    /// `RuntimeFieldHandleInternal`: a field of either is judged as a native integer, but an enum's
    /// field is checked by its signature, in which each is a struct.
    ///
    /// Generic structs that hold an instantiation of themselves by value: `SelfNest<T>` holds a
    /// `SelfNest<SelfNest<T>>`, and `WrapNest<T>` a `WrapNest<Wrap<T>>`; `HoldsSelfNest` and
    /// `HoldsWrapNest` hold each at `int`. `UsesHolder` holds a `Holder<UsesHolder>`, which holds
    /// only an `int`. `HoldsExpandingEnum` holds an `Outer<int>.E`, an enum over `Outer<Wrap<int>>.E`.
    /// `HoldsSwapped` holds a `Pair<Swap<int>, int>`, which reaches `Pair<int, Swap<int>>` and ends;
    /// `HoldsSwap` holds a `Swap<int>`, and `HoldsHolderOfSwap` a `Holder<Swap<int>>`. `HoldsPayload` holds a `Wrap<Payload>`, where `Payload` holds
    /// a `Wrap<Holder<Payload>>`. `HoldsUsesHolder` holds a `UsesHolder`. `HoldsSwapXY` holds a
    /// `SwapXY<int, long>`, which holds a `Pair<int, SwapXY<long, int>>`, and `HoldsCycA` a
    /// `CycA<int>`, which holds a `Pair<int, CycB<int>>`, where `CycB<int>` holds a
    /// `Pair<int, CycA<int>>`. `HoldsNestedTuple` holds a `ValueTuple<int, ValueTuple<int, int>>`, and
    /// `HoldsWrapWrap` a `Wrap<Wrap<Wrap<int>>>`. `Node` holds a `Children<Node>`, which holds an
    /// `ImmutableArray<Node>`. `CrossNode` holds a `CrossChildren<CrossNode>`, which holds an
    /// `ImmutableArray<CrossNode>` and a `Pair<int, CrossNode>`.
    /// `HoldsSelf` holds itself by value. `HoldsLiteral` holds an `int`, and a literal `string` that
    /// is not static, which CoreCLR gives no storage.
    ///
    /// `CustomFormat` and `AutoCustomFormat` declare a custom string format, which CoreCLR refuses on
    /// a type with layout and ignores on one without; `Holds` of each holds it.
    ///
    /// `ExplicitGeneric<T>` declares explicit layout, placing its `T` at offset 0, which CoreCLR
    /// refuses of any generic type (`GatherGenericsInfo`), whatever its instantiation;
    /// `HoldsExplicitGeneric` holds one at `int`.
    let private oddCorpus : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "OddTypes", typeof<obj>.Assembly)

        let md = builder.DefineDynamicModule "OddTypes"
        let sequential = structAttributes Layout.Sequential CharSetChoice.Ansi

        let genericStruct (name : string) (field : GenericTypeParameterBuilder -> TypeBuilder -> Type) : TypeBuilder =
            let tb = md.DefineType (name, sequential, typeof<ValueType>)
            let parameters = tb.DefineGenericParameters [| "T" |]
            tb.DefineField ("X", field parameters.[0] tb, FieldAttributes.Public) |> ignore
            tb.CreateType () |> ignore
            tb

        let wrap = genericStruct "Wrap" (fun t _ -> t :> Type)

        let selfNest =
            genericStruct "SelfNest" (fun t tb -> tb.MakeGenericType (tb.MakeGenericType (t :> Type)))

        let wrapNest =
            genericStruct "WrapNest" (fun t tb -> tb.MakeGenericType (wrap.MakeGenericType (t :> Type)))

        let holder = genericStruct "Holder" (fun _ _ -> typeof<int>)

        // `Pair<T, U> { T X; }` and `Swap<T> { Pair<T, Swap<T>> X; }`: `Pair<Swap<int>, int>`
        // reaches `Pair<int, Swap<int>>`, whose arguments hold both of its own, but only crosswise.
        let pair =
            let tb = md.DefineType ("Pair", sequential, typeof<ValueType>)
            let parameters = tb.DefineGenericParameters [| "T" ; "U" |]
            tb.DefineField ("X", parameters.[0], FieldAttributes.Public) |> ignore
            tb.CreateType () |> ignore
            tb

        let swap =
            genericStruct "Swap" (fun t tb -> pair.MakeGenericType (t :> Type, tb.MakeGenericType (t :> Type)))

        // `SwapXY<T, U> { Pair<T, SwapXY<U, T>> X; }`: `SwapXY<int, long>` names `SwapXY<long, int>`,
        // which names `SwapXY<int, long>`, as a type argument that `Pair` does not store.
        let swapXY =
            let tb = md.DefineType ("SwapXY", sequential, typeof<ValueType>)
            let parameters = tb.DefineGenericParameters [| "T" ; "U" |]

            let crosswise = tb.MakeGenericType (parameters.[1] :> Type, parameters.[0] :> Type)

            tb.DefineField ("X", pair.MakeGenericType (parameters.[0] :> Type, crosswise), FieldAttributes.Public)
            |> ignore

            tb.CreateType () |> ignore
            tb

        // `CycA<T> { Pair<T, CycB<T>> X; }` and `CycB<T> { Pair<T, CycA<T>> X; }`.
        let cycA =
            let a = md.DefineType ("CycA", sequential, typeof<ValueType>)
            let aParameters = a.DefineGenericParameters [| "T" |]
            let b = md.DefineType ("CycB", sequential, typeof<ValueType>)
            let bParameters = b.DefineGenericParameters [| "T" |]

            let field (tb : TypeBuilder) (t : Type) (other : TypeBuilder) : unit =
                tb.DefineField ("X", pair.MakeGenericType (t, other.MakeGenericType t), FieldAttributes.Public)
                |> ignore

            field a aParameters.[0] b
            field b bParameters.[0] a
            a.CreateType () |> ignore
            b.CreateType () |> ignore
            a

        // `Children<T> { ImmutableArray<T> A; }` and `Node { Children<Node> X; }`: CoreCLR lays `Node`
        // out over `Children<__Canon>`, whose `ImmutableArray<__Canon>` names nothing being loaded.
        let children =
            genericStruct "Children" (fun t _ -> typedefof<ImmutableArray<int>>.MakeGenericType (t :> Type))

        let node =
            let tb = md.DefineType ("Node", sequential, typeof<ValueType>)

            tb.DefineField ("X", children.MakeGenericType (tb :> Type), FieldAttributes.Public)
            |> ignore

            tb.CreateType () |> ignore

        // `CrossChildren<T> { ImmutableArray<T> A; Pair<int, CrossNode> B; }` and
        // `CrossNode { CrossChildren<CrossNode> X; }`: CoreCLR lays `CrossNode` out over
        // `CrossChildren<__Canon>`, whose `Pair<int, CrossNode>` names `CrossNode` outright.
        do
            let crossChildren = md.DefineType ("CrossChildren", sequential, typeof<ValueType>)
            let parameters = crossChildren.DefineGenericParameters [| "T" |]
            let crossNode = md.DefineType ("CrossNode", sequential, typeof<ValueType>)

            crossChildren.DefineField (
                "A",
                typedefof<ImmutableArray<int>>.MakeGenericType (parameters.[0] :> Type),
                FieldAttributes.Public
            )
            |> ignore

            crossChildren.DefineField ("B", pair.MakeGenericType (typeof<int>, crossNode), FieldAttributes.Public)
            |> ignore

            crossNode.DefineField ("X", crossChildren.MakeGenericType (crossNode :> Type), FieldAttributes.Public)
            |> ignore

            crossChildren.CreateType () |> ignore
            crossNode.CreateType () |> ignore

        // `TupleChildren<T> { ImmutableArray<ValueTuple<T>> A; }` and
        // `TupleNode { TupleChildren<TupleNode> X; }`: CoreCLR lays `TupleNode` out over
        // `TupleChildren<__Canon>`, so loads `ValueTuple<__Canon>`, not `ValueTuple<TupleNode>`.
        do
            let tupleChildren = md.DefineType ("TupleChildren", sequential, typeof<ValueType>)
            let parameters = tupleChildren.DefineGenericParameters [| "T" |]
            let tupleNode = md.DefineType ("TupleNode", sequential, typeof<ValueType>)

            tupleChildren.DefineField (
                "A",
                typedefof<ImmutableArray<int>>
                    .MakeGenericType (typedefof<ValueTuple<int>>.MakeGenericType (parameters.[0] :> Type)),
                FieldAttributes.Public
            )
            |> ignore

            tupleNode.DefineField ("X", tupleChildren.MakeGenericType (tupleNode :> Type), FieldAttributes.Public)
            |> ignore

            tupleChildren.CreateType () |> ignore
            tupleNode.CreateType () |> ignore

        let usesHolder =
            let tb = md.DefineType ("UsesHolder", sequential, typeof<ValueType>)

            tb.DefineField ("X", holder.MakeGenericType (tb :> Type), FieldAttributes.Public)
            |> ignore

            tb.CreateType () |> ignore
            tb :> Type

        // `Payload { Wrap<Holder<Payload>> X; }`: `Wrap<Payload>` reaches `Wrap<Holder<Payload>>`,
        // whose argument contains its own, but `Holder` stores none of its argument.
        let payload =
            let tb = md.DefineType ("Payload", sequential, typeof<ValueType>)

            tb.DefineField ("X", wrap.MakeGenericType (holder.MakeGenericType (tb :> Type)), FieldAttributes.Public)
            |> ignore

            tb.CreateType () |> ignore
            tb :> Type

        // `Outer<T>.E`, an enum whose field is `Outer<Wrap<T>>.E`. An enum may be generic only
        // through the type it is nested in.
        let expandingEnum =
            let outer =
                md.DefineType ("Outer", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

            outer.DefineGenericParameters [| "T" |] |> ignore

            let e =
                outer.DefineNestedType ("E", TypeAttributes.NestedPublic ||| TypeAttributes.Sealed, typeof<Enum>)

            let parameters = e.DefineGenericParameters [| "T" |]

            e.DefineField (
                "value__",
                e.MakeGenericType (wrap.MakeGenericType (parameters.[0] :> Type)),
                FieldAttributes.Public
                ||| FieldAttributes.SpecialName
                ||| FieldAttributes.RTSpecialName
            )
            |> ignore

            outer.CreateType () |> ignore
            e.CreateType () |> ignore
            e

        for name, field in
            [
                "HoldsSelfNest", (fun (_ : TypeBuilder) -> selfNest.MakeGenericType typeof<int>)
                "HoldsWrapNest", (fun _ -> wrapNest.MakeGenericType typeof<int>)
                "HoldsExpandingEnum", (fun _ -> expandingEnum.MakeGenericType typeof<int>)
                "HoldsSwapped", (fun _ -> pair.MakeGenericType (swap.MakeGenericType typeof<int>, typeof<int>))
                "HoldsSwap", (fun _ -> swap.MakeGenericType typeof<int>)
                "HoldsHolderOfSwap", (fun _ -> holder.MakeGenericType (swap.MakeGenericType typeof<int>))
                "HoldsPayload", (fun _ -> wrap.MakeGenericType payload)
                "HoldsUsesHolder", (fun _ -> usesHolder)
                "HoldsSwapXY", (fun _ -> swapXY.MakeGenericType (typeof<int>, typeof<int64>))
                "HoldsCycA", (fun _ -> cycA.MakeGenericType typeof<int>)
                "HoldsNestedTuple", (fun _ -> typeof<ValueTuple<int, ValueTuple<int, int>>>)
                "HoldsWrapWrap",
                (fun _ -> wrap.MakeGenericType (wrap.MakeGenericType (wrap.MakeGenericType typeof<int>)))
                "HoldsSelf", (fun tb -> tb :> Type)
            ] do
            let tb = md.DefineType (name, sequential, typeof<ValueType>)
            tb.DefineField ("X", field tb, FieldAttributes.Public) |> ignore
            tb.CreateType () |> ignore

        let holdsLiteral = md.DefineType ("HoldsLiteral", sequential, typeof<ValueType>)
        holdsLiteral.DefineField ("X", typeof<int>, FieldAttributes.Public) |> ignore

        (holdsLiteral.DefineField ("L", typeof<string>, FieldAttributes.Public ||| FieldAttributes.Literal)).SetConstant
            "literal"

        holdsLiteral.CreateType () |> ignore

        for name, layout in
            [
                "CustomFormat", TypeAttributes.SequentialLayout
                "AutoCustomFormat", TypeAttributes.AutoLayout
            ] do
            let tb =
                md.DefineType (
                    name,
                    TypeAttributes.Public
                    ||| TypeAttributes.Sealed
                    ||| layout
                    ||| TypeAttributes.CustomFormatClass,
                    typeof<ValueType>
                )

            tb.DefineField ("X", typeof<int>, FieldAttributes.Public) |> ignore
            let formatted = tb.CreateType ()
            let holder = md.DefineType ("Holds" + name, sequential, typeof<ValueType>)
            holder.DefineField ("X", formatted, FieldAttributes.Public) |> ignore
            holder.CreateType () |> ignore

        let explicitGeneric =
            let tb =
                md.DefineType (
                    "ExplicitGeneric",
                    TypeAttributes.Public
                    ||| TypeAttributes.Sealed
                    ||| TypeAttributes.ExplicitLayout,
                    typeof<ValueType>
                )

            let parameters = tb.DefineGenericParameters [| "T" |]
            (tb.DefineField ("X", parameters.[0], FieldAttributes.Public)).SetOffset 0
            tb.CreateType () |> ignore
            tb

        let holdsExplicitGeneric =
            md.DefineType ("HoldsExplicitGeneric", sequential, typeof<ValueType>)

        holdsExplicitGeneric.DefineField ("X", explicitGeneric.MakeGenericType typeof<int>, FieldAttributes.Public)
        |> ignore

        holdsExplicitGeneric.CreateType () |> ignore

        let ordinary =
            (md.DefineEnum ("Ordinary", TypeAttributes.Public, typeof<int>)).CreateType ()

        let plain =
            md.DefineType ("Plain", structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

        plain.DefineField ("X", typeof<int>, FieldAttributes.Public) |> ignore
        let plain = plain.CreateType ()

        let enums =
            enumNames
            |> List.map (fun name ->
                let layout =
                    if name = "SequentialEnum" then
                        TypeAttributes.SequentialLayout
                    else
                        TypeAttributes.AutoLayout

                name, md.DefineType (name, TypeAttributes.Public ||| TypeAttributes.Sealed ||| layout, typeof<Enum>)
            )
            |> Map.ofList

        for name, underlying in
            [
                "SelfEnum", (enums.["SelfEnum"] :> Type)
                "CycleA", (enums.["CycleB"] :> Type)
                "CycleB", (enums.["CycleA"] :> Type)
                "EnumOfEnum", ordinary
                "StructEnum", plain
                "ImmutableEnum", typeof<ImmutableArray<int>>
                "SequentialEnum", typeof<int>
                "MethodHandleEnum", coreLibType "System.RuntimeMethodHandleInternal"
                "FieldHandleEnum", coreLibType "System.RuntimeFieldHandleInternal"
            ] do
            enums.[name]
                .DefineField (
                    "value__",
                    underlying,
                    FieldAttributes.Public
                    ||| FieldAttributes.SpecialName
                    ||| FieldAttributes.RTSpecialName
                )
            |> ignore

        for KeyValue (name, tb) in enums do
            tb.CreateType () |> ignore

            let holder =
                md.DefineType ("Holds" + name, structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

            holder.DefineField ("E", tb, FieldAttributes.Public) |> ignore
            holder.CreateType () |> ignore

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    /// The types of `oddCorpus` whose load kills .NET 10's CoreCLR on x64 Unix with SIGSEGV. Each is,
    /// or holds by value, a struct with a field whose type arguments name that struct's own
    /// instantiation, which CoreCLR lays out over `__Canon`. .NET 11 loads them
    /// (dotnet/runtime#130088), as .NET 10 does on arm64, except that .NET 11 on x64 Unix refuses
    /// `TupleNode`, which it loads on arm64.
    let private crashingOnNet10X64 : string list =
        [
            "HoldsSwapped"
            "HoldsSwap"
            "HoldsPayload"
            "HoldsUsesHolder"
            "TupleNode"
        ]

    /// The types of the comparison of `oddCorpus` with the host whose facts are refused on .NET 10:
    /// each is, or loads, a struct with a field whose type arguments name that struct's own
    /// instantiation. Which of those .NET 10 dies loading on x64 Unix depends on more than this
    /// shape, so the host does not load any of them in this process on .NET 10.
    let private refusedOnNet10 : string list =
        [
            "HoldsSelfNest"
            "UsesHolder"
            "Node"
            "CrossNode"
            "HoldsSwapped"
            "HoldsSwap"
            "HoldsHolderOfSwap"
            "HoldsPayload"
            "HoldsUsesHolder"
        ]

    /// Whether `facts` are the refusal of a value type .NET 10 may die loading.
    let private isNet10Refusal (facts : Result<ValueTypeLayoutFacts option, TypeBindingFailure>) : bool =
        match facts with
        | Error (TypeBindingFailure.Unmodelled unmodelled) -> unmodelled.Diagnostic.Contains ".NET 10"
        | _ -> false

    /// Where the host loads one of `oddCorpus`'s types the facts must say what it says, and where it
    /// refuses one they must be a failure, not a walk without end. CoreCLR strips an enum-typed
    /// field of an enum down to that enum's underlying type (`#FieldDescTypeMorph`,
    /// methodtablebuilder.cpp), then refuses an enum whose field is still not of a primitive type.
    ///
    /// On .NET 10 the facts refuse `refusedOnNet10` on every platform, and the host does not load
    /// them in this process; a test below runs `crashingOnNet10X64` out of process.
    [<Test>]
    let ``A value type the host refuses to load is a failure, and one it loads agrees`` () : unit =
        let context = Runtime.Loader.AssemblyLoadContext ("OddTypes", isCollectible = true)

        try
            let hostAssembly = context.LoadFromStream (new MemoryStream (oddCorpus))

            let dumped =
                Assembly.read loggerFactory (Some "OddTypes.dll") (new MemoryStream (oddCorpus))

            let mutable state = baseState.Force().WithLoadedAssembly dumped

            let onNet10 =
                match EmulatedRuntime.ofCoreLib bct.Corelib with
                | EmulatedRuntime.Net10 -> true
                | EmulatedRuntime.Net11 -> false

            let outcomes =
                (enumNames |> List.collect (fun name -> [ name ; "Holds" + name ]))
                @ [
                    "HoldsSelfNest"
                    "HoldsWrapNest"
                    "UsesHolder"
                    "Node"
                    "CrossNode"
                    "HoldsExpandingEnum"
                    "HoldsSwapped"
                    "HoldsSwap"
                    "HoldsHolderOfSwap"
                    "HoldsPayload"
                    "HoldsUsesHolder"
                    "HoldsSwapXY"
                    "HoldsCycA"
                    "HoldsNestedTuple"
                    "HoldsWrapWrap"
                    "HoldsSelf"
                    "HoldsLiteral"
                    "CustomFormat"
                    "HoldsCustomFormat"
                    "AutoCustomFormat"
                    "HoldsAutoCustomFormat"
                    "HoldsExplicitGeneric"
                ]
                |> List.map (fun name ->
                    let tried = not (onNet10 && List.contains name refusedOnNet10)

                    // The host may refuse the type as soon as it is named.
                    let hostType =
                        if not tried then
                            None
                        else

                        try
                            let hostType = hostAssembly.GetType name
                            RuntimeHelpers.GetUninitializedObject hostType |> ignore
                            Some hostType
                        with :? TypeLoadException ->
                            None

                    let hostLoads = hostType.IsSome

                    let typeInfo =
                        dumped.TypeDefs.Values |> Seq.filter (fun t -> t.Name = name) |> Seq.exactlyOne

                    let next, handle =
                        TypeSystemState.concretizeType
                            loggerFactory
                            HostImage.runtimeDirs
                            bct
                            state
                            dumped.DefinitionFullName
                            ImmutableArray.Empty
                            ImmutableArray.Empty
                            (TypeDefn.FromDefinition (
                                typeInfo.Identity,
                                System.Reflection.Metadata.SignatureTypeKind.ValueType
                            ))
                        |> BindingResult.bound

                    let immutableLoaded (state : TypeSystemState) : bool =
                        state.LoadedAssembly typeof<ImmutableArray<int>>.Assembly.FullName
                        |> Option.isSome

                    let loadedBefore = immutableLoaded next

                    let next, facts =
                        LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct next handle

                    state <- next

                    // A failure keeps what loaded before it: binding `ImmutableEnum`'s field loads the
                    // assembly that declares `ImmutableArray`.
                    if name = "ImmutableEnum" then
                        (loadedBefore, immutableLoaded next) |> shouldEqual (false, true)

                    match hostType, facts with
                    | _, facts when not tried ->
                        if not (isNet10Refusal facts) then
                            failwith $"%s{name}: expected the .NET 10 refusal, but the facts are %A{facts}"
                    | Some hostType, Ok (Some facts) ->
                        if hostType.IsEnum then
                            facts |> shouldEqual ValueTypeLayoutFacts.Enum
                        else
                            let pinnable = hostPinnable hostType

                            if facts.ContainsGcPointers = pinnable then
                                failwith $"%s{name}: the host pins it %b{pinnable}, but the facts are %A{facts}"

                            match hostBlittable pinnable hostType with
                            | Some blittable when blittable <> facts.IsBlittable ->
                                failwith
                                    $"%s{name}: the host finds it blittable %b{blittable}, but the facts are %A{facts}"
                            | _ -> ()
                    | None, Error (TypeBindingFailure.Unmodelled _) -> ()
                    | _, other ->
                        failwith
                            $"%s{name}: the host loads it %b{hostLoads} (tried %b{tried}), but the facts are %A{other}"

                    name, (if tried then Some hostLoads else None)
                )

            // The host draws the line where the comparison above needs it drawn.
            // This process tries `refusedOnNet10` only off .NET 10.
            let refused (offNet10 : bool) : bool option = if onNet10 then None else Some offNet10

            outcomes
            |> shouldEqual
                [
                    "SelfEnum", Some false
                    "HoldsSelfEnum", Some false
                    "CycleA", Some false
                    "HoldsCycleA", Some false
                    "CycleB", Some false
                    "HoldsCycleB", Some false
                    "EnumOfEnum", Some true
                    "HoldsEnumOfEnum", Some true
                    "StructEnum", Some false
                    "HoldsStructEnum", Some false
                    "ImmutableEnum", Some false
                    "HoldsImmutableEnum", Some false
                    "SequentialEnum", Some false
                    "HoldsSequentialEnum", Some false
                    "MethodHandleEnum", Some false
                    "HoldsMethodHandleEnum", Some false
                    "FieldHandleEnum", Some false
                    "HoldsFieldHandleEnum", Some false
                    "HoldsSelfNest", refused false
                    "HoldsWrapNest", Some false
                    "UsesHolder", refused true
                    "Node", refused true
                    "CrossNode", refused false
                    "HoldsExpandingEnum", Some false
                    "HoldsSwapped", refused true
                    "HoldsSwap", refused true
                    "HoldsHolderOfSwap", refused true
                    "HoldsPayload", refused true
                    "HoldsUsesHolder", refused true
                    "HoldsSwapXY", Some false
                    "HoldsCycA", Some false
                    "HoldsNestedTuple", Some true
                    "HoldsWrapWrap", Some true
                    "HoldsSelf", Some false
                    "HoldsLiteral", Some true
                    "CustomFormat", Some false
                    "HoldsCustomFormat", Some false
                    "AutoCustomFormat", Some true
                    "HoldsAutoCustomFormat", Some true
                    "HoldsExplicitGeneric", Some false
                ]
        finally
            context.Unload ()

    /// A type named in terms of `oddCorpus`'s types.
    type private OddType =
        | Int
        | Long
        /// The corpus type of this name, instantiated over these if it is generic.
        | Odd of name : string * args : OddType list

        override this.ToString () : string =
            match this with
            | Int -> "int"
            | Long -> "long"
            | Odd (name, []) -> name
            | Odd (name, args) -> $"""%s{name}<%s{args |> List.map string |> String.concat ", "}>"""

    /// `t` on the host, from `hostAssembly`, the corpus as the host loaded it.
    let rec private hostOddType (hostAssembly : Assembly) (t : OddType) : Type =
        match t with
        | Int -> typeof<int>
        | Long -> typeof<int64>
        | Odd (name, args) ->
            let definition = hostAssembly.GetType (name, throwOnError = true)

            match args with
            | [] -> definition
            | args -> definition.MakeGenericType (args |> List.map (hostOddType hostAssembly) |> Array.ofList)

    /// `t`'s spelling in `dumped`, the corpus as PawPrint read it.
    let rec private oddSpelling (dumped : DumpedAssembly) (t : OddType) : TypeDefn =
        match t with
        | Int -> TypeDefn.PrimitiveType PrimitiveType.Int32
        | Long -> TypeDefn.PrimitiveType PrimitiveType.Int64
        | Odd (name, args) ->
            let typeInfo =
                dumped.TypeDefs.Values |> Seq.filter (fun i -> i.Name = name) |> Seq.exactlyOne

            let definition =
                TypeDefn.FromDefinition (typeInfo.Identity, System.Reflection.Metadata.SignatureTypeKind.ValueType)

            match args with
            | [] -> definition
            | args ->
                TypeDefn.GenericInstantiation (
                    definition,
                    args |> List.map (oddSpelling dumped) |> ImmutableArray.CreateRange
                )

    /// CoreCLR loads the value types among an instantiation's type arguments before the
    /// instantiation itself, so `Pair<int, SwapXY<long, int>>` fails to load though `Pair` stores
    /// only its `int`. The facts of each instantiation of `oddCorpus`'s generic types here must fail
    /// exactly where the host refuses it. The host refuses `SwapXY` and `CycA` as soon as they are
    /// named, as their typical instantiations already cycle. On .NET 10 the facts refuse those
    /// loading `Swap` or `UsesHolder`, as for `refusedOnNet10`, and the host does not load them.
    [<Test>]
    let ``An instantiation whose type argument the host cannot load is a failure`` () : unit =
        let context =
            Runtime.Loader.AssemblyLoadContext ("OddInstantiations", isCollectible = true)

        try
            let hostAssembly = context.LoadFromStream (new MemoryStream (oddCorpus))

            let dumped =
                Assembly.read loggerFactory (Some "OddTypes.dll") (new MemoryStream (oddCorpus))

            let mutable state = baseState.Force().WithLoadedAssembly dumped
            let swapXY = Odd ("SwapXY", [ Long ; Int ])

            let onNet10 =
                match EmulatedRuntime.ofCoreLib bct.Corelib with
                | EmulatedRuntime.Net10 -> true
                | EmulatedRuntime.Net11 -> false

            let refusedHere =
                [ "Pair<int, Swap<int>>" ; "Pair<int, UsesHolder>" ; "Holder<Swap<int>>" ]

            let outcomes =
                [
                    Odd ("Pair", [ Int ; swapXY ])
                    Odd ("Pair", [ swapXY ; Int ])
                    Odd ("Pair", [ Int ; Odd ("CycA", [ Int ]) ])
                    Odd ("Pair", [ Int ; Odd ("Swap", [ Int ]) ])
                    Odd ("Pair", [ Int ; Odd ("UsesHolder", []) ])
                    Odd ("Holder", [ Odd ("Swap", [ Int ]) ])
                ]
                |> List.map (fun t ->
                    let tried = not (onNet10 && List.contains (string t) refusedHere)

                    let hostLoads =
                        if not tried then
                            false
                        else

                        try
                            RuntimeHelpers.GetUninitializedObject (hostOddType hostAssembly t) |> ignore
                            true
                        with :? TypeLoadException ->
                            false

                    let next, handle =
                        TypeSystemState.concretizeType
                            loggerFactory
                            HostImage.runtimeDirs
                            bct
                            state
                            dumped.DefinitionFullName
                            ImmutableArray.Empty
                            ImmutableArray.Empty
                            (oddSpelling dumped t)
                        |> BindingResult.bound

                    let next, facts =
                        LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct next handle

                    state <- next

                    match hostLoads, facts with
                    | _, facts when not tried ->
                        if not (isNet10Refusal facts) then
                            failwith $"%O{t}: expected the .NET 10 refusal, but the facts are %A{facts}"
                    | true, Ok (Some _) -> ()
                    | false, Error (TypeBindingFailure.Unmodelled _) -> ()
                    | _, other -> failwith $"%O{t}: the host loads it %b{hostLoads}, but the facts are %A{other}"

                    string t, (if tried then Some hostLoads else None)
                )

            let refused (offNet10 : bool) : bool option = if onNet10 then None else Some offNet10

            outcomes
            |> shouldEqual
                [
                    "Pair<int, SwapXY<long, int>>", Some false
                    "Pair<SwapXY<long, int>, int>", Some false
                    "Pair<int, CycA<int>>", Some false
                    "Pair<int, Swap<int>>", refused true
                    "Pair<int, UsesHolder>", refused true
                    "Holder<Swap<int>>", refused true
                ]
        finally
            context.Unload ()

    /// Loading an instantiation's type arguments visits each distinct one once: `Pair<P, P>` nested
    /// `depth` deep names `depth` distinct instantiations, though spelling it out names `2^depth`.
    [<Test>]
    let ``The facts of a nesting of shared type arguments cost work linear in its depth`` () : unit =
        let dumped =
            Assembly.read loggerFactory (Some "OddTypes.dll") (new MemoryStream (oddCorpus))

        let allocated (depth : int) : int64 =
            let nested =
                (Int, [ 1..depth ])
                ||> List.fold (fun inner _ -> Odd ("Pair", [ inner ; inner ]))

            let state, handle =
                TypeSystemState.concretizeType
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    (baseState.Force().WithLoadedAssembly dumped)
                    dumped.DefinitionFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (oddSpelling dumped nested)
                |> BindingResult.bound

            let before = GC.GetAllocatedBytesForCurrentThread ()

            let _, facts =
                LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle

            let after = GC.GetAllocatedBytesForCurrentThread ()

            match facts with
            | Ok (Some _) -> ()
            | other -> failwith $"depth %d{depth}: the facts are %A{other}"

            after - before

        allocated 4 |> ignore
        let shallow = allocated 8
        let deep = allocated 16

        // Linear work allocates about twice as much at twice the depth; exponential, 256 times.
        if deep > 4L * shallow then
            failwith $"the facts allocated %d{shallow} bytes at depth 8 and %d{deep} at depth 16"

    /// `f ()`, run on a thread of its own with a large stack, as concretising a deep nesting
    /// recurses further than a test thread's stack allows. An exception `f` raises is raised here.
    let private onLargeStack<'a> (f : unit -> 'a) : 'a =
        let mutable result : Result<'a, System.Runtime.ExceptionServices.ExceptionDispatchInfo> option =
            None

        let run () =
            result <-
                try
                    Some (Ok (f ()))
                with e ->
                    Some (Error (System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture e))

        let thread = Threading.Thread (run, 512 * 1024 * 1024)
        thread.Start ()
        thread.Join ()

        match result with
        | Some (Ok value) -> value
        | Some (Error captured) ->
            captured.Throw ()
            failwith "unreachable: ExceptionDispatchInfo.Throw returned"
        | None -> failwith "the thread ended without a result"

    /// A field whose type nests type arguments deeper than the walk follows is refused for its
    /// depth: `HoldsDeep<n>` holds a `Wrap<T>` nested `n` deep around an `int`, and
    /// `HoldsHoldsDeep<n>` holds a `HoldsDeep<n>`, so that the field is reached through a field
    /// held by value, which on .NET 10 is first scanned for the shape CoreCLR crashes on. CoreCLR loads each
    /// type argument before the instantiation naming it, so the nesting is of types it loads. The
    /// walk runs on the test's own stack, so a walk that recurses through the whole signature before
    /// it is refused ends the test host.
    [<Test>]
    let ``A field nesting type arguments past the bound is refused for its depth`` () : unit =
        let depths = [ 100 ; 400 ; 4000 ]

        // Emitting and reading a signature this deep recurses further than a test thread's stack
        // allows; the walk itself runs on the test's own stack.
        let build () =
            let builder =
                PersistedAssemblyBuilder (AssemblyName "DeepFields", typeof<obj>.Assembly)

            let md = builder.DefineDynamicModule "DeepFields"
            let sequential = structAttributes Layout.Sequential CharSetChoice.Ansi
            let wrap = md.DefineType ("Wrap", sequential, typeof<ValueType>)
            let parameters = wrap.DefineGenericParameters [| "T" |]
            wrap.DefineField ("X", parameters.[0], FieldAttributes.Public) |> ignore
            wrap.CreateType () |> ignore

            for depth in depths do
                let tb = md.DefineType ($"HoldsDeep%d{depth}", sequential, typeof<ValueType>)

                let fieldType =
                    (typeof<int>, [ 1..depth ])
                    ||> List.fold (fun inner _ -> wrap.MakeGenericType inner)

                tb.DefineField ("X", fieldType, FieldAttributes.Public) |> ignore

                let holder =
                    md.DefineType ($"HoldsHoldsDeep%d{depth}", sequential, typeof<ValueType>)

                holder.DefineField ("X", tb, FieldAttributes.Public) |> ignore
                tb.CreateType () |> ignore
                holder.CreateType () |> ignore

            use stream = new MemoryStream ()
            builder.Save stream
            Assembly.read loggerFactory (Some "DeepFields.dll") (new MemoryStream (stream.ToArray ()))

        let dumped = onLargeStack build

        for name in
            depths
            |> List.collect (fun depth -> [ $"HoldsDeep%d{depth}" ; $"HoldsHoldsDeep%d{depth}" ]) do

            let typeInfo =
                dumped.TypeDefs.Values |> Seq.filter (fun t -> t.Name = name) |> Seq.exactlyOne

            let state, handle =
                TypeSystemState.concretizeType
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    (baseState.Force().WithLoadedAssembly dumped)
                    dumped.DefinitionFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (TypeDefn.FromDefinition (typeInfo.Identity, System.Reflection.Metadata.SignatureTypeKind.ValueType))
                |> BindingResult.bound

            let facts =
                LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle
                |> snd

            match facts with
            | Error (TypeBindingFailure.Unmodelled unmodelled) when unmodelled.Diagnostic.Contains "deep" -> ()
            | other -> failwith $"%s{name}: expected a refusal for the depth, but the facts are %A{other}"

    /// The walk over an instantiation's type arguments stops at the nesting bound, as the walk over
    /// fields does, rather than descending to the innermost argument first: `Wrap<T>` nested `depth`
    /// deep is refused for its depth, at a cost that does not grow past the bound.
    [<Test>]
    let ``The type-argument walk stops at the nesting bound`` () : unit =
        let dumped =
            Assembly.read loggerFactory (Some "OddTypes.dll") (new MemoryStream (oddCorpus))

        let allocated (depth : int) : int64 =
            let nested =
                (Int, [ 1..depth ]) ||> List.fold (fun inner _ -> Odd ("Wrap", [ inner ]))

            let state, handle =
                TypeSystemState.concretizeType
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    (baseState.Force().WithLoadedAssembly dumped)
                    dumped.DefinitionFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (oddSpelling dumped nested)
                |> BindingResult.bound

            let before = GC.GetAllocatedBytesForCurrentThread ()

            let _, facts =
                LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle

            let after = GC.GetAllocatedBytesForCurrentThread ()

            match facts with
            | Error (TypeBindingFailure.Unmodelled _) -> ()
            | other -> failwith $"depth %d{depth}: expected a refusal for the depth, but the facts are %A{other}"

            after - before

        onLargeStack (fun () -> allocated 100) |> ignore
        let shallow = onLargeStack (fun () -> allocated 250)
        let deep = onLargeStack (fun () -> allocated 1000)

        // A walk bounded at the nesting limit costs the same at both depths; one that descends to
        // the innermost argument first costs four times as much at the greater.
        if deep > 2L * shallow then
            failwith $"the facts allocated %d{shallow} bytes at depth 250 and %d{deep} at depth 1000"

    /// Below a field naming its own type as a type argument, CoreCLR loads an instantiation over
    /// `__Canon` wherever the type parameter bound to that type is nested in another type argument,
    /// as in `TupleNode`'s `ImmutableArray<ValueTuple<T>>`. PawPrint does not walk an instantiation
    /// over `__Canon`, so it refuses such a type as unmodelled, and does not claim that CoreCLR
    /// refuses a type the host loads on arm64. Whether CoreCLR loads `TupleNode` depends on the
    /// platform: .NET 11 on x64 Unix refuses it. On .NET 10, which dies loading it on x64 Unix, the
    /// facts give the .NET 10 refusal first, and the host does not load it.
    [<Test>]
    let ``A type argument CoreCLR loads over __Canon is refused as unmodelled, not as a cycle`` () : unit =
        let onNet10 =
            match EmulatedRuntime.ofCoreLib bct.Corelib with
            | EmulatedRuntime.Net10 -> true
            | EmulatedRuntime.Net11 -> false

        if not onNet10 then
            let context = Runtime.Loader.AssemblyLoadContext ("TupleNode", isCollectible = true)

            let hostLoads =
                try
                    let hostAssembly = context.LoadFromStream (new MemoryStream (oddCorpus))

                    try
                        let hostType = hostAssembly.GetType ("TupleNode", throwOnError = true)
                        RuntimeHelpers.GetUninitializedObject hostType |> ignore
                        true
                    with :? TypeLoadException ->
                        false
                finally
                    context.Unload ()

            let x64Unix =
                RuntimeInformation.ProcessArchitecture = Architecture.X64
                && not (OperatingSystem.IsWindows ())

            hostLoads |> shouldEqual (not x64Unix)

        let dumped =
            Assembly.read loggerFactory (Some "OddTypes.dll") (new MemoryStream (oddCorpus))

        let typeInfo =
            dumped.TypeDefs.Values
            |> Seq.filter (fun t -> t.Name = "TupleNode")
            |> Seq.exactlyOne

        let state, handle =
            TypeSystemState.concretizeType
                loggerFactory
                HostImage.runtimeDirs
                bct
                (baseState.Force().WithLoadedAssembly dumped)
                dumped.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                (TypeDefn.FromDefinition (typeInfo.Identity, System.Reflection.Metadata.SignatureTypeKind.ValueType))
            |> BindingResult.bound

        let facts =
            LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle
            |> snd

        if onNet10 then
            if not (isNet10Refusal facts) then
                failwith $"TupleNode: expected the .NET 10 refusal, but the facts are %A{facts}"
        else

        match facts with
        | Error (TypeBindingFailure.Unmodelled unmodelled) when unmodelled.Diagnostic.Contains "__Canon" -> ()
        | other -> failwith $"TupleNode: expected a refusal naming __Canon, but the facts are %A{other}"

    /// A struct `HoldsAbsent` holding an `AbsentHead<AbsentArg>`, where `AbsentHead<T>` (which stores
    /// only an `int`) and `AbsentArg` are declared in two assemblies neither the host nor PawPrint
    /// will find. CoreCLR binds the instantiation's generic type before its arguments
    /// (`SigPointer::GetTypeHandleThrowing`), so the failure names `AbsentHead`'s assembly.
    [<Test>]
    let ``A field's generic type is bound before its type arguments`` () : unit =
        let provider (name : string) (define : ModuleBuilder -> unit) : byte[] =
            let builder = PersistedAssemblyBuilder (AssemblyName name, typeof<obj>.Assembly)
            define (builder.DefineDynamicModule name)
            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let structType (md : ModuleBuilder) (name : string) (generic : bool) : unit =
            let tb =
                md.DefineType (name, structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

            if generic then
                tb.DefineGenericParameters [| "T" |] |> ignore

            tb.DefineField ("X", typeof<int>, FieldAttributes.Public) |> ignore
            tb.CreateType () |> ignore

        let head = provider "AbsentHeadProvider" (fun md -> structType md "AbsentHead" true)
        let arg = provider "AbsentArgProvider" (fun md -> structType md "AbsentArg" false)

        let providers =
            Runtime.Loader.AssemblyLoadContext ("AbsentProviders", isCollectible = true)

        let image =
            try
                let head = providers.LoadFromStream (new MemoryStream (head))
                let arg = providers.LoadFromStream (new MemoryStream (arg))

                let builder =
                    PersistedAssemblyBuilder (AssemblyName "AbsentClient", typeof<obj>.Assembly)

                let md = builder.DefineDynamicModule "AbsentClient"

                let tb =
                    md.DefineType (
                        "HoldsAbsent",
                        structAttributes Layout.Sequential CharSetChoice.Ansi,
                        typeof<ValueType>
                    )

                let fieldType =
                    (head.GetType "AbsentHead").MakeGenericType (arg.GetType "AbsentArg")

                tb.DefineField ("F", fieldType, FieldAttributes.Public) |> ignore
                tb.CreateType () |> ignore
                use stream = new MemoryStream ()
                builder.Save stream
                stream.ToArray ()
            finally
                providers.Unload ()

        let context =
            Runtime.Loader.AssemblyLoadContext ("AbsentClient", isCollectible = true)

        try
            let hostAssembly = context.LoadFromStream (new MemoryStream (image))

            let hostMissing =
                try
                    // The host may refuse the type as soon as it is named.
                    RuntimeHelpers.GetUninitializedObject (hostAssembly.GetType ("HoldsAbsent", throwOnError = true))
                    |> ignore

                    failwith "the host loaded HoldsAbsent"
                with :? FileNotFoundException as e ->
                    AssemblyName(e.FileName).Name

            let dumped =
                Assembly.read loggerFactory (Some "AbsentClient.dll") (new MemoryStream (image))

            let typeInfo =
                dumped.TypeDefs.Values
                |> Seq.filter (fun t -> t.Name = "HoldsAbsent")
                |> Seq.exactlyOne

            let state, handle =
                TypeSystemState.concretizeType
                    loggerFactory
                    HostImage.runtimeDirs
                    bct
                    (baseState.Force().WithLoadedAssembly dumped)
                    dumped.DefinitionFullName
                    ImmutableArray.Empty
                    ImmutableArray.Empty
                    (TypeDefn.FromDefinition (typeInfo.Identity, System.Reflection.Metadata.SignatureTypeKind.ValueType))
                |> BindingResult.bound

            let pawPrintMissing =
                match LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle with
                | _, Error (TypeBindingFailure.AssemblyUnavailable reference) -> reference.Name.Name
                | _, other -> failwith $"expected an unavailable assembly, got %A{other}"

            (hostMissing, pawPrintMissing)
            |> shouldEqual ("AbsentHeadProvider", "AbsentHeadProvider")
        finally
            context.Unload ()

    /// The real runtime, each in a process of its own, on `crashingOnNet10X64`, and on `UsesHolder`
    /// and `HoldsSwapXY`, which it loads and refuses on every platform. Whether it dies of the first
    /// depends on the runtime and the platform, which is why the facts refuse them on .NET 10
    /// everywhere. `UsesHolder` it loads, though `TupleNode`, whose shape is the same, kills it, so
    /// the facts refuse every value type of that shape on .NET 10.
    [<Test>]
    let ``The real runtime dies loading some self-substituted structs, on .NET 10 on x64 Unix only`` () : unit =
        let driverSource =
            """
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

public static class Driver
{
    public static int Main(string[] args)
    {
        Assembly assembly = Assembly.LoadFrom(args[0]);
        try
        {
            // The runtime may refuse the type as soon as it is named.
            RuntimeHelpers.GetUninitializedObject(assembly.GetType(args[1], throwOnError: true));
            return 0;
        }
        catch (TypeLoadException)
        {
            return 1;
        }
    }
}
"""

        let driver =
            Roslyn.compileAssembly
                "OddTypesDriver"
                Microsoft.CodeAnalysis.OutputKind.ConsoleApplication
                []
                [ driverSource ]

        let x64Unix =
            RuntimeInformation.ProcessArchitecture = Architecture.X64
            && not (OperatingSystem.IsWindows ())

        let net10 = FrameworkUnderTest.runtime () = EmulatedRuntime.Net10

        let directory = Directory.CreateTempSubdirectory "odd-types"

        try
            let oddPath = Path.Combine (directory.FullName, "OddTypes.dll")
            File.WriteAllBytes (oddPath, oddCorpus)
            let driverPath = Path.Combine (directory.FullName, "OddTypesDriver.dll")
            File.WriteAllBytes (driverPath, driver)

            let expectations =
                (crashingOnNet10X64
                 |> List.map (fun name ->
                     name,
                     if net10 && x64Unix then
                         RealRuntimeResult.SignalTerminated WoofWare.PosixKernel.Signal.SIGSEGV
                     elif x64Unix && name = "TupleNode" then
                         RealRuntimeResult.NormalExit 1
                     else
                         RealRuntimeResult.NormalExit 0
                 ))
                @ [
                    "UsesHolder", RealRuntimeResult.NormalExit 0
                    "HoldsSwapXY", RealRuntimeResult.NormalExit 1
                ]

            for name, expected in expectations do
                let result = RealRuntime.executeAssemblyInPlace [| oddPath ; name |] driverPath

                if result <> expected then
                    failwith $"%s{name}: expected %O{expected} from the real runtime, got %O{result}"
        finally
            directory.Delete true

    /// Byref-like structs, which hold a byref (or a `TypedReference`, or a `Span<T>`) and nothing
    /// that is an object reference, each with `[UnmanagedCallersOnly]` methods `Direct<name>` taking
    /// it. C# refuses to declare such a method, so they are emitted.
    let private byrefLikeCorpus (name : string) (disableRuntimeMarshalling : bool) : byte[] * string list =
        let builder = PersistedAssemblyBuilder (AssemblyName name, typeof<obj>.Assembly)

        if disableRuntimeMarshalling then
            builder.SetCustomAttribute (attribute typeof<DisableRuntimeMarshallingAttribute> [||] [||])

        let md = builder.DefineDynamicModule name

        let refStruct (typeName : string) (fields : (string * Type) list) : Type =
            let tb =
                md.DefineType (typeName, structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

            tb.SetCustomAttribute (attribute typeof<IsByRefLikeAttribute> [||] [||])

            for fieldName, fieldType in fields do
                tb.DefineField (fieldName, fieldType, FieldAttributes.Public) |> ignore

            tb.CreateType ()

        let refInt = refStruct "RefInt" [ "X", typeof<int>.MakeByRefType () ]

        let structs =
            [
                refInt
                refStruct "RefIntAndInt" [ "X", typeof<int>.MakeByRefType () ; "Y", typeof<int> ]
                refStruct "RefString" [ "X", typeof<string>.MakeByRefType () ]
                refStruct "HoldsRefInt" [ "R", refInt ]
                refStruct "HoldsTypedReference" [ "T", coreLibType "System.TypedReference" ]
                refStruct "HoldsSpan" [ "S", (coreLibType "System.Span`1").MakeGenericType typeof<int> ]
            ]

        let ucos =
            md.DefineType ("Ucos", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

        for s in structs do
            let mb =
                ucos.DefineMethod (
                    "Direct" + s.Name,
                    MethodAttributes.Public ||| MethodAttributes.Static,
                    typeof<Void>,
                    [| s |]
                )

            mb.SetCustomAttribute (attribute typeof<UnmanagedCallersOnlyAttribute> [||] [||])
            mb.GetILGenerator().Emit OpCodes.Ret

        ucos.CreateType () |> ignore

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray (), structs |> List.map _.Name

    /// CoreCLR's `ContainsGCPointers` counts the GC series of a type's instances, and a byref field is
    /// in none (a byref-like value is never on the heap), so the facts do not count one; while
    /// `RuntimeHelpers.IsReferenceOrContainsReferences`, which `GcReferences` answers, does.
    [<Test>]
    let ``A byref field holds a reference that is not a GC pointer`` () : unit =
        let corpus =
            [
                false, byrefLikeCorpus "ByrefLikeOn" false
                true, byrefLikeCorpus "ByrefLikeOff" true
            ]

        let context = Runtime.Loader.AssemblyLoadContext ("ByrefLike", isCollectible = true)

        try
            for disabled, (image, names) in corpus do
                let assemblyName = if disabled then "ByrefLikeOff" else "ByrefLikeOn"
                let ucos = (context.LoadFromStream (new MemoryStream (image))).GetType "Ucos"

                let dumped =
                    Assembly.read loggerFactory (Some $"%s{assemblyName}.dll") (new MemoryStream (image))

                let mutable state = baseState.Force().WithLoadedAssembly dumped

                for structName in names do
                    let methodName = "Direct" + structName
                    let hostRequired = refused (ucos.GetMethod methodName)

                    let parameter =
                        dumped.Methods.Values
                        |> Seq.filter (fun m -> m.Name = methodName)
                        |> Seq.exactlyOne
                        |> fun m -> List.exactlyOne m.Signature.ParameterTypes

                    let next, handle =
                        TypeSystemState.concretizeType
                            loggerFactory
                            HostImage.runtimeDirs
                            bct
                            state
                            dumped.DefinitionFullName
                            ImmutableArray.Empty
                            ImmutableArray.Empty
                            parameter
                        |> BindingResult.bound

                    let next, facts =
                        LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct next handle
                        |> BindingResult.bound

                    let next, holdsReferences =
                        GcReferences.containsReferences loggerFactory HostImage.runtimeDirs bct next handle
                        |> BindingResult.bound

                    state <- next

                    let facts =
                        facts
                        |> Option.defaultWith (fun () -> failwith $"%s{structName} is not a value type to LayoutFacts")

                    if marshalingRequired (not disabled) false facts <> hostRequired then
                        failwith
                            $"%s{structName}, runtime marshalling disabled %b{disabled}: host refuses %b{hostRequired}, facts %A{facts}"

                    // With runtime marshalling off, CoreCLR compiles every one: none counts as holding
                    // GC pointers. With it on, a byref field is not blittable.
                    hostRequired |> shouldEqual (not disabled)
                    facts.ContainsGcPointers |> shouldEqual false
                    holdsReferences |> shouldEqual true
        finally
            context.Unload ()

    /// Structs holding CoreLib's `RuntimeArgumentHandle`, with `[MarshalAs(UnmanagedType.Struct)]`
    /// (`Marked`) and without (`Unmarked`), each with an `[UnmanagedCallersOnly]` method `Direct<name>`
    /// taking it, with runtime marshalling on. The handle is byref-like, so they are too.
    let private handleCorpus : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "HandleFields", typeof<obj>.Assembly)

        let md = builder.DefineDynamicModule "HandleFields"
        let handle = coreLibType "System.RuntimeArgumentHandle"

        let ucos =
            md.DefineType ("Ucos", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

        for name, marshalAs in [ "Marked", Some UnmanagedType.Struct ; "Unmarked", None ] do
            let tb =
                md.DefineType (name, structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

            tb.SetCustomAttribute (attribute typeof<IsByRefLikeAttribute> [||] [||])
            let fb = tb.DefineField ("H", handle, FieldAttributes.Public)

            match marshalAs with
            | None -> ()
            | Some u ->
                fb.SetCustomAttribute (attribute typeof<MarshalAsAttribute> [| typeof<UnmanagedType> |] [| box u |])

            let s = tb.CreateType ()

            let mb =
                ucos.DefineMethod (
                    "Direct" + name,
                    MethodAttributes.Public ||| MethodAttributes.Static,
                    typeof<Void>,
                    [| s |]
                )

            mb.SetCustomAttribute (attribute typeof<UnmanagedCallersOnlyAttribute> [||] [||])
            mb.GetILGenerator().Emit OpCodes.Ret

        ucos.CreateType () |> ignore

        use stream = new MemoryStream ()
        builder.Save stream
        stream.ToArray ()

    /// PawPrint's facts of the type the one parameter of `dumped`'s method `methodName` names.
    let private parameterFacts
        (state : TypeSystemState)
        (dumped : DumpedAssembly)
        (methodName : string)
        : TypeSystemState * ValueTypeLayoutFacts
        =
        let parameter =
            dumped.Methods.Values
            |> Seq.filter (fun m -> m.Name = methodName)
            |> Seq.exactlyOne
            |> fun m -> List.exactlyOne m.Signature.ParameterTypes

        let state, handle =
            TypeSystemState.concretizeType
                loggerFactory
                HostImage.runtimeDirs
                bct
                state
                dumped.DefinitionFullName
                ImmutableArray.Empty
                ImmutableArray.Empty
                parameter
            |> BindingResult.bound

        let state, facts =
            LayoutFacts.ofValueType loggerFactory HostImage.runtimeDirs bct state handle
            |> BindingResult.bound

        match facts with
        | Some facts -> state, facts
        | None -> failwith $"LayoutFacts says the parameter of %s{methodName} is not a value type"

    /// .NET 10's `CheckForSystemTypes` gives CoreLib's `RuntimeArgumentHandle` the element type of a
    /// native integer, so `[MarshalAs(UnmanagedType.Struct)]` on a field of it asks for marshalling a
    /// native integer does not have, and the field is not blittable. .NET 11's does not, and the
    /// handle is a struct of one `IntPtr`, which the attribute asks nothing more of.
    [<Test>]
    let ``A runtime handle field is judged as the runtime under test judges it`` () : unit =
        let context =
            Runtime.Loader.AssemblyLoadContext ("HandleFields", isCollectible = true)

        try
            let ucos = (context.LoadFromStream (new MemoryStream (handleCorpus))).GetType "Ucos"

            let dumped =
                Assembly.read loggerFactory (Some "HandleFields.dll") (new MemoryStream (handleCorpus))

            let mutable state = baseState.Force().WithLoadedAssembly dumped

            let answers =
                [ "Marked" ; "Unmarked" ]
                |> List.map (fun name ->
                    let methodName = "Direct" + name
                    let hostRequired = refused (ucos.GetMethod methodName)
                    let next, facts = parameterFacts state dumped methodName
                    state <- next

                    if marshalingRequired true false facts <> hostRequired then
                        failwith $"%s{name}: the host refuses %b{hostRequired}, but the facts are %A{facts}"

                    name, hostRequired
                )

            // The host draws the line the comparison above needs drawn on the runtime under test.
            answers
            |> shouldEqual [ "Marked", Environment.Version.Major < 11 ; "Unmarked", false ]
        finally
            context.Unload ()

    /// An assembly `MissingProvider` declaring the struct `GoneStruct` and the class `GoneClass`, and
    /// an assembly `MissingClient` whose sequential structs hold a pointer to, or an array of, the
    /// struct, or a reference to, or an array of, the class, each with an `[UnmanagedCallersOnly]`
    /// method `Direct<name>` taking it, with runtime marshalling on.
    let private missingProviderClient () : byte[] * string list =
        let provider =
            let builder =
                PersistedAssemblyBuilder (AssemblyName "MissingProvider", typeof<obj>.Assembly)

            let md = builder.DefineDynamicModule "MissingProvider"

            let gone =
                md.DefineType ("GoneStruct", structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

            gone.DefineField ("X", typeof<int>, FieldAttributes.Public) |> ignore
            gone.CreateType () |> ignore
            (md.DefineType ("GoneClass", TypeAttributes.Public)).CreateType () |> ignore
            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray ()

        let context =
            Runtime.Loader.AssemblyLoadContext ("MissingProvider", isCollectible = true)

        try
            let provider = context.LoadFromStream (new MemoryStream (provider))
            let goneStruct = provider.GetType "GoneStruct"
            let goneClass = provider.GetType "GoneClass"

            let builder =
                PersistedAssemblyBuilder (AssemblyName "MissingClient", typeof<obj>.Assembly)

            let md = builder.DefineDynamicModule "MissingClient"

            let ucos =
                md.DefineType ("Ucos", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

            let holders =
                [
                    "HoldsGonePointer", goneStruct.MakePointerType ()
                    "HoldsGoneStructArray", goneStruct.MakeArrayType ()
                    "HoldsGoneClass", goneClass
                    "HoldsGoneClassArray", goneClass.MakeArrayType ()
                ]

            for name, fieldType in holders do
                let tb =
                    md.DefineType (name, structAttributes Layout.Sequential CharSetChoice.Ansi, typeof<ValueType>)

                tb.DefineField ("F", fieldType, FieldAttributes.Public) |> ignore
                let s = tb.CreateType ()

                let mb =
                    ucos.DefineMethod (
                        "Direct" + name,
                        MethodAttributes.Public ||| MethodAttributes.Static,
                        typeof<Void>,
                        [| s |]
                    )

                mb.SetCustomAttribute (attribute typeof<UnmanagedCallersOnlyAttribute> [||] [||])
                mb.GetILGenerator().Emit OpCodes.Ret

            ucos.CreateType () |> ignore
            use stream = new MemoryStream ()
            builder.Save stream
            stream.ToArray (), List.map fst holders
        finally
            context.Unload ()

    /// CoreCLR places a field of pointer, array or class type by its element type alone, loading
    /// nothing the field names (`GetNestedFieldFlags`), so a struct holding a pointer to a type of an
    /// absent assembly, or a reference to one, loads, and is judged by that layout. Neither the host
    /// nor PawPrint has `MissingProvider` here.
    [<Test>]
    let ``A pointer or reference field naming a type of a missing assembly is laid out without it`` () : unit =
        let image, names = missingProviderClient ()

        let context =
            Runtime.Loader.AssemblyLoadContext ("MissingClient", isCollectible = true)

        try
            let ucos = (context.LoadFromStream (new MemoryStream (image))).GetType "Ucos"

            let dumped =
                Assembly.read loggerFactory (Some "MissingClient.dll") (new MemoryStream (image))

            let mutable state = baseState.Force().WithLoadedAssembly dumped

            let answers =
                names
                |> List.map (fun name ->
                    let methodName = "Direct" + name
                    let hostRequired = refused (ucos.GetMethod methodName)
                    let next, facts = parameterFacts state dumped methodName
                    state <- next

                    if marshalingRequired true false facts <> hostRequired then
                        failwith $"%s{name}: the host refuses %b{hostRequired}, but the facts are %A{facts}"

                    name, hostRequired
                )

            answers
            |> shouldEqual
                [
                    "HoldsGonePointer", false
                    "HoldsGoneStructArray", true
                    "HoldsGoneClass", true
                    "HoldsGoneClassArray", true
                ]
        finally
            context.Unload ()
