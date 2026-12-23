// CoreCLR looks up an accessor's target with custom modifiers ignored, and counts a function pointer's
// specific unmanaged calling convention as one (`MetaSig::CompareElementType`, the ELEMENT_TYPE_FNPTR
// case, vm/siginfo.cpp): an accessor spelling `delegate* unmanaged[Stdcall]<void>` binds a member
// spelling `delegate* unmanaged[Cdecl]<void>`. A managed function pointer is still a different type.
//
// That comparison cannot tell apart two overloads which differ only in a convention or a modifier, so
// if it finds two methods, `TrySetTargetMethod` (vm/unsafeaccessors.cpp) searches again, comparing both
// as spelled. The lookup is ambiguous only if that does not find exactly one.
//
// The pointers are never invoked, so no unmanaged code is reached.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

unsafe class Target
{
    public string Ctor;

    private Target(delegate* unmanaged[Cdecl]<int, void> f)
    {
        Ctor = "Cdecl";
    }

    private Target(delegate* unmanaged[Stdcall]<int, void> f)
    {
        Ctor = "Stdcall";
    }

    private Target(delegate* unmanaged[Cdecl]<long, void> f)
    {
        Ctor = "long";
    }

    // One candidate each.
    private static int Static(delegate* unmanaged[Cdecl]<void> f) => 1;
    private int Instance(delegate* unmanaged[Cdecl]<void> f) => 2;
    private static delegate* unmanaged[Cdecl]<void> Returned() => null;
    private static int Plain(delegate* unmanaged<void> f) => 3;
    private static int Array(delegate* unmanaged[Cdecl]<void>[] f) => 4;
    private static int Nested(delegate*<delegate* unmanaged[Cdecl]<void>, void> f) => 5;
    private static int Combined(delegate* unmanaged[Cdecl, SuppressGCTransition]<void> f) => 6;
    private static int Generic<T>(delegate* unmanaged[Cdecl]<T, void> f) => 7;
    private static int Managed(delegate*<void> f) => 8;

    private static delegate* unmanaged[Cdecl]<void> s_field;
    private delegate* unmanaged[Cdecl]<void> _field;
    private static delegate*<void> s_managed;

    // Differing only in the convention.
    private static int Convention(delegate* unmanaged[Cdecl]<void> f) => 11;
    private static int Convention(delegate* unmanaged[Stdcall]<void> f) => 12;

    // Differing only in a custom modifier, which is how a combination of conventions is spelled.
    private static int Modifier(delegate* unmanaged[Cdecl, SuppressGCTransition]<void> f) => 21;
    private static int Modifier(delegate* unmanaged[Stdcall, SuppressGCTransition]<void> f) => 22;

    // Differing in which of the two carries the convention.
    private static int Mixed(delegate* unmanaged[Cdecl]<void> f) => 31;
    private static int Mixed(delegate* unmanaged[Cdecl, SuppressGCTransition]<void> f) => 32;
    private static int Mixed(delegate* unmanaged<void> f) => 33;

    // The managed overload is not a candidate for an unmanaged spelling, nor the reverse.
    private static int ManagedToo(delegate* unmanaged[Cdecl]<void> f) => 41;
    private static int ManagedToo(delegate*<void> f) => 42;
}

unsafe interface IVirtual
{
    int M(delegate* unmanaged[Cdecl]<void> f);
}

// A value type's virtual method is two candidates, itself and its unboxing stub, which no comparison
// tells apart; its other overload is one.
unsafe struct Struct : IVirtual
{
    public int M(delegate* unmanaged[Cdecl]<void> f) => 51;

    private int M(delegate* unmanaged[Stdcall]<void> f) => 52;
}

unsafe class Program
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Static")]
    static extern int StaticStdcall(Target t, delegate* unmanaged[Stdcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Static")]
    static extern int StaticPlain(Target t, delegate* unmanaged<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Static")]
    static extern int StaticCombined(Target t, delegate* unmanaged[Fastcall, SuppressGCTransition]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Static")]
    static extern int StaticManaged(Target t, delegate*<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Static")]
    static extern int StaticOtherReturn(Target t, delegate* unmanaged[Cdecl]<int> f);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Instance")]
    static extern int InstanceThiscall(Target t, delegate* unmanaged[Thiscall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Returned")]
    static extern delegate* unmanaged[Stdcall]<void> ReturnedStdcall(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Returned")]
    static extern delegate*<void> ReturnedManaged(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Plain")]
    static extern int PlainFastcall(Target t, delegate* unmanaged[Fastcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Array")]
    static extern int ArrayStdcall(Target t, delegate* unmanaged[Stdcall]<void>[] f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Nested")]
    static extern int NestedStdcall(Target t, delegate*<delegate* unmanaged[Stdcall]<void>, void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Combined")]
    static extern int CombinedStdcall(Target t, delegate* unmanaged[Stdcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Generic")]
    static extern int GenericStdcall<T>(Target t, delegate* unmanaged[Stdcall]<T, void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Managed")]
    static extern int ManagedCdecl(Target t, delegate* unmanaged[Cdecl]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_field")]
    static extern ref delegate* unmanaged[Stdcall]<void> StaticFieldStdcall(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_field")]
    static extern ref delegate* unmanaged[Cdecl]<void> StaticFieldCdecl(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_field")]
    static extern ref delegate*<void> StaticFieldManaged(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_field")]
    static extern ref delegate* unmanaged<void> FieldPlain(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_field")]
    static extern ref delegate* unmanaged[Cdecl]<void> FieldCdecl(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_managed")]
    static extern ref delegate* unmanaged<void> ManagedFieldPlain(Target t);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Convention")]
    static extern int ConventionCdecl(Target t, delegate* unmanaged[Cdecl]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Convention")]
    static extern int ConventionStdcall(Target t, delegate* unmanaged[Stdcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Convention")]
    static extern int ConventionThiscall(Target t, delegate* unmanaged[Thiscall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Modifier")]
    static extern int ModifierCdecl(Target t, delegate* unmanaged[Cdecl, SuppressGCTransition]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Modifier")]
    static extern int ModifierStdcall(Target t, delegate* unmanaged[Stdcall, SuppressGCTransition]<void> f);

    // The same modifiers in the other order, which is another spelling.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Modifier")]
    static extern int ModifierReordered(Target t, delegate* unmanaged[SuppressGCTransition, Cdecl]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Modifier")]
    static extern int ModifierPlain(Target t, delegate* unmanaged<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Mixed")]
    static extern int MixedCdecl(Target t, delegate* unmanaged[Cdecl]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Mixed")]
    static extern int MixedCombined(Target t, delegate* unmanaged[Cdecl, SuppressGCTransition]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Mixed")]
    static extern int MixedPlain(Target t, delegate* unmanaged<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Mixed")]
    static extern int MixedStdcall(Target t, delegate* unmanaged[Stdcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ManagedToo")]
    static extern int ManagedTooStdcall(Target t, delegate* unmanaged[Stdcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ManagedToo")]
    static extern int ManagedTooManaged(Target t, delegate*<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern Target NewCdecl(delegate* unmanaged[Cdecl]<int, void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern Target NewStdcall(delegate* unmanaged[Stdcall]<int, void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern Target NewThiscall(delegate* unmanaged[Thiscall]<int, void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    static extern Target NewLongThiscall(delegate* unmanaged[Thiscall]<long, void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "M")]
    static extern int StructCdecl(ref Struct s, delegate* unmanaged[Cdecl]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "M")]
    static extern int StructStdcall(ref Struct s, delegate* unmanaged[Stdcall]<void> f);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "M")]
    static extern int StructThiscall(ref Struct s, delegate* unmanaged[Thiscall]<void> f);

    static bool Raises<T>(Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (Exception e)
        {
            return e.GetType() == typeof(T);
        }
    }

    static int OneMethod(Target t)
    {
        if (StaticStdcall(t, null) != 1) return 1;
        if (StaticPlain(t, null) != 1) return 2;
        if (StaticCombined(t, null) != 1) return 3;
        if (!Raises<MissingMethodException>(() => StaticManaged(null, null))) return 4;
        if (!Raises<MissingMethodException>(() => StaticOtherReturn(null, null))) return 5;
        if (InstanceThiscall(t, null) != 2) return 6;
        if (ReturnedStdcall(t) != null) return 7;
        if (!Raises<MissingMethodException>(() => ReturnedManaged(null))) return 8;
        if (PlainFastcall(t, null) != 3) return 9;
        if (ArrayStdcall(t, null) != 4) return 10;
        if (NestedStdcall(t, null) != 5) return 11;
        if (CombinedStdcall(t, null) != 6) return 12;
        if (GenericStdcall<int>(t, null) != 7) return 13;
        if (!Raises<MissingMethodException>(() => ManagedCdecl(null, null))) return 14;

        return 0;
    }

    static int Fields(Target t)
    {
        StaticFieldStdcall(t) = (delegate* unmanaged[Stdcall]<void>)(void*)16;
        if (StaticFieldCdecl(t) != (void*)16) return 21;

        FieldPlain(t) = (delegate* unmanaged<void>)(void*)32;
        if (FieldCdecl(t) != (void*)32) return 22;
        if (StaticFieldCdecl(t) != (void*)16) return 23;

        if (!Raises<MissingFieldException>(() => { _ = StaticFieldManaged(null); })) return 24;
        if (!Raises<MissingFieldException>(() => { _ = ManagedFieldPlain(null); })) return 25;

        return 0;
    }

    static int Overloads(Target t)
    {
        if (ConventionCdecl(t, null) != 11) return 31;
        if (ConventionStdcall(t, null) != 12) return 32;
        if (!Raises<AmbiguousMatchException>(() => ConventionThiscall(null, null))) return 33;

        if (ModifierCdecl(t, null) != 21) return 34;
        if (ModifierStdcall(t, null) != 22) return 35;
        if (!Raises<AmbiguousMatchException>(() => ModifierReordered(null, null))) return 36;
        if (!Raises<AmbiguousMatchException>(() => ModifierPlain(null, null))) return 37;

        if (MixedCdecl(t, null) != 31) return 38;
        if (MixedCombined(t, null) != 32) return 39;
        if (MixedPlain(t, null) != 33) return 40;
        if (!Raises<AmbiguousMatchException>(() => MixedStdcall(null, null))) return 41;

        if (ManagedTooStdcall(t, null) != 41) return 42;
        if (ManagedTooManaged(t, null) != 42) return 43;

        return 0;
    }

    static int Constructors()
    {
        if (NewCdecl(null).Ctor != "Cdecl") return 51;
        if (NewStdcall(null).Ctor != "Stdcall") return 52;
        if (!Raises<AmbiguousMatchException>(() => NewThiscall(null))) return 53;
        if (NewLongThiscall(null).Ctor != "long") return 54;

        return 0;
    }

    static int ValueType()
    {
        Struct s = default;

        if (StructStdcall(ref s, null) != 52) return 61;
        if (!Raises<AmbiguousMatchException>(() => { Struct s = default; StructCdecl(ref s, null); })) return 62;
        if (!Raises<AmbiguousMatchException>(() => { Struct s = default; StructThiscall(ref s, null); })) return 63;

        return 0;
    }

    static int Main(string[] args)
    {
        Target t = NewCdecl(null);

        int result = OneMethod(t);
        if (result != 0) return result;

        result = Fields(t);
        if (result != 0) return result;

        result = Overloads(t);
        if (result != 0) return result;

        result = Constructors();
        if (result != 0) return result;

        return ValueType();
    }
}
