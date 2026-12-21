namespace WoofWare.PawPrint.Test

open System
open System.Reflection
open System.Reflection.Emit
open FsUnitTyped
open NUnit.Framework

/// A value of a value type passed to a parameter of a primitive type, which is invalid IL unless the
/// value type is an enum over that primitive. PawPrint refuses the invalid call rather than
/// reinterpret the value's bytes as the parameter's type. Each struct is the parameter's size, and
/// one passed to `IntPtr` or `UIntPtr` has that type's field name, so a reinterpretation would
/// succeed. No compiler emits this shape; `ILGenerator.Emit` takes any operand.
///
/// Each calling method is `NoOptimization`, under which CoreCLR's JIT rejects an invalid one with
/// `InvalidProgramException` when it compiles it. Without that flag, a call passing a struct to
/// `Math.Cos` was measured to return, which is why PawPrint refuses rather than raises.
///
/// The refusal also covers valid IL whose primitive location unsafe code stored a struct over;
/// `sourcesPure/PrimitiveLocalHoldingStructPassedAsArgument.cs` is the parked guest for that.
///
/// An enum over `bool` or `char`, whose storage PawPrint keeps wrapped rather than flattening, passes
/// to a parameter of its underlying type.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedStructArgumentRefusal =

    /// The value type a probe passes.
    type private Argument =
        /// `default` of a struct with one field, of this type and name.
        | Struct of field : Type * fieldName : string
        /// An enum over this type, holding this value.
        | Enum of underlying : Type * value : int

    /// What the call does, on the real runtime and on PawPrint alike.
    type private Expected =
        /// Real .NET rejects the caller with `InvalidProgramException`; PawPrint refuses the call.
        | Refused
        /// The callee returns its argument, which the probe returns as an int.
        | Returns of int

    /// One fabricated method each, calling a method that takes `Parameter`.
    type private Scenario =
        {
            Name : string
            Parameter : Type
            Argument : Argument
            Expected : Expected
            /// CoreLib's method to call, or `None` to call a managed method of the fabricated assembly
            /// that returns its argument.
            CoreLibCallee : MethodInfo option
        }

    let private scenarios : Scenario list =
        [
            {
                Name = "NativeDouble"
                Parameter = typeof<double>
                Argument = Argument.Struct (typeof<double>, "Value")
                Expected = Expected.Refused
                CoreLibCallee = Some (typeof<Math>.GetMethod ("Cos", [| typeof<double> |]))
            }
            {
                Name = "NativeSingle"
                Parameter = typeof<float32>
                Argument = Argument.Struct (typeof<float32>, "Value")
                Expected = Expected.Refused
                CoreLibCallee = Some (typeof<MathF>.GetMethod ("Cos", [| typeof<float32> |]))
            }
            {
                Name = "ManagedDouble"
                Parameter = typeof<double>
                Argument = Argument.Struct (typeof<double>, "Value")
                Expected = Expected.Refused
                CoreLibCallee = None
            }
            {
                Name = "ManagedInt32"
                Parameter = typeof<int>
                Argument = Argument.Struct (typeof<int>, "Value")
                Expected = Expected.Refused
                CoreLibCallee = None
            }
            {
                Name = "ManagedInt64"
                Parameter = typeof<int64>
                Argument = Argument.Struct (typeof<int64>, "Value")
                Expected = Expected.Refused
                CoreLibCallee = None
            }
            {
                Name = "ManagedIntPtr"
                Parameter = typeof<nativeint>
                Argument = Argument.Struct (typeof<nativeint>, "_value")
                Expected = Expected.Refused
                CoreLibCallee = None
            }
            {
                Name = "ManagedUIntPtr"
                Parameter = typeof<unativeint>
                Argument = Argument.Struct (typeof<unativeint>, "_value")
                Expected = Expected.Refused
                CoreLibCallee = None
            }
            {
                Name = "ManagedInt32Enum"
                Parameter = typeof<DayOfWeek>
                Argument = Argument.Struct (typeof<int>, "value__")
                Expected = Expected.Refused
                CoreLibCallee = None
            }
            {
                Name = "BoolEnum"
                Parameter = typeof<bool>
                Argument = Argument.Enum (typeof<bool>, 1)
                Expected = Expected.Returns 1
                CoreLibCallee = None
            }
            {
                Name = "CharEnum"
                Parameter = typeof<char>
                Argument = Argument.Enum (typeof<char>, 65)
                Expected = Expected.Returns 65
                CoreLibCallee = None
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
                    let callee : MethodInfo =
                        match scenario.CoreLibCallee with
                        | Some callee -> callee
                        | None ->
                            // Returns its argument.
                            let identity =
                                probes.DefineMethod (
                                    $"Identity%s{scenario.Name}",
                                    MethodAttributes.Public ||| MethodAttributes.Static,
                                    scenario.Parameter,
                                    [| scenario.Parameter |]
                                )

                            let calleeIl = identity.GetILGenerator ()
                            calleeIl.Emit OpCodes.Ldarg_0
                            calleeIl.Emit OpCodes.Ret
                            identity :> MethodInfo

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

                        if underlying = typeof<bool> then
                            il.Emit OpCodes.Stind_I1
                        elif underlying = typeof<char> then
                            il.Emit OpCodes.Stind_I2
                        else
                            failwith $"%s{scenario.Name}: no store for an enum over %O{underlying}"

                        il.Emit (OpCodes.Ldloc, local)
                        yield enumType :> Type, enumType.CreateType

                    il.Emit (OpCodes.Call, callee)

                    match scenario.Expected with
                    | Expected.Refused ->
                        il.Emit OpCodes.Pop
                        il.Emit OpCodes.Ldc_I4_1
                    | Expected.Returns _ -> ()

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
    let ``a value type passed to a primitive parameter is refused unless it is an enum over it``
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
        | Expected.Refused, FabricatedOutcome.Failed e ->
            let rec messages (e : exn) : string list =
                if isNull e then
                    []
                else
                    e.Message :: messages e.InnerException

            messages e
            |> List.exists (fun message -> message.Contains "refusing to pass a value of a value type")
            |> shouldEqual true
        | Expected.Refused, FabricatedOutcome.Exited code ->
            failwith $"%s{name}: PawPrint ran the guest to exit code %d{code}"
        | Expected.Returns _, FabricatedOutcome.Exited code -> code |> shouldEqual 0
        | Expected.Returns _, FabricatedOutcome.Failed e ->
            raise (Exception ($"%s{name}: PawPrint did not run the guest to completion", e))
