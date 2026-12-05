// Reflection over the methods CoreCLR synthesises on an array type (`ArrayMethodDesc`,
// vm/array.cpp): `Get`, `Set`, `Address` and the constructors. They have no MethodDef row, so
// every answer here comes from the runtime rather than from metadata: a nil token, no
// implementation flags, unnamed parameters.
//
// System.Text.Json asks `type.GetConstructor(..., Type.EmptyTypes, ...)` of every type it
// serialises, arrays included, and that walks the array type's introduced methods.
//
// Nothing here invokes one of these methods.

using System;
using System.Reflection;

class Program
{
    const BindingFlags All =
        BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    // Each of `method`'s parameters is unnamed, at its own position, with no attributes, and has
    // the type `types` gives for that position.
    static bool ParametersAre(MethodBase method, Type[] types)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length != types.Length) return false;
        for (int i = 0; i < parameters.Length; i++)
        {
            if (parameters[i].ParameterType != types[i]) return false;
            if (parameters[i].Name != null) return false;
            if (parameters[i].Position != i) return false;
            if (parameters[i].Attributes != ParameterAttributes.None) return false;
        }
        return true;
    }

    // What every synthesised array method shares.
    static bool CommonShape(MethodBase method, Type arrayType, MethodAttributes attributes)
    {
        if (method.DeclaringType != arrayType) return false;
        if (method.ReflectedType != arrayType) return false;
        if (method.Attributes != attributes) return false;
        if (method.MetadataToken != 0x06000000) return false;
        if (method.GetMethodImplementationFlags() != MethodImplAttributes.IL) return false;
        if (method.CallingConvention != (CallingConventions.Standard | CallingConventions.HasThis)) return false;
        if (method.IsGenericMethodDefinition) return false;
        if (method.ContainsGenericParameters) return false;
        return true;
    }

    static Type[] Ints(int count)
    {
        Type[] types = new Type[count];
        for (int i = 0; i < count; i++) types[i] = typeof(int);
        return types;
    }

    // The constructors of `arrayType` take these many int32s, in this order.
    static int CheckConstructors(Type arrayType, int[] arities, int failureBase)
    {
        ConstructorInfo[] ctors = arrayType.GetConstructors(All);
        if (ctors.Length != arities.Length) return failureBase + 1;
        for (int i = 0; i < ctors.Length; i++)
        {
            if (ctors[i].Name != ".ctor") return failureBase + 2;
            if (!CommonShape(ctors[i], arrayType, MethodAttributes.Public | MethodAttributes.RTSpecialName)) return failureBase + 3;
            if (!ParametersAre(ctors[i], Ints(arities[i]))) return failureBase + 4;
        }

        // No array has a parameterless constructor.
        if (arrayType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null)
            return failureBase + 5;
        // Binding by signature finds the first.
        if (arrayType.GetConstructor(Ints(arities[0])) != ctors[0]) return failureBase + 6;

        return 0;
    }

    // `Get`, `Set` and `Address` of `arrayType`, whose element is `element` and whose rank is `rank`.
    static int CheckAccessors(Type arrayType, Type element, int rank, int failureBase)
    {
        MethodInfo[] methods = arrayType.GetMethods(All);
        if (methods.Length != 3) return failureBase + 1;
        if (methods[0].Name != "Get") return failureBase + 2;
        if (methods[1].Name != "Set") return failureBase + 3;
        if (methods[2].Name != "Address") return failureBase + 4;

        foreach (MethodInfo method in methods)
        {
            if (!CommonShape(method, arrayType, MethodAttributes.Public)) return failureBase + 5;
            // Asked of a method, not a constructor, which throws NotSupportedException for it.
            if (method.GetGenericArguments().Length != 0) return failureBase + 13;
        }

        Type[] setParameters = new Type[rank + 1];
        for (int i = 0; i < rank; i++) setParameters[i] = typeof(int);
        setParameters[rank] = element;

        if (methods[0].ReturnType != element) return failureBase + 6;
        if (!ParametersAre(methods[0], Ints(rank))) return failureBase + 7;
        if (methods[1].ReturnType != typeof(void)) return failureBase + 8;
        if (!ParametersAre(methods[1], setParameters)) return failureBase + 9;
        if (methods[2].ReturnType != element.MakeByRefType()) return failureBase + 10;
        if (!ParametersAre(methods[2], Ints(rank))) return failureBase + 11;

        // Looked up by name, through the public surface.
        MethodInfo get = arrayType.GetMethod("Get");
        if (get != methods[0]) return failureBase + 12;

        return 0;
    }

    public static int Main(string[] argv)
    {
        int result;

        // A vector of a primitive: one constructor, rank-1 accessors.
        if ((result = CheckConstructors(typeof(int[]), new[] { 1 }, 0)) != 0) return result;
        if ((result = CheckAccessors(typeof(int[]), typeof(int), 1, 10)) != 0) return result;

        // A vector of a reference type.
        if ((result = CheckConstructors(typeof(string[]), new[] { 1 }, 30)) != 0) return result;
        if ((result = CheckAccessors(typeof(string[]), typeof(string), 1, 40)) != 0) return result;

        // A vector of vectors: a second constructor allocates the inner level too.
        if ((result = CheckConstructors(typeof(int[][]), new[] { 1, 2 }, 60)) != 0) return result;
        if ((result = CheckAccessors(typeof(int[][]), typeof(int[]), 1, 70)) != 0) return result;

        // A rank-2 array: lengths, or lower bounds and lengths.
        if ((result = CheckConstructors(typeof(int[,]), new[] { 2, 4 }, 90)) != 0) return result;
        if ((result = CheckAccessors(typeof(int[,]), typeof(int), 2, 100)) != 0) return result;

        // A rank-1 multi-dimensional array, which is not a vector.
        Type mdRank1 = typeof(int).MakeArrayType(1);
        if ((result = CheckConstructors(mdRank1, new[] { 1, 2 }, 120)) != 0) return result;
        if ((result = CheckAccessors(mdRank1, typeof(int), 1, 130)) != 0) return result;

        // The same method twice is the same object, with the same handle.
        ConstructorInfo first = typeof(int[]).GetConstructors()[0];
        ConstructorInfo again = typeof(int[]).GetConstructors()[0];
        if (!ReferenceEquals(first, again)) return 150;
        if (first.MethodHandle != again.MethodHandle) return 151;
        if (first.MethodHandle.Value == IntPtr.Zero) return 152;
        // A handle survives a round trip through its value.
        if (RuntimeMethodHandle.FromIntPtr(first.MethodHandle.Value) != first.MethodHandle) return 154;
        // Different arrays' methods are different methods.
        if (typeof(int[]).GetMethod("Get").MethodHandle == typeof(long[]).GetMethod("Get").MethodHandle) return 153;

        // The walk past the array's own methods still reaches System.Array's.
        MethodInfo getLength = typeof(int[]).GetMethod("GetLength");
        if (getLength == null) return 160;
        if (getLength.DeclaringType != typeof(Array)) return 161;
        if (typeof(int[]).GetMethod("ToString").GetBaseDefinition().DeclaringType != typeof(object)) return 162;

        return 0;
    }
}
