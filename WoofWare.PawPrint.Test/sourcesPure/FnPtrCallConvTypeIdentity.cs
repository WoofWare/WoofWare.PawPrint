// CoreCLR reduces an unmanaged function pointer's calling convention to "unmanaged" when it forms the
// type (`NormalizeFnPtrCallingConvention`, vm/siginfo.cpp), so `delegate* unmanaged[Cdecl]<void>` and
// `delegate* unmanaged[Stdcall]<void>` are one `Type`, by whichever route reflection or a cast reaches
// them. A managed function pointer is left alone.
//
// Signatures are still compared with the convention each one spells, so the same two pointers in a
// parameter list make two overloads, with a slot each: `Overloads` checks that the type's identity has
// not leaked into that comparison, including where the parameter's type comes from a type argument.
//
// The pointers are never invoked, so no unmanaged code is reached.

using System;
using System.Reflection;

unsafe class Fields
{
    public delegate* unmanaged[Cdecl]<int, void> Cdecl;
    public delegate* unmanaged[Stdcall]<int, void> Stdcall;
    public delegate* unmanaged[Thiscall]<int, void> Thiscall;
    public delegate* unmanaged[Fastcall]<int, void> Fastcall;
    public delegate* unmanaged<int, void> Unmanaged;
    public delegate* unmanaged[Cdecl, SuppressGCTransition]<int, void> Combined;
    public delegate*<int, void> Managed;
    public delegate* unmanaged[Cdecl]<long, void> OtherParameter;

    public delegate* unmanaged[Stdcall]<int, void> Method(
        delegate* unmanaged[Cdecl]<int, void> cdecl,
        delegate* unmanaged[Stdcall]<int, void> stdcall,
        delegate*<int, void> managed) => stdcall;
}

unsafe class OpenMembers<T>
{
    public delegate* unmanaged[Stdcall]<T, void> Method(
        delegate* unmanaged[Cdecl]<T, void> cdecl,
        delegate* unmanaged[Stdcall]<T, void> stdcall,
        delegate* unmanaged[Thiscall]<T, void> thiscall,
        delegate* unmanaged[Fastcall]<T, void> fastcall,
        delegate* unmanaged<T, void> unmanaged,
        delegate*<T, void> managed) => stdcall;

    public static void Locals()
    {
        delegate* unmanaged[Cdecl]<T, void> cdecl = null;
        delegate* unmanaged[Stdcall]<T, void> stdcall = null;
        delegate*<T, void> managed = null;
        Program.Keep(&cdecl, &stdcall, &managed);
    }
}

interface I<T>
{
    int Which(T value);
}

unsafe class B<T> : I<delegate* unmanaged[Cdecl]<T, void>[]>
{
    public int Which(delegate* unmanaged[Cdecl]<T, void>[] value) => 1;
}

unsafe class G<T> : B<T>, I<delegate* unmanaged[Stdcall]<T, void>[]>
{
    public int Which(delegate* unmanaged[Stdcall]<T, void>[] value) => 2;
}

class Statics<T>
{
    public static int Value;
}

class GenericBase<T>
{
    public virtual int M(T value) => 1;
}

unsafe class Middle : GenericBase<delegate* unmanaged[Stdcall]<void>[]>
{
    public virtual int M(delegate* unmanaged[Cdecl]<void>[] value) => 2;
}

unsafe class Leaf : Middle
{
    public override int M(delegate* unmanaged[Cdecl]<void>[] value) => 12;

    public override int M(delegate* unmanaged[Stdcall]<void>[] value) => 11;
}

interface IGeneric<T>
{
    int N(T value);
}

unsafe class Implementer : IGeneric<delegate* unmanaged[Stdcall]<void>[]>
{
    public int N(delegate* unmanaged[Cdecl]<void>[] value) => 21;

    public int N(delegate* unmanaged[Stdcall]<void>[] value) => 22;
}

unsafe class Program
{
    static bool Same(Type left, Type right) =>
        ReferenceEquals(left, right)
        && left == right
        && left.Equals(right)
        && left.TypeHandle.Equals(right.TypeHandle)
        && left.GetHashCode() == right.GetHashCode();

    // Its arguments' addresses are taken, so the caller's locals are in its metadata.
    public static void Keep(void* first, void* second, void* third)
    {
    }

    static int Typeof()
    {
        Type cdecl = typeof(delegate* unmanaged[Cdecl]<int, void>);

        if (!Same(cdecl, typeof(delegate* unmanaged[Stdcall]<int, void>))) return 1;
        if (!Same(cdecl, typeof(delegate* unmanaged[Thiscall]<int, void>))) return 2;
        if (!Same(cdecl, typeof(delegate* unmanaged[Fastcall]<int, void>))) return 3;
        if (!Same(cdecl, typeof(delegate* unmanaged<int, void>))) return 4;
        if (cdecl == typeof(delegate*<int, void>)) return 5;
        if (cdecl == typeof(delegate* unmanaged[Cdecl]<long, void>)) return 6;
        if (cdecl == typeof(delegate* unmanaged[Cdecl]<int, int>)) return 7;

        // Within another type, function pointers included.
        if (!Same(
                typeof(delegate* unmanaged[Cdecl]<int, void>[]),
                typeof(delegate* unmanaged[Stdcall]<int, void>[]))) return 8;
        if (!Same(
                typeof(delegate* unmanaged[Cdecl]<int, void>*),
                typeof(delegate* unmanaged[Stdcall]<int, void>*))) return 9;
        if (!Same(
                typeof(delegate*<delegate* unmanaged[Cdecl]<int, void>, void>),
                typeof(delegate*<delegate* unmanaged[Stdcall]<int, void>, void>))) return 10;
        if (!Same(
                typeof(I<delegate* unmanaged[Cdecl]<int, void>[]>),
                typeof(I<delegate* unmanaged[Stdcall]<int, void>[]>))) return 11;
        if (typeof(I<delegate* unmanaged[Cdecl]<int, void>[]>) == typeof(I<delegate*<int, void>[]>)) return 12;

        return 0;
    }

    static int Members()
    {
        Type fields = typeof(Fields);
        Type cdecl = fields.GetField("Cdecl").FieldType;

        if (!Same(cdecl, typeof(delegate* unmanaged[Cdecl]<int, void>))) return 21;
        if (!Same(cdecl, fields.GetField("Stdcall").FieldType)) return 22;
        if (!Same(cdecl, fields.GetField("Thiscall").FieldType)) return 23;
        if (!Same(cdecl, fields.GetField("Fastcall").FieldType)) return 24;
        if (!Same(cdecl, fields.GetField("Unmanaged").FieldType)) return 25;
        if (!Same(cdecl, fields.GetField("Combined").FieldType)) return 26;
        if (cdecl == fields.GetField("Managed").FieldType) return 27;
        if (cdecl == fields.GetField("OtherParameter").FieldType) return 28;

        MethodInfo method = fields.GetMethod("Method");
        ParameterInfo[] parameters = method.GetParameters();

        if (!Same(cdecl, parameters[0].ParameterType)) return 29;
        if (!Same(cdecl, parameters[1].ParameterType)) return 30;
        if (cdecl == parameters[2].ParameterType) return 31;
        if (!Same(cdecl, method.ReturnType)) return 32;

        var locals = typeof(OpenMembers<int>).GetMethod("Locals").GetMethodBody().LocalVariables;

        if (!Same(cdecl, locals[0].LocalType)) return 33;
        if (!Same(cdecl, locals[1].LocalType)) return 34;
        if (cdecl == locals[2].LocalType) return 35;

        return 0;
    }

    static int Open()
    {
        MethodInfo method = typeof(OpenMembers<>).GetMethod("Method");
        ParameterInfo[] parameters = method.GetParameters();
        Type cdecl = parameters[0].ParameterType;

        if (!cdecl.ContainsGenericParameters) return 41;
        if (!Same(cdecl, parameters[1].ParameterType)) return 42;
        if (!Same(cdecl, parameters[2].ParameterType)) return 43;
        if (!Same(cdecl, parameters[3].ParameterType)) return 44;
        if (!Same(cdecl, parameters[4].ParameterType)) return 45;
        if (cdecl == parameters[5].ParameterType) return 46;
        if (!Same(cdecl, method.ReturnType)) return 47;

        var locals = typeof(OpenMembers<>).GetMethod("Locals").GetMethodBody().LocalVariables;

        if (!Same(cdecl, locals[0].LocalType)) return 48;
        if (!Same(cdecl, locals[1].LocalType)) return 49;
        if (cdecl == locals[2].LocalType) return 50;

        return 0;
    }

    static int Interfaces()
    {
        // The map tells the two declarations apart, so it has an entry for each, and the two entries are
        // one type.
        Type[] open = typeof(G<>).GetInterfaces();

        if (open.Length != 2) return 51;
        if (!Same(open[0], open[1])) return 52;

        Type[] closed = typeof(G<int>).GetInterfaces();

        if (closed.Length != 2) return 53;
        if (!Same(closed[0], closed[1])) return 54;
        if (!Same(closed[0], typeof(I<delegate* unmanaged[Fastcall]<int, void>[]>))) return 55;

        // One interface, so a call through either spelling reaches the derived type's re-implementation.
        I<delegate* unmanaged[Cdecl]<int, void>[]> cdecl = new G<int>();
        I<delegate* unmanaged[Stdcall]<int, void>[]> stdcall = new G<int>();

        if (cdecl.Which(null) != 2) return 56;
        if (stdcall.Which(null) != 2) return 57;

        return 0;
    }

    static int Runtime()
    {
        object array = new delegate* unmanaged[Cdecl]<int, void>[1];

        if (!(array is delegate* unmanaged[Stdcall]<int, void>[])) return 61;
        if (array is delegate*<int, void>[]) return 62;

        Statics<delegate* unmanaged[Cdecl]<int, void>[]>.Value = 5;

        if (Statics<delegate* unmanaged[Stdcall]<int, void>[]>.Value != 5) return 63;
        if (Statics<delegate*<int, void>[]>.Value != 0) return 64;

        return 0;
    }

    static int Overloads()
    {
        delegate* unmanaged[Cdecl]<void>[] cdecl = null;
        delegate* unmanaged[Stdcall]<void>[] stdcall = null;

        GenericBase<delegate* unmanaged[Stdcall]<void>[]> genericBase = new Middle();

        if (genericBase.M(stdcall) != 1) return 71;
        if (new Middle().M(cdecl) != 2) return 72;

        Middle middle = new Leaf();
        genericBase = middle;

        if (genericBase.M(stdcall) != 11) return 73;
        if (middle.M(stdcall) != 11) return 74;
        if (middle.M(cdecl) != 12) return 75;

        IGeneric<delegate* unmanaged[Stdcall]<void>[]> iface = new Implementer();

        if (iface.N(stdcall) != 22) return 76;

        return 0;
    }

    static int Main(string[] args)
    {
        int result = Typeof();
        if (result != 0) return result;

        result = Members();
        if (result != 0) return result;

        result = Open();
        if (result != 0) return result;

        result = Interfaces();
        if (result != 0) return result;

        result = Runtime();
        if (result != 0) return result;

        return Overloads();
    }
}
