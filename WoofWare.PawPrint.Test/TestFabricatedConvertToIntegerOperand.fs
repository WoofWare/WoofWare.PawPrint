namespace WoofWare.PawPrint.Test

open System
open System.Reflection
open System.Reflection.Emit
open NUnit.Framework
open WoofWare.PawPrint

/// A direct call to `double.ConvertToInteger<T>` whose operand is a float32, which only
/// hand-written IL passes: C# and F# widen it first. The JIT converts the operand as the stack holds
/// it, and a float32 widens to a double exactly, so the answer is the same with or without the
/// widening, and is the runtime's unchecked conversion to `T` either way.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedConvertToIntegerOperand =

    let private convertToInteger (target : Type) : MethodInfo =
        typeof<float>.GetMethod("ConvertToInteger", BindingFlags.Public ||| BindingFlags.Static).MakeGenericMethod
            target

    /// `(name, target, widens)`: `widens` puts a `conv.r8` before the call.
    let private methods : (string * Type * bool) list =
        [
            "ByteOfFloat32", typeof<byte>, false
            "ByteOfWidenedFloat32", typeof<byte>, true
            "SByteOfFloat32", typeof<sbyte>, false
            "SByteOfWidenedFloat32", typeof<sbyte>, true
            "IntOfFloat32", typeof<int>, false
        ]

    /// The operand both forms convert.
    let private operand : float32 = 300.0f

    let private fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "Float32Operand", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "Float32Operand"

        let owner =
            modul.DefineType (
                "Float32Operand",
                TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed
            )

        for name, target, widens in methods do
            let il =
                owner
                    .DefineMethod(name, MethodAttributes.Public ||| MethodAttributes.Static, target, Type.EmptyTypes)
                    .GetILGenerator ()

            il.Emit (OpCodes.Ldc_R4, operand)

            if widens then
                il.Emit OpCodes.Conv_R8

            il.Emit (OpCodes.Call, convertToInteger target)
            il.Emit OpCodes.Ret

        owner.CreateType () |> ignore<Type>
        use image = new IO.MemoryStream ()
        builder.Save image
        image.ToArray ()

    [<Test>]
    let ``a float32 operand converts as its widening does`` () : unit =
        let narrow = NarrowFloatConversion.ofRuntime (FrameworkUnderTest.runtime ())

        let expected (result : PrimitiveInteger) : string =
            TestConvertToIntegerNative.literal
                result
                (TestFloatToInteger.referenceConvertToInteger narrow result (float operand))

        let checks =
            [
                for name, _, _ in methods do
                    let result =
                        if name.StartsWith "Byte" then PrimitiveInteger.Byte
                        elif name.StartsWith "SByte" then PrimitiveInteger.SByte
                        else PrimitiveInteger.Int32

                    $"        if (Float32Operand.%s{name}() != %s{expected result}) return 1;"
            ]
            |> String.concat "\n"

        let driver =
            $"""
public static class Driver
{{
    public static int Main()
    {{
%s{checks}
        return 0;
    }}
}}
"""

        FabricatedGuest.run "Float32Operand" (fabricate ()) "Float32OperandDriver" driver 0
