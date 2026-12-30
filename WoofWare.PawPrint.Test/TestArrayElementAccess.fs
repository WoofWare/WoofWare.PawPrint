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
        let length = 4
        let mutable stores = 0

        for element in primitives do
            let zero, arr, state = arrayOf element length
            let dataLength = length * CliType.sizeOf zero

            for accessed in primitives do
                let accessedZero, state =
                    IlMachineState.cliTypeZeroOfHandle state baseClassTypes accessed

                let size = CliType.sizeOf accessedZero
                // No byte is 0x7f or 0xff, so no float these spell is a NaN; the sign bit is set.
                let payload = Array.init size (fun i -> byte<int> (0x81 + 17 * i))

                for index in 0 .. min length (dataLength / size) - 1 do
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

                    stores <- stores + 1

        // Every pair of types is reached at index 0 at least.
        stores |> shouldBeGreaterThan (primitives.Length * primitives.Length)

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
                "does not hold references"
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
