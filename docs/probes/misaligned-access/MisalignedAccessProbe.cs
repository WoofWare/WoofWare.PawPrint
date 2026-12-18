// Which IL memory accesses raise DataMisalignedException at a misaligned address.
//
// ECMA-335 I.12.6.2 leaves an access to a misaligned address without the
// `unaligned.` prefix unspecified. CoreCLR's answer comes from the instruction
// the JIT chooses, so it is a property of the architecture and of how the body
// was compiled, not of the opcode:
//
// * On arm64 a `volatile.` access is an acquire load or a release store, and
//   those fault when the access crosses a 16-byte boundary. (That is the rule
//   on a CPU with FEAT_LSE2, which the one measured has; without it any
//   misalignment faults.) The plain load or store the same opcode compiles to
//   without the prefix does not.
// * Adding `unaligned.` to `volatile.` makes the JIT fall back to a plain
//   access and a barrier, which does not fault.
// * Which `volatile.` loads use an acquire instruction is the JIT's choice and
//   changes with optimisation: `ldind.i2`, `ldind.r4` and `ldind.r8` do not
//   fault in optimised code, and the two floating-point ones do under MinOpts.
// * A reference stored to the GC heap through the write barrier is stored by
//   the barrier, with a release store whatever the prefix. So a `stind.ref`
//   that crosses a 16-byte boundary faults with no prefix at all, and
//   `unaligned.` does not prevent it. Whether there is a barrier is again the
//   JIT's choice: it emits none for a literal `ldnull`, which then behaves as
//   the other stores do, and to native memory the barrier's store is not
//   reached and nothing faults.
// * On x64 nothing here faults.
//
// `measured-darwin-arm64.txt` and `measured-linux-x64.txt` hold the output on
// .NET 10.0.15, the second from an amd64 container on an arm64 host. Each
// method is a DynamicMethod, which the JIT compiles once, optimised unless
// MinOpts is forced. Run it under each setting:
//
//     dotnet run -c Release --project MisalignedAccessProbe.csproj
//     DOTNET_JITMinOpts=1 dotnet run -c Release --project MisalignedAccessProbe.csproj
//     dotnet publish -r linux-x64 --self-contained -c Release -o pub
//     container run --rm --arch amd64 -e DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
//         -v "$PWD/pub:/probe" debian:stable-slim /probe/MisalignedAccessProbe

using System;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

unsafe class MisalignedAccessProbe
{
    delegate long LoadFn(IntPtr address);
    delegate void StoreFn(IntPtr address, long value);
    delegate void StoreRefFn(IntPtr address, object value);

    enum Prefix { None, Volatile, VolatileUnaligned }

    static void EmitPrefix(ILGenerator il, Prefix prefix)
    {
        if (prefix == Prefix.Volatile || prefix == Prefix.VolatileUnaligned) il.Emit(OpCodes.Volatile);
        if (prefix == Prefix.VolatileUnaligned) il.Emit(OpCodes.Unaligned, (byte)1);
    }

    static LoadFn Load(OpCode op, Prefix prefix)
    {
        var m = new DynamicMethod("load", typeof(long), new[] { typeof(IntPtr) }, typeof(MisalignedAccessProbe).Module, true);
        var il = m.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        EmitPrefix(il, prefix);
        il.Emit(op);
        if (op == OpCodes.Ldind_R4 || op == OpCodes.Ldind_R8) il.Emit(OpCodes.Conv_I8);
        else if (op != OpCodes.Ldind_I8) il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ret);
        return (LoadFn)m.CreateDelegate(typeof(LoadFn));
    }

    static StoreFn Store(OpCode op, Prefix prefix)
    {
        var m = new DynamicMethod("store", typeof(void), new[] { typeof(IntPtr), typeof(long) }, typeof(MisalignedAccessProbe).Module, true);
        var il = m.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        if (op == OpCodes.Stind_R8) il.Emit(OpCodes.Conv_R8);
        else if (op == OpCodes.Stind_R4) il.Emit(OpCodes.Conv_R4);
        else if (op != OpCodes.Stind_I8) il.Emit(OpCodes.Conv_I4);
        EmitPrefix(il, prefix);
        il.Emit(op);
        il.Emit(OpCodes.Ret);
        return (StoreFn)m.CreateDelegate(typeof(StoreFn));
    }

    static StoreRefFn StoreRef(Prefix prefix)
    {
        var m = new DynamicMethod("storeRef", typeof(void), new[] { typeof(IntPtr), typeof(object) }, typeof(MisalignedAccessProbe).Module, true);
        var il = m.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        EmitPrefix(il, prefix);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ret);
        return (StoreRefFn)m.CreateDelegate(typeof(StoreRefFn));
    }

    // `stind.ref` of the literal `ldnull`, which the JIT can see needs no write barrier.
    static Action<IntPtr> StoreNullLiteral(Prefix prefix)
    {
        var m = new DynamicMethod("storeNull", typeof(void), new[] { typeof(IntPtr) }, typeof(MisalignedAccessProbe).Module, true);
        var il = m.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        EmitPrefix(il, prefix);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ret);
        return (Action<IntPtr>)m.CreateDelegate(typeof(Action<IntPtr>));
    }

    static string Run(Action action)
    {
        try { action(); return "ok"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    // One row per (operation, prefix): which of the 16 offsets from a 16-aligned base raise, and
    // whether that set is exactly the offsets at which the access crosses a 16-byte boundary.
    static void Row(string name, int size, Func<IntPtr, string> at, byte* aligned16)
    {
        string raised = "";
        string kinds = "";
        bool exactlyCrossing = true;
        for (int offset = 0; offset < 16; offset++)
        {
            string result = at((IntPtr)(aligned16 + offset));
            bool crosses = offset + size > 16;
            if (result != "ok")
            {
                raised += (raised.Length == 0 ? "" : ",") + offset;
                if (!kinds.Contains(result)) kinds += (kinds.Length == 0 ? "" : "|") + result;
            }
            if ((result != "ok") != crosses) exactlyCrossing = false;
        }
        Console.WriteLine($"{name,-44} size={size} raises at offsets [{raised}] {kinds} {(raised.Length == 0 ? "" : exactlyCrossing ? "(exactly the 16-byte crossings)" : "(NOT exactly the crossings)")}");
    }

    static void Misalignment()
    {
        Console.WriteLine($"## Misaligned access, by offset from a 16-aligned address ({RuntimeInformation.ProcessArchitecture})");
        byte* native = (byte*)NativeMemory.AlignedAlloc(64, 16);
        new Span<byte>(native, 64).Clear();

        var loads = new (string, OpCode, int)[] {
            ("ldind.i1", OpCodes.Ldind_I1, 1), ("ldind.i2", OpCodes.Ldind_I2, 2), ("ldind.u2", OpCodes.Ldind_U2, 2),
            ("ldind.i4", OpCodes.Ldind_I4, 4), ("ldind.u4", OpCodes.Ldind_U4, 4), ("ldind.i8", OpCodes.Ldind_I8, 8),
            ("ldind.i", OpCodes.Ldind_I, 8), ("ldind.r4", OpCodes.Ldind_R4, 4), ("ldind.r8", OpCodes.Ldind_R8, 8) };
        var stores = new (string, OpCode, int)[] {
            ("stind.i1", OpCodes.Stind_I1, 1), ("stind.i2", OpCodes.Stind_I2, 2), ("stind.i4", OpCodes.Stind_I4, 4),
            ("stind.i8", OpCodes.Stind_I8, 8), ("stind.r4", OpCodes.Stind_R4, 4), ("stind.r8", OpCodes.Stind_R8, 8) };

        foreach (Prefix prefix in new[] { Prefix.None, Prefix.Volatile, Prefix.VolatileUnaligned })
        {
            string p = prefix == Prefix.None ? "" : prefix == Prefix.Volatile ? "volatile. " : "volatile. unaligned. 1 ";
            foreach (var (name, op, size) in loads)
            {
                var fn = Load(op, prefix);
                Row(p + name, size, a => Run(() => fn(a)), native);
            }
            foreach (var (name, op, size) in stores)
            {
                var fn = Store(op, prefix);
                Row(p + name, size, a => Run(() => fn(a, 0)), native);
            }
        }

        // A reference stored to the GC heap goes through the write barrier; one stored to native
        // memory does not reach the barrier's store. The heap target is the body of a pinned
        // byte[], which the GC never scans, so a reference written there is harmless.
        byte[] pinned = GC.AllocateArray<byte>(96, pinned: true);
        byte* heap = (byte*)Unsafe.AsPointer(ref pinned[0]);
        byte* heap16 = (byte*)(((nuint)heap + 15) & ~(nuint)15);
        foreach (Prefix prefix in new[] { Prefix.None, Prefix.Volatile, Prefix.VolatileUnaligned })
        {
            string p = prefix == Prefix.None ? "" : prefix == Prefix.Volatile ? "volatile. " : "volatile. unaligned. 1 ";
            var fn = StoreRef(prefix);
            var literal = StoreNullLiteral(prefix);
            Row(p + "stind.ref, ldnull, to the GC heap", 8, a => Run(() => literal(a)), heap16);
            Row(p + "stind.ref, null argument, to the GC heap", 8, a => Run(() => fn(a, null)), heap16);
            Row(p + "stind.ref, object, to the GC heap", 8, a => Run(() => fn(a, "x")), heap16);
            Row(p + "stind.ref, object, to native memory", 8, a => Run(() => fn(a, "x")), native);
        }
        Array.Clear(pinned);
        GC.KeepAlive(pinned);
    }

    static void Main()
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription} {RuntimeInformation.RuntimeIdentifier} TieredCompilation={Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(default)"} JITMinOpts={Environment.GetEnvironmentVariable("DOTNET_JITMinOpts") ?? "(default)"}");
        Misalignment();
    }
}
