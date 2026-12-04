namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint

/// Calls whose token names a generic definition rather than an instantiation of it, so that a
/// parameter's type is one of the definition's own type variables, left unbound: a MethodDef of a
/// generic type's method (`!T` unbound), a MethodSpec over one (`!T` unbound, the method's own
/// variables bound), or a MethodDef of a generic method (`!!U` unbound). No compiler emits such a
/// token, so the image is fabricated, and the real runtime is the oracle.
///
/// CoreCLR's JIT checks each argument it imports against the parameter's type
/// (`impCheckImplicitArgumentCoercion`, importer.cpp), which it learns from `getArgType`. For an
/// unbound type variable that type is the variable itself, and `asCorInfoType` (jitinterface.cpp)
/// maps it to `CORINFO_TYPE_VAR` on .NET 10, which the JIT imports as an object reference, and to
/// `CORINFO_TYPE_UNDEF` on .NET 11, to which no argument converts. Either way a failed check is
/// `BADCODE`: the method holding the call does not compile, and its caller gets
/// `InvalidProgramException`. Only a parameter whose type is exactly the variable is read so: an
/// array of it, a byref to it or an instantiation over it is a class or byref whatever the
/// variable is, and a return type or an `ldftn` is never checked against an argument.
///
/// Every scenario is a method of `G<T>` called on a `G<int>`, so its frame binds `T` to `int`;
/// the receiver of each instance call is a `G<string>`. That frame does not bind the token's `T`
/// on either runtime (measured).
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedUnboundTypeVariableParameter =

    /// The driver's exit code when the scenario's method did not compile. Any other code below this
    /// one is what the scenario returned.
    let private invalidProgram : int = 200

    /// The call bound to a definition that still contains generic variables, and its prestub
    /// refused to run it (`IDS_EE_CODEEXECUTION_CONTAINSGENERICVAR`).
    let private notInstantiated : int = 201

    /// The real runtime crashed with a segmentation fault, which `RealRuntime` reports as an exit
    /// code of 128 + SIGSEGV. No scenario returns 139 itself.
    let private segfault : int = 139

    /// The MethodSpec's argument violates the method's constraint.
    let private verification : int = 202

    /// `callvirt` named a static method.
    let private missingMethod : int = 203

    /// The type the token names could not be loaded.
    let private typeLoad : int = 204

    /// The JIT refused the IL (`BFA_BAD_IL`).
    let private badImage : int = 205

    /// The call ran, and its null receiver was dereferenced.
    let private nullReference : int = 206

    /// What PawPrint does with a scenario on one runtime.
    [<RequireQualifiedAccess>]
    type private OnPawPrint =
        /// It agrees with the real runtime's exit code.
        | Agrees
        /// It refuses, with a message beginning with this.
        | Refuses of messagePrefix : string

    /// One call shape, with the real runtime's exit codes and PawPrint's outcome on each runtime.
    /// More than one code is allowed where the real runtime's answer depends on how the JIT
    /// compiles the call.
    type private Scenario =
        {
            /// The method of `G<T>` (or, for `onType`, of that type) the driver calls.
            Method : string
            /// The driver's call, as a C# expression of type `int`.
            Call : string
            /// Whether the driver touches `G<string>` and `G<int>` before the call, loading `G`.
            LoadsG : bool
            Net10 : int list * OnPawPrint
            Net11 : int list * OnPawPrint
        }

    let private virtualAttributes : MethodAttributes =
        MethodAttributes.Public
        ||| MethodAttributes.Virtual
        ||| MethodAttributes.HideBySig
        ||| MethodAttributes.NewSlot

    /// `int name<U>(parameters)`, or `int name(parameters)` when `generic` is false, on `owner`,
    /// reading `owner<its own parameters>::marker` and ignoring its arguments.
    let private defineReader
        (owner : TypeBuilder)
        (typeParameters : Type[])
        (marker : FieldBuilder)
        (name : string)
        (attributes : MethodAttributes)
        (generic : bool)
        (parameters : Type[])
        : MethodBuilder
        =
        let reader = owner.DefineMethod (name, attributes)

        if generic then
            reader.DefineGenericParameters [| "U" |]
            |> ignore<GenericTypeParameterBuilder[]>

        reader.SetReturnType typeof<int>
        reader.SetParameters parameters
        reader.SetImplementationFlags MethodImplAttributes.NoInlining

        let il = reader.GetILGenerator ()
        il.Emit (OpCodes.Ldsfld, TypeBuilder.GetField (owner.MakeGenericType typeParameters, marker))
        il.Emit OpCodes.Ret
        reader

    /// `T name<U>()` (or `T name()` when `generic` is false) on `owner`, returning `default(T)`.
    let private defineDefaultReturner
        (owner : TypeBuilder)
        (t : Type)
        (name : string)
        (generic : bool)
        : MethodBuilder
        =
        let returner = owner.DefineMethod (name, virtualAttributes)

        if generic then
            returner.DefineGenericParameters [| "U" |]
            |> ignore<GenericTypeParameterBuilder[]>

        returner.SetReturnType t
        returner.SetImplementationFlags MethodImplAttributes.NoInlining
        let il = returner.GetILGenerator ()
        let local = il.DeclareLocal t
        il.Emit (OpCodes.Ldloca, local)
        il.Emit (OpCodes.Initobj, t)
        il.Emit (OpCodes.Ldloc, local)
        il.Emit OpCodes.Ret
        returner

    /// `int name()` on `owner`, with a body of `emit` followed by `ret`.
    let private defineCaller
        (owner : TypeBuilder)
        (name : string)
        (attributes : MethodAttributes)
        (emit : ILGenerator -> unit)
        : unit
        =
        let caller = owner.DefineMethod (name, attributes, typeof<int>, [||])
        let il = caller.GetILGenerator ()
        emit il
        il.Emit OpCodes.Ret

    let private instanceCaller : MethodAttributes =
        MethodAttributes.Public ||| MethodAttributes.HideBySig

    /// The image: `G<T>` with every scenario's callee and caller, and the non-generic `N` with a
    /// generic method and its caller.
    let private fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "UnboundTv", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "UnboundTv"

        let g = modul.DefineType ("G", TypeAttributes.Public ||| TypeAttributes.Class)

        let typeParameters =
            g.DefineGenericParameters [| "T" |] |> Array.map (fun p -> p :> Type)

        let t = typeParameters.[0]
        let ctor = g.DefineDefaultConstructor MethodAttributes.Public

        let marker =
            g.DefineField ("Marker", typeof<int>, FieldAttributes.Public ||| FieldAttributes.Static)

        let gOfString = g.MakeGenericType [| typeof<string> |]
        let gOfT = g.MakeGenericType typeParameters

        let reader = defineReader g typeParameters marker

        let staticAttributes =
            MethodAttributes.Public
            ||| MethodAttributes.Static
            ||| MethodAttributes.HideBySig

        let lenVirtual = reader "LenVirtual" virtualAttributes true [| t |]
        let lenVirtualSpec = lenVirtual.MakeGenericMethod [| typeof<string> |]

        let lenNonVirtual = reader "LenNonVirtual" instanceCaller true [| t |]

        let lenStatic = reader "LenStatic" staticAttributes true [| t |]
        let lenArray = reader "LenArray" virtualAttributes true [| t.MakeArrayType () |]
        let lenByref = reader "LenByref" virtualAttributes true [| t.MakeByRefType () |]
        let lenInstantiation = reader "LenInstantiation" virtualAttributes true [| gOfT |]
        let pVirtual = reader "PVirtual" virtualAttributes false [| t |]
        let pStatic = reader "PStatic" staticAttributes false [| t |]
        let returnsT = defineDefaultReturner g t "ReturnsT" true

        // `G<T> ReturnsClass<U>(T)`, returning null: a result of a class type, which the JIT loads
        // before it imports the arguments.
        let returnsClass = g.DefineMethod ("ReturnsClass", virtualAttributes)

        do
            returnsClass.DefineGenericParameters [| "U" |]
            |> ignore<GenericTypeParameterBuilder[]>

            returnsClass.SetReturnType gOfT
            returnsClass.SetParameters [| t |]
            returnsClass.SetImplementationFlags MethodImplAttributes.NoInlining
            let il = returnsClass.GetILGenerator ()
            il.Emit OpCodes.Ldnull
            il.Emit OpCodes.Ret

        // `int LenConstrained<U>(T) where U : struct`.
        let lenConstrained = g.DefineMethod ("LenConstrained", virtualAttributes)

        do
            let u = lenConstrained.DefineGenericParameters [| "U" |]
            u.[0].SetGenericParameterAttributes GenericParameterAttributes.NotNullableValueTypeConstraint
            lenConstrained.SetReturnType typeof<int>
            lenConstrained.SetParameters [| t |]
            lenConstrained.SetImplementationFlags MethodImplAttributes.NoInlining
            let il = lenConstrained.GetILGenerator ()
            il.Emit (OpCodes.Ldsfld, TypeBuilder.GetField (gOfT, marker))
            il.Emit OpCodes.Ret

        let lenConstrainedSpec = lenConstrained.MakeGenericMethod [| typeof<string> |]

        // `static int LenConstrainedStatic<U>(T) where U : struct`.
        let lenConstrainedStatic = g.DefineMethod ("LenConstrainedStatic", staticAttributes)

        do
            let u = lenConstrainedStatic.DefineGenericParameters [| "U" |]
            u.[0].SetGenericParameterAttributes GenericParameterAttributes.NotNullableValueTypeConstraint
            lenConstrainedStatic.SetReturnType typeof<int>
            lenConstrainedStatic.SetParameters [| t |]
            lenConstrainedStatic.SetImplementationFlags MethodImplAttributes.NoInlining
            let il = lenConstrainedStatic.GetILGenerator ()
            il.Emit (OpCodes.Ldsfld, TypeBuilder.GetField (gOfT, marker))
            il.Emit OpCodes.Ret

        let returnsTNonGeneric = defineDefaultReturner g t "ReturnsTNonGeneric" false

        let receiver (il : ILGenerator) : unit =
            il.Emit (OpCodes.Newobj, TypeBuilder.GetConstructor (gOfString, ctor))

        let str (il : ILGenerator) : unit = il.Emit (OpCodes.Ldstr, "x")
        let int32 (il : ILGenerator) : unit = il.Emit (OpCodes.Ldc_I4, 5)

        let spec (callee : MethodBuilder) : MethodInfo =
            callee.MakeGenericMethod [| typeof<string> |]

        let caller (name : string) (emit : ILGenerator -> unit) : unit = defineCaller g name instanceCaller emit

        caller
            "VirtualString"
            (fun il ->
                receiver il
                str il
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        caller
            "VirtualInt"
            (fun il ->
                receiver il
                int32 il
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        caller
            "TypeHandleArgument"
            (fun il ->
                receiver il
                il.Emit (OpCodes.Ldtoken, typeof<string>)
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        caller
            "ValueTypeInstantiation"
            (fun il ->
                receiver il
                str il
                il.Emit (OpCodes.Callvirt, lenVirtual.MakeGenericMethod [| typeof<Guid> |])
            )

        // A string local read through its address as a `RuntimeTypeHandle`: a value type in IL,
        // whose single reference field the read fills with the string.
        caller
            "ReinterpretedHandleArgument"
            (fun il ->
                let local = il.DeclareLocal typeof<string>
                str il
                il.Emit (OpCodes.Stloc, local)
                receiver il
                il.Emit (OpCodes.Ldloca, local)
                il.Emit (OpCodes.Ldobj, typeof<RuntimeTypeHandle>)
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        // `ldind.ref` through a byref local's address: an object reference in IL, read from storage
        // that holds a (null) byref.
        caller
            "IndirectReferenceArgument"
            (fun il ->
                let local = il.DeclareLocal (typeof<int>.MakeByRefType ())
                receiver il
                il.Emit (OpCodes.Ldloca, local)
                il.Emit OpCodes.Ldind_Ref
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        caller
            "StaticConstrainedCallvirt"
            (fun il ->
                str il
                il.Emit (OpCodes.Callvirt, spec lenConstrainedStatic)
            )

        // The result of a call whose result is an unbound `T` (imported as that variable) passed to
        // a parameter that is one: the types are equal, so the check passes.
        caller
            "UnboundResultArgument"
            (fun il ->
                receiver il
                il.Emit (OpCodes.Callvirt, spec returnsT)
                il.Emit (OpCodes.Call, spec lenStatic)
            )

        caller
            "ObjectArgument"
            (fun il ->
                receiver il
                il.Emit (OpCodes.Newobj, typeof<obj>.GetConstructor [||])
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        caller
            "ArrayArgument"
            (fun il ->
                receiver il
                il.Emit OpCodes.Ldc_I4_0
                il.Emit (OpCodes.Newarr, typeof<obj>)
                il.Emit (OpCodes.Callvirt, spec lenVirtual)
            )

        caller
            "ClassResult"
            (fun il ->
                receiver il
                str il
                il.Emit (OpCodes.Callvirt, spec returnsClass)
                il.Emit OpCodes.Pop
                il.Emit (OpCodes.Ldc_I4, 14)
            )

        caller
            "ConstrainedNullReceiver"
            (fun il ->
                il.Emit OpCodes.Ldnull
                str il
                il.Emit (OpCodes.Callvirt, spec lenConstrained)
            )

        caller
            "ConstrainedString"
            (fun il ->
                receiver il
                str il
                il.Emit (OpCodes.Callvirt, spec lenConstrained)
            )

        caller
            "NonVirtualString"
            (fun il ->
                receiver il
                str il
                il.Emit (OpCodes.Callvirt, spec lenNonVirtual)
            )

        caller
            "NonVirtualInt"
            (fun il ->
                receiver il
                int32 il
                il.Emit (OpCodes.Callvirt, spec lenNonVirtual)
            )

        caller
            "StaticString"
            (fun il ->
                str il
                il.Emit (OpCodes.Call, spec lenStatic)
            )

        caller
            "BareStaticString"
            (fun il ->
                str il
                il.Emit (OpCodes.Call, pStatic)
            )

        caller
            "BareVirtualString"
            (fun il ->
                receiver il
                str il
                il.Emit (OpCodes.Callvirt, pVirtual)
            )

        caller
            "BareVirtualReturnsT"
            (fun il ->
                receiver il
                il.Emit (OpCodes.Callvirt, returnsTNonGeneric)
                il.Emit OpCodes.Pop
                il.Emit (OpCodes.Ldc_I4, 12)
            )

        caller
            "ArrayParameter"
            (fun il ->
                receiver il
                il.Emit OpCodes.Ldnull
                il.Emit (OpCodes.Callvirt, spec lenArray)
            )

        caller
            "ByrefParameter"
            (fun il ->
                receiver il
                il.Emit OpCodes.Ldc_I4_0
                il.Emit OpCodes.Conv_I
                il.Emit (OpCodes.Callvirt, spec lenByref)
            )

        caller
            "InstantiationParameter"
            (fun il ->
                receiver il
                il.Emit OpCodes.Ldnull
                il.Emit (OpCodes.Callvirt, spec lenInstantiation)
            )

        caller
            "ReturnsTypeVariable"
            (fun il ->
                receiver il
                il.Emit (OpCodes.Callvirt, spec returnsT)
                il.Emit OpCodes.Pop
                il.Emit (OpCodes.Ldc_I4, 11)
            )

        caller
            "LoadsPointer"
            (fun il ->
                il.Emit (OpCodes.Ldftn, pStatic)
                il.Emit OpCodes.Pop
                il.Emit (OpCodes.Ldc_I4, 13)
            )

        g.CreateType () |> ignore<Type>

        let n =
            modul.DefineType (
                "N",
                TypeAttributes.Public
                ||| TypeAttributes.Class
                ||| TypeAttributes.Abstract
                ||| TypeAttributes.Sealed
            )

        let m = n.DefineMethod ("M", staticAttributes)

        let mParameters =
            m.DefineGenericParameters [| "U" |] |> Array.map (fun p -> p :> Type)

        m.SetReturnType typeof<int>
        m.SetParameters [| mParameters.[0] |]
        m.SetImplementationFlags MethodImplAttributes.NoInlining

        do
            let il = m.GetILGenerator ()
            il.Emit (OpCodes.Ldc_I4, 21)
            il.Emit OpCodes.Ret

        defineCaller
            n
            "GenericMethodString"
            staticAttributes
            (fun il ->
                str il
                il.Emit (OpCodes.Call, m)
            )

        defineCaller
            n
            "StaticCallvirtString"
            staticAttributes
            (fun il ->
                str il
                il.Emit (OpCodes.Callvirt, m)
            )

        n.CreateType () |> ignore<Type>

        let i =
            modul.DefineType ("I", TypeAttributes.Public ||| TypeAttributes.Interface ||| TypeAttributes.Abstract)

        let iParameters =
            i.DefineGenericParameters [| "T" |] |> Array.map (fun p -> p :> Type)

        let iLen =
            i.DefineMethod (
                "Len",
                MethodAttributes.Public
                ||| MethodAttributes.Virtual
                ||| MethodAttributes.Abstract
                ||| MethodAttributes.HideBySig
                ||| MethodAttributes.NewSlot
            )

        iLen.DefineGenericParameters [| "U" |] |> ignore<GenericTypeParameterBuilder[]>
        iLen.SetReturnType typeof<int>
        iLen.SetParameters [| iParameters.[0] |]

        // A static method of `I<T>` itself, so that its caller has loaded the interface.
        defineCaller
            i
            "SelfNullReceiverString"
            staticAttributes
            (fun il ->
                il.Emit OpCodes.Ldnull
                str il
                il.Emit (OpCodes.Callvirt, iLen.MakeGenericMethod [| typeof<string> |])
            )

        i.CreateType () |> ignore<Type>

        // `name<T>` with `int Len<U>(T)` (abstract, and final when `final`) and a static caller of its
        // own, as for `I`.
        let selfCallingInterface (name : string) (typeAttributes : TypeAttributes) (final : bool) : unit =
            let face =
                modul.DefineType (
                    name,
                    TypeAttributes.Public
                    ||| TypeAttributes.Interface
                    ||| TypeAttributes.Abstract
                    ||| typeAttributes
                )

            let faceParameters =
                face.DefineGenericParameters [| "T" |] |> Array.map (fun p -> p :> Type)

            let faceLen =
                face.DefineMethod (
                    "Len",
                    MethodAttributes.Public
                    ||| MethodAttributes.Virtual
                    ||| MethodAttributes.Abstract
                    ||| MethodAttributes.HideBySig
                    ||| MethodAttributes.NewSlot
                    ||| (if final then
                             MethodAttributes.Final
                         else
                             enum<MethodAttributes> 0)
                )

            faceLen.DefineGenericParameters [| "U" |]
            |> ignore<GenericTypeParameterBuilder[]>

            faceLen.SetReturnType typeof<int>
            faceLen.SetParameters [| faceParameters.[0] |]

            defineCaller
                face
                "SelfNullReceiverString"
                staticAttributes
                (fun il ->
                    il.Emit OpCodes.Ldnull
                    str il
                    il.Emit (OpCodes.Callvirt, faceLen.MakeGenericMethod [| typeof<string> |])
                )

            face.CreateType () |> ignore<Type>

        selfCallingInterface "SealedI" TypeAttributes.Sealed false
        selfCallingInterface "FinalI" (enum<TypeAttributes> 0) true

        // `A<T>`, abstract and sealed, with an abstract `int M(T)` that nothing can override, and a
        // static caller of its own.
        let a =
            modul.DefineType (
                "A",
                TypeAttributes.Public
                ||| TypeAttributes.Class
                ||| TypeAttributes.Abstract
                ||| TypeAttributes.Sealed
            )

        let aParameters =
            a.DefineGenericParameters [| "T" |] |> Array.map (fun p -> p :> Type)

        let aM =
            a.DefineMethod (
                "M",
                MethodAttributes.Public
                ||| MethodAttributes.Virtual
                ||| MethodAttributes.Abstract
                ||| MethodAttributes.HideBySig
                ||| MethodAttributes.NewSlot,
                typeof<int>,
                [| aParameters.[0] |]
            )

        defineCaller
            a
            "NullReceiverString"
            staticAttributes
            (fun il ->
                il.Emit OpCodes.Ldnull
                str il
                il.Emit (OpCodes.Callvirt, aM)
            )

        a.CreateType () |> ignore<Type>

        let elsewhere =
            modul.DefineType (
                "Elsewhere",
                TypeAttributes.Public
                ||| TypeAttributes.Class
                ||| TypeAttributes.Abstract
                ||| TypeAttributes.Sealed
            )

        defineCaller
            elsewhere
            "ColdNullReceiverInt"
            staticAttributes
            (fun il ->
                il.Emit OpCodes.Ldnull
                il.Emit (OpCodes.Ldc_I4, 5)
                il.Emit (OpCodes.Callvirt, lenVirtualSpec)
            )

        defineCaller
            elsewhere
            "ColdConstrainedString"
            staticAttributes
            (fun il ->
                il.Emit OpCodes.Ldnull
                str il
                il.Emit (OpCodes.Callvirt, lenConstrainedSpec)
            )

        elsewhere.CreateType () |> ignore<Type>

        let onInterface =
            modul.DefineType (
                "OnInterface",
                TypeAttributes.Public
                ||| TypeAttributes.Class
                ||| TypeAttributes.Abstract
                ||| TypeAttributes.Sealed
            )

        defineCaller
            onInterface
            "NullReceiverString"
            staticAttributes
            (fun il ->
                il.Emit OpCodes.Ldnull
                str il
                il.Emit (OpCodes.Callvirt, iLen.MakeGenericMethod [| typeof<string> |])
            )

        onInterface.CreateType () |> ignore<Type>

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private image : Lazy<byte[]> = lazy (fabricate ())

    let private onG (name : string) : string = $"new G<int>().%s{name}()"

    let private scenarios : Scenario list =
        let both (code : int) (onPawPrint : OnPawPrint) = [ code ], onPawPrint

        // At tier 0 the real runtime segfaults; optimised, it runs the receiver's method, which
        // returns `returned`.
        let segfaultUnlessOptimised (returned : int) (onPawPrint : OnPawPrint) = [ segfault ; returned ], onPawPrint
        let net11Refuses = both invalidProgram OnPawPrint.Agrees

        [
            // The receiver's override runs on .NET 10, with its own instantiation of `T`. Whether
            // .NET 10's JIT accepts an argument depends on its IL type, which PawPrint's evaluation
            // stack does not keep (it holds what storage held: a runtime handle as the reference it
            // wraps, an `ldind.ref` of a byref local as a pointer), so on .NET 10 PawPrint refuses
            // every call the check applies to.
            {
                Method = "VirtualString"
                Call = onG "VirtualString"
                LoadsG = true
                Net10 = both 7 (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "VirtualInt"
                Call = onG "VirtualInt"
                LoadsG = true
                Net10 = both invalidProgram (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "NonVirtualString"
                Call = onG "NonVirtualString"
                LoadsG = true
                Net10 = both notInstantiated (OnPawPrint.Refuses "TODO: callvirt of .G::LenNonVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "NonVirtualInt"
                Call = onG "NonVirtualInt"
                LoadsG = true
                Net10 = both invalidProgram (OnPawPrint.Refuses "TODO: callvirt of .G::LenNonVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "StaticString"
                Call = onG "StaticString"
                LoadsG = true
                Net10 =
                    both
                        notInstantiated
                        (OnPawPrint.Refuses
                            "TODO: call of a MethodSpecification over a MethodDef declared on generic type")
                Net11 = net11Refuses
            }
            {
                Method = "BareStaticString"
                Call = onG "BareStaticString"
                LoadsG = true
                Net10 = both notInstantiated (OnPawPrint.Refuses "TODO: call of MethodDef .G::PStatic")
                Net11 = net11Refuses
            }
            {
                Method = "BareVirtualString"
                Call = onG "BareVirtualString"
                LoadsG = true
                Net10 = segfaultUnlessOptimised 7 (OnPawPrint.Refuses "TODO: callvirt of .G::PVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "BareVirtualReturnsT"
                Call = onG "BareVirtualReturnsT"
                LoadsG = true
                Net10 =
                    segfaultUnlessOptimised 12 (OnPawPrint.Refuses "TODO: callvirt of MethodDef .G::ReturnsTNonGeneric")
                Net11 =
                    segfaultUnlessOptimised 12 (OnPawPrint.Refuses "TODO: callvirt of MethodDef .G::ReturnsTNonGeneric")
            }
            {
                Method = "GenericMethodString"
                Call = "N.GenericMethodString()"
                LoadsG = true
                Net10 = both notInstantiated (OnPawPrint.Refuses "TODO: the generic method M")
                Net11 = net11Refuses
            }
            // `RuntimeTypeHandle` is a value type, which .NET 10's JIT refuses for the variable.
            {
                Method = "TypeHandleArgument"
                Call = onG "TypeHandleArgument"
                LoadsG = true
                Net10 = both invalidProgram (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            // The JIT checks a MethodSpec's arguments against the method's constraints before it
            // imports any argument, and so does PawPrint, for constraints that mention no type
            // variable.
            {
                Method = "ConstrainedString"
                Call = onG "ConstrainedString"
                LoadsG = true
                Net10 = both verification OnPawPrint.Agrees
                Net11 = both verification OnPawPrint.Agrees
            }
            {
                Method = "ReinterpretedHandleArgument"
                Call = onG "ReinterpretedHandleArgument"
                LoadsG = true
                Net10 = both invalidProgram (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "IndirectReferenceArgument"
                Call = onG "IndirectReferenceArgument"
                LoadsG = true
                Net10 = both 7 (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            // The MethodSpec's constraint is checked before `callvirt` of a static method is
            // refused.
            {
                Method = "StaticConstrainedCallvirt"
                Call = onG "StaticConstrainedCallvirt"
                LoadsG = true
                Net10 = both verification OnPawPrint.Agrees
                Net11 = both verification OnPawPrint.Agrees
            }
            // A value of an unbound type variable passes the check, so PawPrint decides nothing for
            // a call from a method that may produce one, and refuses.
            {
                Method = "UnboundResultArgument"
                Call = onG "UnboundResultArgument"
                LoadsG = true
                Net10 =
                    both
                        notInstantiated
                        (OnPawPrint.Refuses
                            "TODO: call of a MethodSpecification over a MethodDef declared on generic type")
                Net11 =
                    both
                        notInstantiated
                        (OnPawPrint.Refuses
                            "TODO: call of a MethodSpecification over a MethodDef declared on generic type")
            }
            // `object` and an array, as references, are accepted on .NET 10; PawPrint cannot show
            // that from the stack, as for a string.
            {
                Method = "ObjectArgument"
                Call = onG "ObjectArgument"
                LoadsG = true
                Net10 = both 7 (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            {
                Method = "ArrayArgument"
                Call = onG "ArrayArgument"
                LoadsG = true
                Net10 = both 7 (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual passes")
                Net11 = net11Refuses
            }
            // A result of a class type is loaded before the arguments are imported, and PawPrint
            // decides only for signatures it can show load nothing that can fail, so it refuses.
            {
                Method = "ClassResult"
                Call = onG "ClassResult"
                LoadsG = true
                Net10 = both 14 (OnPawPrint.Refuses "TODO: callvirt of .G::ReturnsClass names, in its signature")
                Net11 =
                    both
                        invalidProgram
                        (OnPawPrint.Refuses "TODO: callvirt of .G::ReturnsClass names, in its signature")
            }
            // The constraint mentions no type variable, so PawPrint checks it first, whatever the
            // receiver.
            {
                Method = "ConstrainedNullReceiver"
                Call = onG "ConstrainedNullReceiver"
                LoadsG = true
                Net10 = both verification OnPawPrint.Agrees
                Net11 = both verification OnPawPrint.Agrees
            }
            // From a caller on another type, with nothing having loaded `G`: the JIT loads the
            // declaring type first, which PawPrint does not show succeeds, so it refuses.
            {
                Method = "ColdNullReceiverInt"
                Call = "Elsewhere.ColdNullReceiverInt()"
                LoadsG = false
                Net10 = both typeLoad (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual is declared on")
                Net11 = both typeLoad (OnPawPrint.Refuses "TODO: callvirt of .G::LenVirtual is declared on")
            }
            // So does a constraint the JIT would check next.
            {
                Method = "ColdConstrainedString"
                Call = "Elsewhere.ColdConstrainedString()"
                LoadsG = false
                Net10 = both typeLoad (OnPawPrint.Refuses "TODO: callvirt of .G::LenConstrained is declared on")
                Net11 = both typeLoad (OnPawPrint.Refuses "TODO: callvirt of .G::LenConstrained is declared on")
            }
            // A generic interface's method, from another type, with nothing having loaded the
            // interface: its load fails first (`TypeLoadException`, measured), as for a class.
            {
                Method = "NullReceiverString"
                Call = "OnInterface.NullReceiverString()"
                LoadsG = true
                Net10 = both typeLoad (OnPawPrint.Refuses "TODO: callvirt of .I::Len is declared on")
                Net11 = both typeLoad (OnPawPrint.Refuses "TODO: callvirt of .I::Len is declared on")
            }
            // From the interface itself, which is then loaded, the argument check decides.
            {
                Method = "SelfNullReceiverString"
                Call = "I<int>.SelfNullReceiverString()"
                LoadsG = true
                Net10 = both nullReference (OnPawPrint.Refuses "TODO: callvirt of .I::Len passes")
                Net11 = net11Refuses
            }
            // An interface call dispatches unless its target is not virtual: neither a sealed
            // interface nor a final method makes it direct.
            {
                Method = "SealedInterface"
                Call = "SealedI<int>.SelfNullReceiverString()"
                LoadsG = true
                Net10 = both nullReference (OnPawPrint.Refuses "TODO: callvirt of .SealedI::Len passes")
                Net11 = net11Refuses
            }
            {
                Method = "FinalInterfaceMethod"
                Call = "FinalI<int>.SelfNullReceiverString()"
                LoadsG = true
                Net10 = both nullReference (OnPawPrint.Refuses "TODO: callvirt of .FinalI::Len passes")
                Net11 = net11Refuses
            }
            // An abstract method that the call cannot dispatch is refused before any argument
            // (`BadImageFormatException`), as a `call` of one is.
            {
                Method = "AbstractSealed"
                Call = "A<int>.NullReceiverString()"
                LoadsG = true
                Net10 = both badImage (OnPawPrint.Refuses "TODO: callvirt of MethodDef .A::M")
                Net11 = both badImage (OnPawPrint.Refuses "TODO: callvirt of MethodDef .A::M")
            }
            // A value type as the MethodSpec's argument may be byref-like, which the JIT refuses as
            // an instantiation before it imports the arguments; PawPrint does not tell first, so it
            // refuses even `Guid`, which is not.
            {
                Method = "ValueTypeInstantiation"
                Call = onG "ValueTypeInstantiation"
                LoadsG = true
                Net10 =
                    both
                        7
                        (OnPawPrint.Refuses
                            "TODO: callvirt of .G::LenVirtual through a MethodSpec whose method's generic parameters carry constraints")
                Net11 =
                    both
                        invalidProgram
                        (OnPawPrint.Refuses
                            "TODO: callvirt of .G::LenVirtual through a MethodSpec whose method's generic parameters carry constraints")
            }
            // `callvirt` of a static method is refused before its arguments are imported, and
            // PawPrint refuses a bare generic method before it gets that far.
            {
                Method = "StaticCallvirtString"
                Call = "N.StaticCallvirtString()"
                LoadsG = true
                Net10 = both missingMethod (OnPawPrint.Refuses "TODO: the generic method M")
                Net11 = both missingMethod (OnPawPrint.Refuses "TODO: the generic method M")
            }
            // Parameters and results that mention `T` without being it: neither runtime checks
            // an argument against the variable.
            {
                Method = "ArrayParameter"
                Call = onG "ArrayParameter"
                LoadsG = true
                Net10 = both 7 OnPawPrint.Agrees
                Net11 = both 7 OnPawPrint.Agrees
            }
            {
                Method = "ByrefParameter"
                Call = onG "ByrefParameter"
                LoadsG = true
                Net10 = both 7 OnPawPrint.Agrees
                Net11 = both 7 OnPawPrint.Agrees
            }
            {
                Method = "InstantiationParameter"
                Call = onG "InstantiationParameter"
                LoadsG = true
                Net10 = both 7 OnPawPrint.Agrees
                Net11 = both 7 OnPawPrint.Agrees
            }
            {
                Method = "ReturnsTypeVariable"
                Call = onG "ReturnsTypeVariable"
                LoadsG = true
                Net10 = both 11 OnPawPrint.Agrees
                Net11 = both 11 OnPawPrint.Agrees
            }
            // An `ldftn` passes no argument, so the variable is never checked: the real runtime
            // makes the pointer, and PawPrint refuses the typical instantiation on both.
            {
                Method = "LoadsPointer"
                Call = onG "LoadsPointer"
                LoadsG = true
                Net10 = both 13 (OnPawPrint.Refuses "TODO: Ldftn of MethodDef .G::PStatic")
                Net11 = both 13 (OnPawPrint.Refuses "TODO: Ldftn of MethodDef .G::PStatic")
            }
        ]

    let private driverSource (scenario : Scenario) : string =
        let warmUp =
            if scenario.LoadsG then
                "        G<string>.Marker = 7;\n        G<int>.Marker = 42;"
            else
                ""

        $$"""
using System;

public static class Driver
{
    private const string NotInstantiated =
        "Could not execute the method because either the method itself or the containing type is not fully instantiated.";

    public static int Main(string[] args)
    {
{{warmUp}}

        try
        {
            return {{scenario.Call}};
        }
        catch (InvalidProgramException)
        {
            return {{invalidProgram}};
        }
        catch (InvalidOperationException e) when (e.Message == NotInstantiated)
        {
            return {{notInstantiated}};
        }
        catch (System.Security.VerificationException)
        {
            return {{verification}};
        }
        catch (MissingMethodException)
        {
            return {{missingMethod}};
        }
        catch (TypeLoadException)
        {
            return {{typeLoad}};
        }
        catch (BadImageFormatException)
        {
            return {{badImage}};
        }
        catch (NullReferenceException)
        {
            return {{nullReference}};
        }
    }
}
"""

    let private messages (e : exn) : string list =
        let rec go (e : exn) : string list =
            match e.InnerException with
            | null -> [ e.Message ]
            | inner -> e.Message :: go inner

        go e

    let private scenarioNames : string[] =
        scenarios |> List.map (fun s -> s.Method) |> Array.ofList

    [<TestCaseSource(nameof scenarioNames)>]
    let ``a call whose parameter is a type variable its token leaves unbound agrees with the real runtime``
        (method : string)
        : unit
        =
        let scenario = scenarios |> List.find (fun s -> s.Method = method)

        let allowedOnHost, onPawPrint =
            match FrameworkUnderTest.runtime () with
            | EmulatedRuntime.Net10 -> scenario.Net10
            | EmulatedRuntime.Net11 -> scenario.Net11

        let onHost, outcome =
            FabricatedGuest.runOnBoth "UnboundTv" image.Value $"UnboundTvDriver%s{method}" (driverSource scenario)

        let onHost =
            match onHost with
            | RealRuntimeResult.NormalExit code ->
                if not (List.contains code allowedOnHost) then
                    failwith $"the real runtime exited %d{code}, where %A{allowedOnHost} was expected"

                code
            | other -> failwith $"real runtime did not exit normally: %O{other}"

        match onPawPrint, outcome with
        | OnPawPrint.Agrees, FabricatedOutcome.Exited code -> code |> shouldEqual onHost
        | OnPawPrint.Agrees, FabricatedOutcome.Failed e ->
            raise (Exception ("PawPrint did not run the guest to completion", e))
        | OnPawPrint.Refuses prefix, FabricatedOutcome.Failed e ->
            match
                messages e
                |> List.tryFind (fun m -> m.StartsWith (prefix, StringComparison.Ordinal))
            with
            | Some _ -> ()
            | None -> failwith $"PawPrint failed for another reason than %s{prefix}: %A{messages e}"
        | OnPawPrint.Refuses prefix, FabricatedOutcome.Exited code ->
            failwith
                $"PawPrint ran the guest to completion with exit code %d{code}, where it should refuse (%s{prefix})"
