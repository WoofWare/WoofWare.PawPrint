namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Threading
open NUnit.Framework

/// `Interlocked.Exchange<T>` and `Interlocked.CompareExchange<T>` at an enum over `char`, `bool`
/// or `nint`, on `localloc` memory, against the real runtime.
///
/// PawPrint keeps such an enum as a wrapper around its `value__`, where it flattens an enum over
/// `int` to the `int`. Raw memory holds the bare scalar where a `stind` wrote it and the wrapper
/// where a `stobj` did, and the operation is at either. No C# source declares an enum over one of
/// these.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestFabricatedInterlockedOnWrappedEnumAtRawMemory =

    let private interlocked (name : string) (parameters : int) : MethodInfo =
        typeof<Interlocked>.GetMethods ()
        |> Array.filter (fun m ->
            m.Name = name
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length = parameters
        )
        |> Array.exactlyOne

    /// For each of `char`, `bool` and `nint`, an enum over it and a static class `On<Name>`, whose
    /// methods each store `first` in a `localloc` block with the store of the underlying type and
    /// perform one operation on it, at the enum and with operands that are values of the enum:
    ///
    /// * `Exchanged(first, second)` exchanges it for `second` and returns what the exchange
    ///   returned; `AfterExchange(first, second)` returns what the block then holds.
    /// * `CompareExchanged(first, second, comparand)` and `AfterCompareExchange(first, second,
    ///   comparand)` do the same for a compare-exchange.
    ///
    /// `OnIntPtr` also has `ExchangedForAnAddress()`, which stores a zero of the enum in the block
    /// with `stobj`, exchanges it for the address of a local, and returns 1 if the block then
    /// holds that address.
    let private fabricate () : byte[] =
        let builder =
            PersistedAssemblyBuilder (AssemblyName "RawEnum", typeof<obj>.Assembly)

        let modul = builder.DefineDynamicModule "RawEnum"
        let attributes = MethodAttributes.Public ||| MethodAttributes.Static

        for name, underlying, store, load in
            [
                "Char", typeof<char>, OpCodes.Stind_I2, OpCodes.Ldind_U2
                "Boolean", typeof<bool>, OpCodes.Stind_I1, OpCodes.Ldind_U1
                "IntPtr", typeof<nativeint>, OpCodes.Stind_I, OpCodes.Ldind_I
            ] do
            let enum =
                modul.DefineEnum($"%s{name}Enum", TypeAttributes.Public, underlying).CreateType ()

            let holder =
                modul.DefineType (
                    $"On%s{name}",
                    TypeAttributes.Public ||| TypeAttributes.Abstract ||| TypeAttributes.Sealed
                )

            for methodName, operation, operands, returnsBlock in
                [
                    "Exchanged", "Exchange", 1, false
                    "AfterExchange", "Exchange", 1, true
                    "CompareExchanged", "CompareExchange", 2, false
                    "AfterCompareExchange", "CompareExchange", 2, true
                ] do
                let il =
                    holder
                        .DefineMethod(methodName, attributes, underlying, Array.replicate (1 + operands) underlying)
                        .GetILGenerator ()

                let block = il.DeclareLocal (enum.MakePointerType ())
                let operandLocals = List.init operands (fun _ -> il.DeclareLocal enum)

                il.Emit (OpCodes.Ldc_I4, 16)
                il.Emit OpCodes.Conv_U
                il.Emit OpCodes.Localloc
                il.Emit (OpCodes.Stloc, block)

                il.Emit (OpCodes.Ldloc, block)
                il.Emit OpCodes.Ldarg_0
                il.Emit store

                operandLocals
                |> List.iteri (fun i local ->
                    il.Emit (OpCodes.Ldarg, int16<int> (i + 1))
                    il.Emit (OpCodes.Stloc, local)
                )

                il.Emit (OpCodes.Ldloc, block)

                for local in operandLocals do
                    il.Emit (OpCodes.Ldloc, local)

                il.Emit (OpCodes.Call, (interlocked operation (1 + operands)).MakeGenericMethod [| enum |])

                if returnsBlock then
                    il.Emit OpCodes.Pop
                    il.Emit (OpCodes.Ldloc, block)
                    il.Emit load

                il.Emit OpCodes.Ret

            if underlying = typeof<nativeint> then
                let il =
                    holder
                        .DefineMethod("ExchangedForAnAddress", attributes, typeof<int>, Type.EmptyTypes)
                        .GetILGenerator ()

                let block = il.DeclareLocal (enum.MakePointerType ())
                let target = il.DeclareLocal typeof<int>
                let address = il.DeclareLocal enum

                il.Emit (OpCodes.Ldc_I4, 16)
                il.Emit OpCodes.Conv_U
                il.Emit OpCodes.Localloc
                il.Emit (OpCodes.Stloc, block)

                il.Emit (OpCodes.Ldloc, block)
                il.Emit OpCodes.Ldc_I4_0
                il.Emit OpCodes.Conv_I
                il.Emit (OpCodes.Stobj, enum)

                il.Emit (OpCodes.Ldloca, target)
                il.Emit OpCodes.Conv_U
                il.Emit (OpCodes.Stloc, address)

                il.Emit (OpCodes.Ldloc, block)
                il.Emit (OpCodes.Ldloc, address)
                il.Emit (OpCodes.Call, (interlocked "Exchange" 2).MakeGenericMethod [| enum |])
                il.Emit OpCodes.Pop

                il.Emit (OpCodes.Ldloc, block)
                il.Emit OpCodes.Ldind_I
                il.Emit (OpCodes.Ldloca, target)
                il.Emit OpCodes.Conv_U
                il.Emit OpCodes.Ceq
                il.Emit OpCodes.Ret

            holder.CreateType () |> ignore<Type>

        use image = new MemoryStream ()
        builder.Save image
        image.ToArray ()

    /// Exit 0 where every check holds on `holder`'s methods, and otherwise with the number of the
    /// first that does not.
    let private driver (holder : string) (underlying : string) (first : string) (second : string) : string =
        $$"""
using System;

public static class Driver
{
    public static int Main(string[] args)
    {
        {{underlying}} first = {{first}};
        {{underlying}} second = {{second}};

        if ({{holder}}.Exchanged(first, second) != first) return 1;
        if ({{holder}}.AfterExchange(first, second) != second) return 2;
        if ({{holder}}.CompareExchanged(first, second, first) != first) return 3;
        if ({{holder}}.AfterCompareExchange(first, second, first) != second) return 4;
        if ({{holder}}.CompareExchanged(first, second, second) != first) return 5;
        if ({{holder}}.AfterCompareExchange(first, second, second) != first) return 6;
        return 0;
    }
}
"""

    [<TestCase("OnChar", "char", "'\\uF123'", "'\\u8001'")>]
    [<TestCase("OnBoolean", "bool", "true", "false")>]
    [<TestCase("OnIntPtr", "nint", "(nint)(-5)", "(nint)6")>]
    let ``an enum that stays wrapped is exchanged and compare-exchanged at raw memory``
        (holder : string, underlying : string, first : string, second : string)
        : unit
        =
        FabricatedGuest.run "RawEnum" (fabricate ()) "RawEnumDriver" (driver holder underlying first second) 0

    [<Test>]
    let ``an enum over a native integer stored whole is exchanged for an address`` () : unit =
        let driver =
            """
public static class Driver
{
    public static int Main(string[] args) => OnIntPtr.ExchangedForAnAddress() == 1 ? 0 : 1;
}
"""

        FabricatedGuest.run "RawEnum" (fabricate ()) "RawEnumDriver" driver 0
