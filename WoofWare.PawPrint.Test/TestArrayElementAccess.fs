namespace WoofWare.PawPrint.Test

open System
open System.Collections.Immutable
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// `ArrayElementAccess`, called directly for what a guest cannot see, or can see only by
/// corrupting its heap: the type of cell a store leaves behind, the identity a pointer keeps, and
/// the accesses refused. `TestFabricatedElementAccessWidth` holds its answers against the real
/// runtime.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestArrayElementAccess =

    let private corelib : DumpedAssembly = ThreadFixtures.corelib

    let private baseClassTypes : BaseClassTypes<DumpedAssembly> =
        BaseClassTypes.ofCorelib corelib

    let private concreteTypes : AllConcreteTypes =
        let loaded =
            LoadedAssemblies.ofAssemblies (NativeRuntimeMachine.ofCoreLib corelib) [ corelib ]

        Corelib.concretizeAll loaded baseClassTypes AllConcreteTypes.Empty

    let private handleOf (ty : TypeInfo<_, _>) : ConcreteTypeHandle =
        AllConcreteTypes.getRequiredNonGenericHandle concreteTypes ty

    let private state () : IlMachineState =
        let _, loggerFactory = LoggerFactory.makeTest ()

        let initial =
            IlMachineState.initial loggerFactory ImmutableArray.Empty HostImage.nativeRuntime corelib

        { initial with
            TypeSystem =
                { initial.TypeSystem with
                    ConcreteTypes = concreteTypes
                }
        }

    let private numeric (n : CliNumericType) : CliType = CliType.Numeric n

    let private int64Zero : CliType =
        numeric (CliNumericType.Int64 (Int64Source.Verbatim 0L))

    let private nativeIntZero : CliType =
        numeric (CliNumericType.NativeInt (NativeIntSource.Verbatim 0L))

    let private int32Zero : CliType = numeric (CliNumericType.Int32 0)

    let private primitives : ConcreteTypeHandle list =
        [
            baseClassTypes.Boolean
            baseClassTypes.SByte
            baseClassTypes.Byte
            baseClassTypes.Int16
            baseClassTypes.UInt16
            baseClassTypes.Char
            baseClassTypes.Int32
            baseClassTypes.UInt32
            baseClassTypes.Int64
            baseClassTypes.UInt64
            baseClassTypes.IntPtr
            baseClassTypes.UIntPtr
            baseClassTypes.Single
            baseClassTypes.Double
        ]
        |> List.map handleOf

    /// An array of `length` zeros of `element`, with the zero.
    let private arrayOf (element : ConcreteTypeHandle) (length : int) : CliType * ManagedHeapAddress * IlMachineState =
        let zero, state =
            IlMachineState.cliTypeZeroOfHandle (state ()) baseClassTypes element

        let arr, state =
            IlMachineState.allocateArray (ConcreteTypeHandle.OneDimArrayZero element) (fun () -> zero) length state

        zero, arr, state

    let private bytesOf (length : int) (arr : ManagedHeapAddress) (state : IlMachineState) : byte[] =
        Array.init length (fun i -> CliType.ToBytes (IlMachineState.getArrayValue arr i state))
        |> Array.concat

    let private refusedWith (message : string) (act : unit -> unit) : unit =
        let ex = Assert.Throws<Exception> (fun () -> act ())
        ex.Message |> shouldContainText message

    [<Test>]
    let ``a store changes the bytes at its own stride and leaves every element its declared type`` () : unit =
        // Long enough that the widest access fits an array of the narrowest element.
        let length = 8

        for element in primitives do
            let zero, arr, state = arrayOf element length
            let dataLength = length * CliType.sizeOf zero

            for accessed in primitives do
                let accessedZero, state =
                    IlMachineState.cliTypeZeroOfHandle state baseClassTypes accessed

                let size = CliType.sizeOf accessedZero
                // No byte is 0x7f or 0xff, so no float these spell is a NaN; the sign bit is set.
                let payload = Array.init size (fun i -> byte<int> (0x81 + 17 * i))

                let accessible = min length (dataLength / size)
                accessible |> shouldBeGreaterThan 0

                for index in 0 .. accessible - 1 do
                    let after =
                        ArrayElementAccess.store
                            baseClassTypes
                            "stelem"
                            accessedZero
                            arr
                            index
                            (EvalStackValue.ofCliType (CliType.ofBytesLike accessedZero payload))
                            state

                    let expected = Array.zeroCreate<byte> dataLength
                    Array.blit payload 0 expected (index * size) size
                    bytesOf length arr after |> shouldEqual expected

                    for i in 0 .. length - 1 do
                        IlMachineState.getArrayValue arr i after |> CliType.ZeroLike |> shouldEqual zero

                    ArrayElementAccess.load baseClassTypes "ldelem" accessedZero arr index after
                    |> CliType.ToBytes
                    |> shouldEqual payload

    [<Test>]
    let ``a handle in a native int array keeps its identity at either 8-byte integer type`` () : unit =
        let handle =
            NativeIntSource.TypeHandlePtr (RuntimeTypeHandleTarget.Closed (handleOf baseClassTypes.Int32))

        let _, arr, state = arrayOf (handleOf baseClassTypes.IntPtr) 3

        let state =
            ArrayElementAccess.store baseClassTypes "stelem" nativeIntZero arr 1 (EvalStackValue.NativeInt handle) state

        ArrayElementAccess.load baseClassTypes "ldelem" nativeIntZero arr 1 state
        |> shouldEqual (numeric (CliNumericType.NativeInt handle))

        match ArrayElementAccess.load baseClassTypes "ldelem" int64Zero arr 1 state with
        | CliType.Numeric (CliNumericType.Int64 (Int64Source.WidenedNativeInt (source, _))) ->
            source |> shouldEqual handle
        | other -> failwith $"expected the handle as an int64, got %O{other}"

        // Element 2 of four bytes is half of element 1 of eight, and half a handle has no value.
        refusedWith
            "refusing"
            (fun () ->
                ArrayElementAccess.load baseClassTypes "ldelem" int32Zero arr 2 state
                |> ignore<CliType>
            )

    [<Test>]
    let ``a pointer or handle survives a store and a load as any 8-byte integers`` () : unit =
        let int32Handle = handleOf baseClassTypes.Int32

        let types =
            ConcreteTypeHandle.Pointer int32Handle
            :: ([
                    baseClassTypes.Int64
                    baseClassTypes.UInt64
                    baseClassTypes.IntPtr
                    baseClassTypes.UIntPtr
                ]
                |> List.map handleOf)

        let _, target, _ = arrayOf int32Handle 1

        let sources =
            [
                NativeIntSource.Verbatim 42L
                NativeIntSource.Verbatim -42L
                NativeIntSource.TypeHandlePtr (RuntimeTypeHandleTarget.Closed int32Handle)
                NativeIntSource.ManagedPointer
                    {
                        Root = ByrefRoot.ArrayElement (target, 0)
                        Projections = []
                    }
            ]

        for element in types do
            let elementZero, arr, state = arrayOf element 2

            for storedAs in types do
                for loadedAs in types do
                    let storedZero, state =
                        IlMachineState.cliTypeZeroOfHandle state baseClassTypes storedAs

                    let loadedZero, state =
                        IlMachineState.cliTypeZeroOfHandle state baseClassTypes loadedAs

                    for source in sources do
                        for onStack in
                            [
                                EvalStackValue.NativeInt source
                                EvalStackValue.Int64 (Int64Source.widenedNativeInt source true)
                            ] do
                            let after =
                                ArrayElementAccess.store baseClassTypes "stelem" storedZero arr 1 onStack state

                            IlMachineState.getArrayValue arr 1 after
                            |> CliType.ZeroLike
                            |> shouldEqual elementZero

                            ArrayElementAccess.load baseClassTypes "ldelem" loadedZero arr 1 after
                            |> EvalStackValue.ofCliType
                            |> EvalStackValue.toNativeInt
                            |> shouldEqual source

    /// C# reads and writes the elements of an `int*[]` with `ldelem.i` and `stelem.i`.
    [<Test>]
    let ``a pointer array's element accessed as a native int stays a pointer`` () : unit =
        let _, target, _ = arrayOf (handleOf baseClassTypes.Int32) 1

        let _, arr, state =
            arrayOf (ConcreteTypeHandle.Pointer (handleOf baseClassTypes.Int32)) 2

        let pointer =
            {
                Root = ByrefRoot.ArrayElement (target, 0)
                Projections = []
            }

        let state =
            ArrayElementAccess.store
                baseClassTypes
                "stelem"
                nativeIntZero
                arr
                1
                (EvalStackValue.NativeInt (NativeIntSource.ManagedPointer pointer))
                state

        IlMachineState.getArrayValue arr 1 state
        |> shouldEqual (CliType.RuntimePointer (CliRuntimePointer.Managed (ManagedPointerSource.Byref pointer)))

        ArrayElementAccess.load baseClassTypes "ldelem" nativeIntZero arr 1 state
        |> shouldEqual (numeric (CliNumericType.NativeInt (NativeIntSource.ManagedPointer pointer)))

    [<Test>]
    let ``a reference is not stored among values, nor its bytes read as a number`` () : unit =
        let _, ints, state = arrayOf (handleOf baseClassTypes.Int64) 2

        for value in [ EvalStackValue.NullObjectRef ; EvalStackValue.ObjectRef ints ] do
            refusedWith
                "only one of the two is an object reference"
                (fun () ->
                    ArrayElementAccess.store baseClassTypes "stelem" (CliType.ObjectRef None) ints 0 value state
                    |> ignore<IlMachineState>
                )

        let _, objects, state = arrayOf (handleOf baseClassTypes.Object) 2

        let state =
            ArrayElementAccess.store
                baseClassTypes
                "stelem"
                (CliType.ObjectRef None)
                objects
                1
                (EvalStackValue.ObjectRef objects)
                state

        ArrayElementAccess.load baseClassTypes "ldelem" (CliType.ObjectRef None) objects 1 state
        |> shouldEqual (CliType.ObjectRef (Some objects))

        refusedWith
            "refusing"
            (fun () ->
                ArrayElementAccess.load baseClassTypes "ldelem" int64Zero objects 1 state
                |> ignore<CliType>
            )

    /// The JIT extends an int32 to 64 bits where a native int is stored through an address, returned
    /// or passed, but not where either 8-byte integer is stored to an array element.
    [<Test>]
    let ``an int32 stored as an 8-byte element is refused`` () : unit =
        let int32Handle = handleOf baseClassTypes.Int32

        for element, accessed in
            [
                handleOf baseClassTypes.Int64, handleOf baseClassTypes.IntPtr
                handleOf baseClassTypes.Int64, handleOf baseClassTypes.Int64
                handleOf baseClassTypes.IntPtr, handleOf baseClassTypes.Int64
                handleOf baseClassTypes.IntPtr, handleOf baseClassTypes.IntPtr
                ConcreteTypeHandle.Pointer int32Handle, ConcreteTypeHandle.Pointer int32Handle
            ] do
            let _, arr, state = arrayOf element 2

            let accessedZero, state =
                IlMachineState.cliTypeZeroOfHandle state baseClassTypes accessed

            for value in [ -1 ; 0 ] do
                refusedWith
                    "the upper 32 bits have no defined value"
                    (fun () ->
                        ArrayElementAccess.store
                            baseClassTypes
                            "stelem"
                            accessedZero
                            arr
                            0
                            (EvalStackValue.Int32 (Int32Source.Verbatim value))
                            state
                        |> ignore<IlMachineState>
                    )

    /// The data of a multi-dimensional array starts with its bounds, so `ldelem`, which takes any
    /// array to be a vector, would read those.
    [<Test>]
    let ``a multi-dimensional array is refused`` () : unit =
        let int32Handle = handleOf baseClassTypes.Int32

        let arr, state =
            IlMachineState.allocateArray (ConcreteTypeHandle.Array (int32Handle, 2)) (fun () -> int32Zero) 4 (state ())

        refusedWith
            "not a single-dimension zero-based array"
            (fun () ->
                ArrayElementAccess.load baseClassTypes "ldelem" int32Zero arr 0 state
                |> ignore<CliType>
            )
