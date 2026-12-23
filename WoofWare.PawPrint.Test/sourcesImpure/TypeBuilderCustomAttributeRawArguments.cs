using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

// Attributes emitted with blobs no compiler writes, instantiated through `GetCustomAttributes`: a boolean whose byte is
// neither 0 nor 1, which keeps its byte, and a type name with an embedded NUL, which ends there. Each appears as a
// constructor argument and as a named one. Then type names which do not resolve, whose exception the guest catches: a
// missing type's, and one the NUL leaves empty.
//
// Returns 0 on success, or the number of the first check that failed.

[AttributeUsage (AttributeTargets.All)]
public class RawAttribute : Attribute
{
    public bool CtorFlag;
    public Type CtorType;
    public bool Flag;
    public bool[] Flags;
    public Type T;
    public int Tail;

    public RawAttribute (bool flag, Type type)
    {
        CtorFlag = flag;
        CtorType = type;
    }
}

public static class Program
{
    static readonly byte[] Name = System.Text.Encoding.UTF8.GetBytes ("System.Int32\0[]");

    static byte[] Concat (params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts) length += part.Length;
        byte[] result = new byte[length];
        int at = 0;
        foreach (byte[] part in parts)
        {
            Array.Copy (part, 0, result, at, part.Length);
            at += part.Length;
        }
        return result;
    }

    static byte[] String (byte[] utf8)
    {
        return Concat (new[] { (byte) utf8.Length }, utf8);
    }

    static byte[] Field (string name, byte[] type, byte[] value)
    {
        return Concat (new byte[] { 0x53 }, type, String (System.Text.Encoding.UTF8.GetBytes (name)), value);
    }

    static byte Raw (bool value)
    {
        return Unsafe.As<bool, byte> (ref value);
    }

    static object[] Instantiate (string assemblyName, byte[] blob)
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly (new AssemblyName (assemblyName), AssemblyBuilderAccess.Run);
        ModuleBuilder module = assembly.DefineDynamicModule (assemblyName);
        TypeBuilder t = module.DefineType ("Owner", TypeAttributes.Public);
        t.SetCustomAttribute (typeof (RawAttribute).GetConstructor (new[] { typeof (bool), typeof (Type) }), blob);
        return t.CreateType ().GetCustomAttributes (false);
    }

    static bool ResolverThrows (string assemblyName, byte[] blob)
    {
        try
        {
            Instantiate (assemblyName, blob);
            return false;
        }
        catch (TypeLoadException e)
        {
            return e.StackTrace.Contains ("TypeNameResolver.GetTypeHelper") && !e.StackTrace.Contains ("GetTypeReferencedByCustomAttribute");
        }
    }

    public static int Main ()
    {
        byte[] blob = Concat (
            new byte[] { 1, 0, 2 },
            String (Name),
            new byte[] { 4, 0 },
            Field ("Flag", new byte[] { 0x02 }, new byte[] { 3 }),
            Field ("Flags", new byte[] { 0x1D, 0x02 }, new byte[] { 3, 0, 0, 0, 0, 1, 4 }),
            Field ("T", new byte[] { 0x50 }, String (Name)),
            Field ("Tail", new byte[] { 0x08 }, new byte[] { 5, 0, 0, 0 }));

        object[] attributes = Instantiate ("RawArguments", blob);
        if (attributes.Length != 1) return 1;

        RawAttribute raw = (RawAttribute) attributes[0];
        if (raw.CtorType != typeof (int)) return 2;
        if (Raw (raw.CtorFlag) != 2) return 3;
        if (raw.T != typeof (int)) return 4;
        if (Raw (raw.Flag) != 3) return 5;
        if (raw.Flags.Length != 3) return 6;
        if (Raw (raw.Flags[0]) != 0 || Raw (raw.Flags[1]) != 1 || Raw (raw.Flags[2]) != 4) return 7;
        if (raw.Tail != 5) return 8;

        byte[] missing = String (System.Text.Encoding.UTF8.GetBytes ("No.Such"));
        byte[] empty = String (new byte[] { 0, 0x61 });
        byte[] none = new byte[] { 0xFF };
        byte[] prolog = new byte[] { 1, 0, 0 };

        if (!ResolverThrows ("MissingFixed", Concat (prolog, missing, new byte[] { 0, 0 }))) return 9;
        if (!ResolverThrows ("EmptyFixed", Concat (prolog, empty, new byte[] { 0, 0 }))) return 10;
        if (!ResolverThrows ("MissingNamed", Concat (prolog, none, new byte[] { 1, 0 }, Field ("T", new byte[] { 0x50 }, missing)))) return 11;
        if (!ResolverThrows ("EmptyNamed", Concat (prolog, none, new byte[] { 1, 0 }, Field ("T", new byte[] { 0x50 }, empty)))) return 12;
        return 0;
    }
}
