namespace WoofWare.PawPrint.Test

open System
open System.Reflection
open System.Reflection.Emit
open FsUnitTyped
open NUnit.Framework

/// A value of a value type passed to a parameter of a primitive type, which is invalid IL unless the
/// value type is an enum whose underlying type converts to the parameter's. PawPrint refuses the
/// invalid call rather than reinterpret the value's bytes as the parameter's type. Each struct is
/// the parameter's size, and one passed to `IntPtr` or `UIntPtr` has that type's field name, so a
/// reinterpretation would succeed. No compiler emits this shape; `ILGenerator.Emit` takes any
/// operand.
///
/// Each calling method is `NoOptimization`, under which CoreCLR's JIT rejects an invalid one with
/// `InvalidProgramException` when it compiles it. Without that flag, a call passing a struct to
/// `Math.Cos` was measured to return, which is why PawPrint refuses rather than raises.
///
/// The refusal also covers valid IL whose primitive location unsafe code stored a struct over;
/// `sourcesPure/PrimitiveLocalHoldingStructPassedAsArgument.cs` is the parked guest for that.
///
/// An enum over `bool`, `char`, a native int or a floating-point type, whose storage PawPrint keeps
/// wrapped rather than flattening, is refused too, though real .NET takes it as its underlying type.
/// C# cannot declare one. An enum over any other integer passes as that integer.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedStructArgumentRefusal =

    /// The value type a probe passes.
    type private Argument =
        /// `default` of a struct with one field, of this type and name.
        | Struct of field : Type * fieldName : string
        /// An enum over this type, holding this value.
        | Enum of underlying : Type * value : int

    /// The type of a probe's parameter.
    type private Parameter =
        | Type of Type
        /// An enum of the fabricated assembly over this type.
        | EnumOver of underlying : Type
        /// The one parameter of this static method of CoreLib's, which the probe calls.
        | OfCoreLib of callee : MethodInfo

    /// What the call does, on the real runtime and on PawPrint alike.
    type private Expected =
        /// Real .NET rejects the caller with `InvalidProgramException`; PawPrint refuses the call.
        | Refused
        /// The call is valid and its callee returns its argument, which the probe returns as an int;
        /// PawPrint refuses the call.
        | RefusedThoughValid of int
        /// The callee returns its argument, which the probe returns as an int.
        | Returns of int

    /// One fabricated method each, calling a method that takes `Parameter`.
    type private Scenario =
        {
            Name : string
            Parameter : Parameter
            Argument : Argument
            Expected : Expected
        }

    let private scenarios : Scenario list =
        [
            {
                Name = "NativeDouble"
                Parameter = Parameter.OfCoreLib (typeof<Math>.GetMethod ("Cos", [| typeof<double> |]))
                Argument = Argument.Struct (typeof<double>, "Value")
                Expected = Expected.Refused
            }
            {
                Name = "NativeSingle"
                Parameter = Parameter.OfCoreLib (typeof<MathF>.GetMethod ("Cos", [| typeof<float32> |]))
                Argument = Argument.Struct (typeof<float32>, "Value")
                Expected = Expected.Refused
            }
            {
                Name = "ManagedDouble"
                Parameter = Parameter.Type typeof<double>
                Argument = Argument.Struct (typeof<double>, "Value")
                Expected = Expected.Refused
            }
            {
                Name = "ManagedInt32"
                Parameter = Parameter.Type typeof<int>
                Argument = Argument.Struct (typeof<int>, "Value")
                Expected = Expected.Refused
            }
            {
                Name = "ManagedInt64"
                Parameter = Parameter.Type typeof<int64>
                Argument = Argument.Struct (typeof<int64>, "Value")
                Expected = Expected.Refused
            }
            {
                Name = "ManagedIntPtr"
                Parameter = Parameter.Type typeof<nativeint>
                Argument = Argument.Struct (typeof<nativeint>, "_value")
                Expected = Expected.Refused
            }
            {
                Name = "ManagedUIntPtr"
                Parameter = Parameter.Type typeof<unativeint>
                Argument = Argument.Struct (typeof<unativeint>, "_value")
                Expected = Expected.Refused
            }
            {
                Name = "ManagedInt32Enum"
                Parameter = Parameter.Type typeof<DayOfWeek>
                Argument = Argument.Struct (typeof<int>, "value__")
                Expected = Expected.Refused
            }
            {
                Name = "StructToBoolEnum"
                Parameter = Parameter.EnumOver typeof<bool>
                Argument = Argument.Struct (typeof<bool>, "value__")
                Expected = Expected.Refused
            }
            {
                Name = "Int32Enum"
                Parameter = Parameter.Type typeof<int>
                Argument = Argument.Enum (typeof<int>, 9)
                Expected = Expected.Returns 9
            }
            {
                Name = "ByteEnumToInt32"
                Parameter = Parameter.Type typeof<int>
                Argument = Argument.Enum (typeof<byte>, 200)
                Expected = Expected.Returns 200
            }
            {
                Name = "BoolEnum"
                Parameter = Parameter.Type typeof<bool>
                Argument = Argument.Enum (typeof<bool>, 1)
                Expected = Expected.RefusedThoughValid 1
            }
            {
                Name = "CharEnum"
                Parameter = Parameter.Type typeof<char>
                Argument = Argument.Enum (typeof<char>, 65)
                Expected = Expected.RefusedThoughValid 65
            }
            {
                Name = "SingleEnum"
                Parameter = Parameter.Type typeof<float32>
                Argument = Argument.Enum (typeof<float32>, 65)
                Expected = Expected.RefusedThoughValid 65
            }
            {
                Name = "DoubleEnum"
                Parameter = Parameter.Type typeof<double>
                Argument = Argument.Enum (typeof<double>, 65)
                Expected = Expected.RefusedThoughValid 65
            }
            {
                Name = "NativeIntEnum"
                Parameter = Parameter.Type typeof<nativeint>
                Argument = Argument.Enum (typeof<nativeint>, 7)
                Expected = Expected.RefusedThoughValid 7
            }
            {
                Name = "NativeUIntEnum"
                Parameter = Parameter.Type typeof<unativeint>
                Argument = Argument.Enum (typeof<unativeint>, 7)
                Expected = Expected.RefusedThoughValid 7
            }
            {
                Name = "BoolEnumToInt32"
                Parameter = Parameter.Type typeof<int>
                Argument = Argument.Enum (typeof<bool>, 1)
                Expected = Expected.RefusedThoughValid 1
            }
            {
                Name = "CharEnumToInt32Enum"
                Parameter = Parameter.Type typeof<DayOfWeek>
                Argument = Argument.Enum (typeof<char>, 3)
                Expected = Expected.RefusedThoughValid 3
            }
            {
                Name = "NativeIntEnumToDouble"
                Parameter = Parameter.Type typeof<double>
                Argument = Argument.Enum (typeof<nativeint>, 0)
                Expected = Expected.Refused
            }
            {
                Name = "BoolEnumToDouble"
                Parameter = Parameter.Type typeof<double>
                Argument = Argument.Enum (typeof<bool>, 1)
                Expected = Expected.Refused
            }
            {
                Name = "CharEnumToSingle"
                Parameter = Parameter.Type typeof<float32>
                Argument = Argument.Enum (typeof<char>, 65)
                Expected = Expected.Refused
            }
        ]

    let private scenarioNames : string list = scenarios |> List.map _.Name

    let private fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "StructArgument", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "StructArgument"

        let probes =
            modul.DefineType ("Probes", TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed)

        let argumentTypes =
            [
                for scenario in scenarios do
                    // Defines a method that returns its argument, of type `parameter`.
                    let identity (parameter : Type) : MethodInfo =
                        let method =
                            probes.DefineMethod (
                                $"Identity%s{scenario.Name}",
                                MethodAttributes.Public ||| MethodAttributes.Static,
                                parameter,
                                [| parameter |]
                            )

                        let il = method.GetILGenerator ()
                        il.Emit OpCodes.Ldarg_0
                        il.Emit OpCodes.Ret
                        method :> MethodInfo

                    let callee =
                        match scenario.Parameter with
                        | Parameter.Type ty -> identity ty
                        | Parameter.EnumOver underlying ->
                            modul
                                .DefineEnum($"%s{scenario.Name}Parameter", TypeAttributes.Public, underlying)
                                .CreateType ()
                            |> identity
                        | Parameter.OfCoreLib callee -> callee

                    let probe =
                        probes.DefineMethod (
                            scenario.Name,
                            MethodAttributes.Public ||| MethodAttributes.Static,
                            typeof<int>,
                            Type.EmptyTypes
                        )

                    probe.SetImplementationFlags MethodImplAttributes.NoOptimization
                    let il = probe.GetILGenerator ()

                    match scenario.Argument with
                    | Argument.Struct (field, fieldName) ->
                        let wrapper =
                            modul.DefineType (
                                $"%s{scenario.Name}Wrapper",
                                TypeAttributes.Public
                                ||| TypeAttributes.Sealed
                                ||| TypeAttributes.SequentialLayout,
                                typeof<ValueType>
                            )

                        wrapper.DefineField (fieldName, field, FieldAttributes.Public)
                        |> ignore<FieldBuilder>

                        let local = il.DeclareLocal wrapper
                        il.Emit (OpCodes.Ldloca_S, local)
                        il.Emit (OpCodes.Initobj, wrapper)
                        il.Emit (OpCodes.Ldloc, local)
                        yield wrapper :> Type, wrapper.CreateType
                    | Argument.Enum (underlying, value) ->
                        let enumType =
                            modul.DefineEnum ($"%s{scenario.Name}Type", TypeAttributes.Public, underlying)

                        let local = il.DeclareLocal enumType
                        il.Emit (OpCodes.Ldloca_S, local)
                        il.Emit (OpCodes.Ldc_I4, value)

                        if underlying = typeof<bool> || underlying = typeof<byte> then
                            il.Emit OpCodes.Stind_I1
                        elif underlying = typeof<char> then
                            il.Emit OpCodes.Stind_I2
                        elif underlying = typeof<nativeint> || underlying = typeof<unativeint> then
                            il.Emit OpCodes.Conv_I
                            il.Emit OpCodes.Stind_I
                        elif underlying = typeof<int> then
                            il.Emit OpCodes.Stind_I4
                        elif underlying = typeof<float32> then
                            il.Emit OpCodes.Conv_R4
                            il.Emit OpCodes.Stind_R4
                        elif underlying = typeof<double> then
                            il.Emit OpCodes.Conv_R8
                            il.Emit OpCodes.Stind_R8
                        else
                            failwith $"%s{scenario.Name}: no store for an enum over %O{underlying}"

                        il.Emit (OpCodes.Ldloc, local)
                        yield enumType :> Type, enumType.CreateType

                    il.Emit (OpCodes.Call, callee)

                    match scenario.Expected with
                    | Expected.Refused ->
                        il.Emit OpCodes.Pop
                        il.Emit OpCodes.Ldc_I4_1
                    | Expected.RefusedThoughValid _
                    | Expected.Returns _ -> il.Emit OpCodes.Conv_I4

                    il.Emit OpCodes.Ret
            ]

        for _, create in argumentTypes do
            create () |> ignore<Type>

        probes.CreateType () |> ignore<Type>
        use image = new IO.MemoryStream ()
        builder.Save image
        image.ToArray ()

    /// Calls the probe `name`: 0 where it does what `expected` says, 1 where it returns something
    /// else, 2 where it throws anything else.
    let private driver (name : string) (expected : Expected) : string =
        let onReturn =
            match expected with
            | Expected.Refused -> "1"
            | Expected.RefusedThoughValid value
            | Expected.Returns value -> $"result == %d{value} ? 0 : 1"

        $$"""
using System;

public static class Driver
{
    public static int Main()
    {
        try
        {
            var result = Probes.{{name}}();
            return {{onReturn}};
        }
        catch (InvalidProgramException e)
        {
            return {{(match expected with
                      | Expected.Refused -> "e.Message == new InvalidProgramException().Message ? 0 : 2"
                      | Expected.RefusedThoughValid _
                      | Expected.Returns _ -> "2")}};
        }
        catch (Exception)
        {
            return 2;
        }
    }
}
"""

    [<TestCaseSource(nameof scenarioNames)>]
    let ``a value type passed to a primitive parameter is refused unless it is an enum the stack flattens``
        (name : string)
        : unit
        =
        let scenario = scenarios |> List.find (fun scenario -> scenario.Name = name)

        let onHost, onPawPrint =
            FabricatedGuest.runOnBoth "StructArgument" (fabricate ()) $"%s{name}Driver" (driver name scenario.Expected)

        match onHost with
        | RealRuntimeResult.NormalExit 0 -> ()
        | other -> failwith $"%s{name}: the real runtime did not do what %A{scenario.Expected} says: %O{other}"

        match scenario.Expected, onPawPrint with
        | Expected.Refused, FabricatedOutcome.Failed e
        | Expected.RefusedThoughValid _, FabricatedOutcome.Failed e ->
            let rec messages (e : exn) : string list =
                if isNull e then
                    []
                else
                    e.Message :: messages e.InnerException

            messages e
            |> List.exists (fun message -> message.Contains "refusing to pass a value of a value type")
            |> shouldEqual true
        | Expected.Refused, FabricatedOutcome.Exited code
        | Expected.RefusedThoughValid _, FabricatedOutcome.Exited code ->
            failwith $"%s{name}: PawPrint ran the guest to exit code %d{code}"
        | Expected.Returns _, FabricatedOutcome.Exited code -> code |> shouldEqual 0
        | Expected.Returns _, FabricatedOutcome.Failed e ->
            raise (Exception ($"%s{name}: PawPrint did not run the guest to completion", e))
