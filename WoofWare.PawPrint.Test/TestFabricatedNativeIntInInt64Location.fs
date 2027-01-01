namespace WoofWare.PawPrint.Test

open System
open System.Reflection
open System.Reflection.Emit
open NUnit.Framework

/// A native int stored to an int64 location with no `conv.i8` in between, against the real runtime.
///
/// On a 64-bit target CoreCLR's JIT gives the two one type, so it accepts the store, and what is
/// loaded afterwards is an int64. C# always emits the conversion, so only hand-written IL gets here.
/// Each `Through` method stores to one kind of location, loads the value back, and adds an int64 to
/// it, which IL does not allow of a native int.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedNativeIntInInt64Location =

    let private fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "Locations", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "Locations"

        let locations =
            modul.DefineType ("Locations", TypeAttributes.Public ||| TypeAttributes.Class, typeof<obj>)

        locations.DefineDefaultConstructor MethodAttributes.Public
        |> ignore<ConstructorBuilder>

        let staticField =
            locations.DefineField ("Static", typeof<int64>, FieldAttributes.Public ||| FieldAttributes.Static)

        let instanceField =
            locations.DefineField ("Instance", typeof<int64>, FieldAttributes.Public)

        let define (name : string) (parameters : Type list) (emit : ILGenerator -> unit) : MethodBuilder =
            let method =
                locations.DefineMethod (
                    name,
                    MethodAttributes.Public ||| MethodAttributes.Static,
                    typeof<int64>,
                    List.toArray parameters
                )

            let il = method.GetILGenerator ()
            emit il
            il.Emit OpCodes.Ret
            method

        let addOne (il : ILGenerator) : unit =
            il.Emit (OpCodes.Ldc_I8, 1L)
            il.Emit OpCodes.Add

        let native = typeof<nativeint>

        define
            "ThroughLocal"
            [ native ]
            (fun il ->
                let local = il.DeclareLocal typeof<int64>
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Stloc, local)
                il.Emit (OpCodes.Ldloc, local)
                addOne il
            )
        |> ignore<MethodBuilder>

        define
            "ThroughArgument"
            [ native ; typeof<int64> ]
            (fun il ->
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Starg_S, 1uy)
                il.Emit OpCodes.Ldarg_1
                addOne il
            )
        |> ignore<MethodBuilder>

        define
            "ThroughStaticField"
            [ native ]
            (fun il ->
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Stsfld, staticField)
                il.Emit (OpCodes.Ldsfld, staticField)
                addOne il
            )
        |> ignore<MethodBuilder>

        define
            "ThroughInstanceField"
            [ native ; locations ]
            (fun il ->
                il.Emit OpCodes.Ldarg_1
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Stfld, instanceField)
                il.Emit OpCodes.Ldarg_1
                il.Emit (OpCodes.Ldfld, instanceField)
                addOne il
            )
        |> ignore<MethodBuilder>

        define
            "ThroughStind"
            [ native ]
            (fun il ->
                let local = il.DeclareLocal typeof<int64>
                il.Emit (OpCodes.Ldloca, local)
                il.Emit OpCodes.Ldarg_0
                il.Emit OpCodes.Stind_I8
                il.Emit (OpCodes.Ldloc, local)
                addOne il
            )
        |> ignore<MethodBuilder>

        let returned = define "Returned" [ native ] (fun il -> il.Emit OpCodes.Ldarg_0)

        define
            "ThroughReturn"
            [ native ]
            (fun il ->
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Call, returned)
                addOne il
            )
        |> ignore<MethodBuilder>

        // From an int64 local back to a native int, by way of a local and of the return.
        let nativeReturning (name : string) (emit : ILGenerator -> unit) : unit =
            let il =
                locations
                    .DefineMethod(name, MethodAttributes.Public ||| MethodAttributes.Static, native, [| native |])
                    .GetILGenerator ()

            let wide = il.DeclareLocal typeof<int64>
            il.Emit OpCodes.Ldarg_0
            il.Emit (OpCodes.Stloc, wide)
            il.Emit (OpCodes.Ldloc, wide)
            emit il
            il.Emit OpCodes.Ret

        nativeReturning "BackThroughReturn" ignore<ILGenerator>

        nativeReturning
            "BackThroughLocal"
            (fun il ->
                let narrow = il.DeclareLocal native
                il.Emit (OpCodes.Stloc, narrow)
                il.Emit (OpCodes.Ldloc, narrow)
            )

        // The address of a local, kept in an int64 local and then in a pointer local, with no
        // conversion at either store.
        define
            "ReadThroughStoredPointer"
            [ typeof<int64> ]
            (fun il ->
                let target = il.DeclareLocal typeof<int64>
                let address = il.DeclareLocal typeof<int64>
                let pointer = il.DeclareLocal (typeof<int64>.MakePointerType ())
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Stloc, target)
                il.Emit (OpCodes.Ldloca, target)
                il.Emit OpCodes.Conv_U
                il.Emit (OpCodes.Stloc, address)
                il.Emit (OpCodes.Ldloc, address)
                il.Emit (OpCodes.Stloc, pointer)
                il.Emit (OpCodes.Ldloc, pointer)
                il.Emit OpCodes.Ldind_I8
            )
        |> ignore<MethodBuilder>

        // The address of a local, kept in an int64 local, still reaches what it points to.
        define
            "ReadThroughStoredAddress"
            [ typeof<int64> ]
            (fun il ->
                let target = il.DeclareLocal typeof<int64>
                let address = il.DeclareLocal typeof<int64>
                il.Emit OpCodes.Ldarg_0
                il.Emit (OpCodes.Stloc, target)
                il.Emit (OpCodes.Ldloca, target)
                il.Emit OpCodes.Conv_U
                il.Emit (OpCodes.Stloc, address)
                il.Emit (OpCodes.Ldloc, address)
                il.Emit OpCodes.Conv_U
                il.Emit OpCodes.Ldind_I8
            )
        |> ignore<MethodBuilder>

        locations.CreateType () |> ignore<Type>
        use image = new IO.MemoryStream ()
        builder.Save image
        image.ToArray ()

    let private driver =
        """
public static class Driver
{
    public static int Main()
    {
        long[] values = { 0L, 41L, -1L, -42L, 0x1_0000_0000L, long.MaxValue - 1, long.MinValue };

        foreach (long value in values)
        {
            nint native = (nint)value;
            long expected = value + 1;

            if (Locations.ThroughLocal(native) != expected) return 1;
            if (Locations.ThroughArgument(native, 0L) != expected) return 2;
            if (Locations.ThroughStaticField(native) != expected) return 3;
            if (Locations.ThroughInstanceField(native, new Locations()) != expected) return 4;
            if (Locations.ThroughStind(native) != expected) return 5;
            if (Locations.ThroughReturn(native) != expected) return 6;
            if (Locations.ReadThroughStoredAddress(value) != value) return 7;
            if (Locations.ReadThroughStoredPointer(value) != value) return 8;
            if (Locations.BackThroughReturn(native) != native) return 9;
            if (Locations.BackThroughLocal(native) != native) return 10;
        }

        return 0;
    }
}
"""

    [<Test>]
    let ``a native int stored to an int64 location is loaded as an int64`` () : unit =
        FabricatedGuest.run "Locations" (fabricate ()) "LocationsDriver" driver 0
