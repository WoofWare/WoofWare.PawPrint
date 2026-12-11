namespace WoofWare.PawPrint.Test

open System
open System.Runtime.InteropServices
open System.Reflection
open System.Reflection.Emit
open FsUnitTyped
open NUnit.Framework
open WoofWare.PawPrint
open WoofWare.PosixKernel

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

    /// A float64 into `float`'s `ConvertToInteger`, which the JIT converts unrounded (2^24 + 1
    /// stays 2^24 + 1) where the call would round it to float32 first.
    let private fabricateFloat64Operand () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "Float64Operand", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "Float64Operand"

        let owner =
            modul.DefineType (
                "Float64Operand",
                TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed
            )

        let il =
            owner
                .DefineMethod(
                    "IntOfFloat64",
                    MethodAttributes.Public ||| MethodAttributes.Static,
                    typeof<int>,
                    Type.EmptyTypes
                )
                .GetILGenerator ()

        il.Emit (OpCodes.Ldc_R8, 16777217.0)

        il.Emit (
            OpCodes.Call,
            typeof<float32>.GetMethod("ConvertToInteger", BindingFlags.Public ||| BindingFlags.Static).MakeGenericMethod
                typeof<int>
        )

        il.Emit OpCodes.Ret
        owner.CreateType () |> ignore<Type>
        use image = new IO.MemoryStream ()
        builder.Save image
        image.ToArray ()

    [<Test>]
    let ``a float64 operand to float's ConvertToInteger converts unrounded`` () : unit =
        let driver =
            """
public static class Driver
{
    public static int Main() => Float64Operand.IntOfFloat64() == 16777217 ? 0 : 1;
}
"""

        FabricatedGuest.run "Float64Operand" (fabricateFloat64Operand ()) "Float64OperandDriver" driver 0

    /// `double.ConvertToIntegerNative<int>` of each of these float32s, unwidened.
    let private nativeOperands : (string * float32) list =
        [ "InRange", 300.75f ; "TooLarge", 3e9f ; "NaN", nanf ]

    let private fabricateNative () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "Float32NativeOperand", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "Float32NativeOperand"

        let owner =
            modul.DefineType (
                "Float32NativeOperand",
                TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed
            )

        let convert =
            typeof<float>
                .GetMethod("ConvertToIntegerNative", BindingFlags.Public ||| BindingFlags.Static)
                .MakeGenericMethod
                typeof<int>

        for name, operand in nativeOperands do
            let il =
                owner
                    .DefineMethod(
                        name,
                        MethodAttributes.Public ||| MethodAttributes.Static,
                        typeof<int>,
                        Type.EmptyTypes
                    )
                    .GetILGenerator ()

            il.Emit (OpCodes.Ldc_R4, operand)
            il.Emit (OpCodes.Call, convert)
            il.Emit OpCodes.Ret

        owner.CreateType () |> ignore<Type>
        use image = new IO.MemoryStream ()
        builder.Save image
        image.ToArray ()

    /// Arm64's replacement is the ordinary cast, which converts a float32 at its own width, so as
    /// its widening: it saturates, and NaN converts to 0.
    let private nativeDriver =
        """
public static class Driver
{
    public static int Main()
    {
        if (Float32NativeOperand.InRange() != 300) return 1;
        if (Float32NativeOperand.TooLarge() != int.MaxValue) return 2;
        if (Float32NativeOperand.NaN() != 0) return 3;
        return 0;
    }
}
"""

    [<Test>]
    let ``on Arm64 a float32 operand to double's ConvertToIntegerNative converts as its widening`` () : unit =
        FabricatedGuest.runOnPawPrintOn
            SimulatedUnixPlatform.macOsArm64
            "Float32NativeOperand"
            (fabricateNative ())
            "Float32NativeOperandDriver"
            nativeDriver
        |> shouldEqual (FabricatedOutcome.Exited 0)

    /// x64's replacement for a signed `int` is the conversion instruction, given the parameter's
    /// width, which PawPrint does not model for a float32 in the register. The driver makes one
    /// call, an in-range one, so that a refusal can come from nowhere else.
    [<Test>]
    let ``on x64 a float32 operand to double's ConvertToIntegerNative<int> is refused`` () : unit =
        match
            FabricatedGuest.runOnPawPrintOn
                SimulatedUnixPlatform.linuxX64
                "Float32NativeOperand"
                (fabricateNative ())
                "Float32NativeOperandDriver"
                """
public static class Driver
{
    public static int Main() => Float32NativeOperand.InRange() == 300 ? 0 : 1;
}
"""
        with
        | FabricatedOutcome.Failed e when e.ToString().Contains "converts an operand of the other float width" -> ()
        | other -> failwith $"expected PawPrint to refuse the call, but it ended %O{other}"

    /// `float.ConvertToIntegerNative<int>` of each of these float64s, unrounded.
    let private float64NativeOperands : (string * float) list =
        [ "InRange", 16777217.0 ; "TooLarge", 3e9 ; "NaN", nan ]

    let private fabricateFloat64Native () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "Float64NativeOperand", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "Float64NativeOperand"

        let owner =
            modul.DefineType (
                "Float64NativeOperand",
                TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed
            )

        let convert =
            typeof<float32>
                .GetMethod("ConvertToIntegerNative", BindingFlags.Public ||| BindingFlags.Static)
                .MakeGenericMethod
                typeof<int>

        for name, operand in float64NativeOperands do
            let il =
                owner
                    .DefineMethod(
                        name,
                        MethodAttributes.Public ||| MethodAttributes.Static,
                        typeof<int>,
                        Type.EmptyTypes
                    )
                    .GetILGenerator ()

            il.Emit (OpCodes.Ldc_R8, operand)
            il.Emit (OpCodes.Call, convert)
            il.Emit OpCodes.Ret

        // The same call as `InRange`'s, from a generic method, an instantiation of which another
        // module's ReadyToRun image might supply.
        let generic =
            owner.DefineMethod (
                "InRangeOf",
                MethodAttributes.Public ||| MethodAttributes.Static,
                typeof<int>,
                Type.EmptyTypes
            )

        generic.DefineGenericParameters [| "T" |]
        |> ignore<GenericTypeParameterBuilder[]>

        let il = generic.GetILGenerator ()
        il.Emit (OpCodes.Ldc_R8, 16777217.0)
        il.Emit (OpCodes.Call, convert)
        il.Emit OpCodes.Ret

        owner.CreateType () |> ignore<Type>
        use image = new IO.MemoryStream ()
        builder.Save image
        image.ToArray ()

    /// Arm64's replacement is the ordinary cast, which converts a float64 at its own width,
    /// unrounded: it saturates, and NaN converts to 0.
    let private float64NativeDriver =
        """
public static class Driver
{
    public static int Main()
    {
        if (Float64NativeOperand.InRange() != 16777217) return 1;
        if (Float64NativeOperand.TooLarge() != int.MaxValue) return 2;
        if (Float64NativeOperand.NaN() != 0) return 3;
        return 0;
    }
}
"""

    [<Test>]
    let ``on Arm64 a float64 operand to float's ConvertToIntegerNative converts unrounded`` () : unit =
        FabricatedGuest.runOnPawPrintOn
            SimulatedUnixPlatform.macOsArm64
            "Float64NativeOperand"
            (fabricateFloat64Native ())
            "Float64NativeOperandDriver"
            float64NativeDriver
        |> shouldEqual (FabricatedOutcome.Exited 0)

    /// The oracle for the test above, which only an Arm64 host can run.
    [<Test>]
    let ``real Arm64 dotnet converts a float64 operand to float's ConvertToIntegerNative unrounded`` () : unit =
        if RuntimeInformation.ProcessArchitecture <> Architecture.Arm64 then
            Assert.Ignore "the real runtime's answer here is Arm64's only on an Arm64 host"

        FabricatedGuest.runOnHost
            "Float64NativeOperand"
            (fabricateFloat64Native ())
            "Float64NativeOperandDriver"
            float64NativeDriver
        |> shouldEqual (RealRuntimeResult.NormalExit 0)

    /// x64's replacement for a signed `int` is the conversion instruction, given the parameter's
    /// width, which PawPrint does not model for a float64 in the register. The driver makes one
    /// call, an in-range one, so that a refusal can come from nowhere else.
    [<Test>]
    let ``on x64 a float64 operand to float's ConvertToIntegerNative<int> is refused`` () : unit =
        match
            FabricatedGuest.runOnPawPrintOn
                SimulatedUnixPlatform.linuxX64
                "Float64NativeOperand"
                (fabricateFloat64Native ())
                "Float64NativeOperandDriver"
                """
public static class Driver
{
    public static int Main() => Float64NativeOperand.InRange() == 16777217 ? 0 : 1;
}
"""
        with
        | FabricatedOutcome.Failed e when e.ToString().Contains "converts an operand of the other float width" -> ()
        | other -> failwith $"expected PawPrint to refuse the call, but it ended %O{other}"

    /// A generic caller may run another module's ReadyToRun code for its instantiation, which keeps
    /// the call, and rounds, until tiering rejits it, so even on Arm64 the answer depends on the
    /// tier.
    [<Test>]
    let ``on Arm64 a generic caller's float64 operand to float's ConvertToIntegerNative is refused`` () : unit =
        match
            FabricatedGuest.runOnPawPrintOn
                SimulatedUnixPlatform.macOsArm64
                "Float64NativeOperand"
                (fabricateFloat64Native ())
                "Float64NativeOperandDriver"
                """
public static class Driver
{
    public static int Main() => Float64NativeOperand.InRangeOf<object>() == 16777217 ? 0 : 1;
}
"""
        with
        | FabricatedOutcome.Failed e when e.ToString().Contains "converts an operand of the other float width" -> ()
        | other -> failwith $"expected PawPrint to refuse the call, but it ended %O{other}"

    /// A `DynamicMethod` is JIT-compiled whatever module it is scoped to, here CoreLib's, which
    /// carries ReadyToRun code.
    let private dynamicMethodGuest =
        """
using System;
using System.Reflection;
using System.Reflection.Emit;

public static class Program
{
    public static int Main()
    {
        MethodInfo convert =
            typeof(float).GetMethod("ConvertToIntegerNative", BindingFlags.Public | BindingFlags.Static)
                .MakeGenericMethod(typeof(int));
        DynamicMethod method = new DynamicMethod("Convert", typeof(int), Type.EmptyTypes, typeof(object).Module);
        ILGenerator il = method.GetILGenerator();
        il.Emit(OpCodes.Ldc_R8, 16777217.0);
        il.Emit(OpCodes.Call, convert);
        il.Emit(OpCodes.Ret);
        Func<int> converted = (Func<int>)method.CreateDelegate(typeof(Func<int>));
        return converted() == 16777217 ? 0 : 1;
    }
}
"""

    [<Test>]
    let ``on Arm64 a CoreLib-scoped dynamic method's float64 operand to float's ConvertToIntegerNative converts unrounded``
        ()
        : unit
        =
        let platform = SimulatedUnixPlatform.macOsArm64

        FrameworkUnderTest.requireFrameworkPackDirectory (SimulatedUnixPlatform.flavour platform)
        |> ignore

        let name = "DynamicMethodFloat64Native.cs"
        let image = Roslyn.compile [ dynamicMethodGuest ]

        let _messages, loggerFactory =
            LoggerFactory.makeTestWithProperties [ "source_file", name ]

        use _loggerFactoryResource = loggerFactory

        let dotnetRuntimes =
            FrameworkUnderTest.assembliesFor (GuestFramework.PinnedPackOf platform) GuestApplication.InMemory

        use peImage = new IO.MemoryStream (image)

        BoundedRun.run
            loggerFactory
            name
            (Some name)
            peImage
            { HostConfig.Default dotnetRuntimes with
                Guest =
                    { GuestConfig.Default dotnetRuntimes with
                        Kernel =
                            { KernelConfig.Default with
                                UnixPlatform = platform
                            }
                        // A guest emits code only where the runtime says it may, as the real one
                        // does by default.
                        AppContext =
                            AppContextProperties.ofMap (
                                Map.ofList
                                    [
                                        "System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported", "true"
                                    ]
                            )
                    }
            }
        |> ExpectRun.ended
        |> fun outcome ->
            match outcome with
            | RunOutcome.GuestUnhandledException (finalState, _, exn, _) ->
                failwith $"the guest threw:\n%s{UnhandledExceptionReport.describe finalState exn}"
            | outcome -> TestConvertToIntegerNative.expectAllChecksPassed outcome

    /// The oracle for the test above, which only an Arm64 host can run.
    [<Test>]
    let ``real Arm64 dotnet converts a CoreLib-scoped dynamic method's float64 operand unrounded`` () : unit =
        if RuntimeInformation.ProcessArchitecture <> Architecture.Arm64 then
            Assert.Ignore "the real runtime's answer here is Arm64's only on an Arm64 host"

        RealRuntime.executeWithRealRuntime [||] (Roslyn.compile [ dynamicMethodGuest ])
        |> shouldEqual (RealRuntimeResult.NormalExit 0)
