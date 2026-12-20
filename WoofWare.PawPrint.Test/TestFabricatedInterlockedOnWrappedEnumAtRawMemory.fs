namespace WoofWare.PawPrint.Test

open System
open System.IO
open System.Reflection
open System.Reflection.Emit
open System.Threading
open FsUnitTyped
open NUnit.Framework

/// `Interlocked.Exchange<T>` and `Interlocked.CompareExchange<T>` at an enum over `char`, `bool`
/// or `nint`, on `localloc` memory, against the real runtime.
///
/// PawPrint keeps such an enum as a wrapper around its `value__`, where it flattens an enum over
/// `int` to the `int`. Raw memory holds the wrapper where a `stobj` of the enum wrote it, and an
/// exchange is performed there. Where a `stind` of the underlying type wrote it the memory holds
/// the bare scalar, which is not a cell of the enum's type, and PawPrint refuses either operation.
/// No C# source declares an enum over one of these.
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

    /// For each of `char`, `bool` and `nint`, an enum over it and two static classes: `On<Name>`,
    /// which stores with a `stobj` of the enum, and `On<Name>StoredAsItsUnderlyingType`, which
    /// stores with the `stind` of the underlying type. The methods of each store `first` in a
    /// `localloc` block that way and perform one operation on it, at the enum and with operands
    /// that are values of the enum:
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

            for holderName, storeWhole in [ $"On%s{name}", true ; $"On%s{name}StoredAsItsUnderlyingType", false ] do

                let holder =
                    modul.DefineType (
                        holderName,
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
                    let returned = il.DeclareLocal enum

                    il.Emit (OpCodes.Ldc_I4, 16)
                    il.Emit OpCodes.Conv_U
                    il.Emit OpCodes.Localloc
                    il.Emit (OpCodes.Stloc, block)

                    il.Emit (OpCodes.Ldloc, block)
                    il.Emit OpCodes.Ldarg_0

                    if storeWhole then
                        il.Emit (OpCodes.Stobj, enum)
                    else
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

                    // What the operation returned is read back from a local of the enum, as the
                    // block is, so that both are loads of the underlying type.
                    if returnsBlock then
                        il.Emit OpCodes.Pop
                        il.Emit (OpCodes.Ldloc, block)
                    else
                        il.Emit (OpCodes.Stloc, returned)
                        il.Emit (OpCodes.Ldloca, returned)

                    il.Emit load
                    il.Emit OpCodes.Ret

                if underlying = typeof<nativeint> && storeWhole then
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

    /// Exit 0 where every one of `checks` holds, and otherwise with the number of the first that
    /// does not.
    let private driver (underlying : string) (first : string) (second : string) (checks : string list) : string =
        let checks =
            checks
            |> List.mapi (fun i check -> $"        if (!(%s{check})) return %d{i + 1};")
            |> String.concat "\n"

        $$"""
using System;

public static class Driver
{
    public static int Main(string[] args)
    {
        {{underlying}} first = {{first}};
        {{underlying}} second = {{second}};

{{checks}}
        return 0;
    }
}
"""

    let private exchangeChecks (holder : string) : string list =
        [
            $"%s{holder}.Exchanged(first, second) == first"
            $"%s{holder}.AfterExchange(first, second) == second"
        ]

    let private compareExchangeChecks (holder : string) : string list =
        [
            $"%s{holder}.CompareExchanged(first, second, first) == first"
            $"%s{holder}.AfterCompareExchange(first, second, first) == second"
            $"%s{holder}.CompareExchanged(first, second, second) == first"
            $"%s{holder}.AfterCompareExchange(first, second, second) == first"
        ]

    [<TestCase("OnChar", "char", "'\\uF123'", "'\\u8001'")>]
    [<TestCase("OnBoolean", "bool", "true", "false")>]
    [<TestCase("OnIntPtr", "nint", "(nint)(-5)", "(nint)6")>]
    let ``an enum that stays wrapped is exchanged at raw memory that holds one``
        (holder : string, underlying : string, first : string, second : string)
        : unit
        =
        FabricatedGuest.run
            "RawEnum"
            (fabricate ())
            "RawEnumDriver"
            (driver underlying first second (exchangeChecks holder))
            0

    [<TestCase("OnChar", "char", "'\\uF123'", "'\\u8001'", false)>]
    [<TestCase("OnChar", "char", "'\\uF123'", "'\\u8001'", true)>]
    [<TestCase("OnBoolean", "bool", "true", "false", false)>]
    [<TestCase("OnBoolean", "bool", "true", "false", true)>]
    [<TestCase("OnIntPtr", "nint", "(nint)(-5)", "(nint)6", false)>]
    [<TestCase("OnIntPtr", "nint", "(nint)(-5)", "(nint)6", true)>]
    let ``an operation at an enum that stays wrapped is refused at raw memory that holds its underlying type``
        (holder : string, underlying : string, first : string, second : string, compareExchange : bool)
        : unit
        =
        let holder = $"%s{holder}StoredAsItsUnderlyingType"

        let checks =
            if compareExchange then
                compareExchangeChecks holder
            else
                exchangeChecks holder

        let onHost, onPawPrint =
            FabricatedGuest.runOnBoth "RawEnum" (fabricate ()) "RawEnumDriver" (driver underlying first second checks)

        onHost |> shouldEqual (RealRuntimeResult.NormalExit 0)

        match onPawPrint with
        | FabricatedOutcome.Failed e -> string<exn> e |> shouldContainText "refusing an atomic access"
        | FabricatedOutcome.Exited code -> failwith $"expected a refusal, and the guest exited %d{code}"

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
