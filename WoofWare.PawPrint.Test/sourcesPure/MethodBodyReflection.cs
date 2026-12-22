using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// `MethodBase.GetMethodBody`: a method's IL, max stack, init-locals flag, local signature token, local
// variables and exception clauses, as its body in the image spells them, or null for a method that has
// no IL there. A local's type is read in the instantiation the reflected method belongs to.
public static unsafe class Program
{
    private const BindingFlags All =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    private static int Tiny () => 42;

    private static int CallsTiny () => Tiny ();

    private static int Sum (int a, int b, int c, int d, int e, int f, int g, int h, int i, int j) =>
        a + b + c + d + e + f + g + h + i + j;

    // Ten values on the stack at once, which a tiny header cannot declare, and no locals.
    private static int DeepStack () => Sum (1, 2, 3, 4, 5, 6, 7, 8, 9, 10);

    private static void Set (out int x) => x = 5;

    private static int Locals ()
    {
        int x;
        Set (out x);
        List<string> strings = new List<string> ();
        strings.Add ("a");
        ref int alias = ref x;
        alias += strings.Count;
        return x + strings.Count + alias;
    }

    [SkipLocalsInit]
    private static int LocalsNotZeroed ()
    {
        int x;
        Set (out x);
        return x;
    }

    private static int Pins (byte[] bytes, ref int target)
    {
        fixed (byte* p = bytes)
        fixed (int* q = &target)
        {
            return *p + *q;
        }
    }

    private static int Handlers (int x)
    {
        int result = 0;

        try
        {
            try
            {
                if (x == 0)
                    throw new InvalidOperationException ();
                result++;
            }
            catch (InvalidOperationException)
            {
                result += 2;
            }
            catch (ArgumentException e) when (e.ParamName == "x")
            {
                result += 4;
            }
        }
        finally
        {
            result += 8;
        }

        return result;
    }

    // Its `MoveNext` runs the `finally` from a fault handler.
    private static IEnumerable<int> Iterator ()
    {
        try
        {
            yield return 1;
        }
        finally
        {
            Tiny ();
        }
    }

    private static int CatchesTypeParameter<TException> () where TException : Exception
    {
        try
        {
            return Tiny ();
        }
        catch (TException)
        {
            return 1;
        }
    }

    [DllImport ("no-such-library")]
    private static extern int Imported ();

    [UnsafeAccessor (UnsafeAccessorKind.Method, Name = "Count")]
    private static extern int Accessor (Struct s);

    private delegate int Callback (int x);

    private interface IShape
    {
        int Sides ();
        int Doubled () => Sides () * 2;
    }

    private abstract class Abstract
    {
        private readonly int seed;

        protected Abstract ()
        {
            seed = 7;
        }

        protected abstract int Hole ();
        protected abstract T GenericHole<T> ();
        public virtual int Seed () => seed;
    }

    private struct Struct
    {
        private int count;
        public int Count () => count;
        public override string ToString () => "s";
    }

    private class Box<T>
    {
        public static int Statics = 3;

        public int Mix<U> (T t, U u)
        {
            T first = t;
            U second = u;
            T[] array = new[] { first, first };
            Dictionary<T, U> both = null;
            KeyValuePair<U, List<T>> pair = default;
            Use (ref first);
            Use (ref second);
            Use (ref array);
            Use (ref both);
            Use (ref pair);
            return array.Length;
        }

        private static void Use<V> (ref V v)
        {
        }
    }

    private class StringBox : Box<string>
    {
    }

    private class Derived<W> : Box<W[]>
    {
    }

    private static MethodBody BodyOf (Type type, string name)
    {
        MethodInfo method = type.GetMethod (name, All);
        if (method == null)
            throw new Exception ("no method " + name);
        return method.GetMethodBody ();
    }

    private static int CheckTiny ()
    {
        MethodBody body = BodyOf (typeof (Program), "Tiny");
        byte[] il = body.GetILAsByteArray ();

        if (il.Length != 3 || il[0] != 0x1F || il[1] != 42 || il[2] != 0x2A)
            return 1;
        if (body.MaxStackSize != 8 || body.InitLocals || body.LocalSignatureMetadataToken != 0)
            return 2;
        if (body.LocalVariables.Count != 0 || body.ExceptionHandlingClauses.Count != 0)
            return 3;

        // Each call builds a body of its own, whose array is the guest's to change.
        il[1] = 0;
        MethodBody again = BodyOf (typeof (Program), "Tiny");
        if (ReferenceEquals (body, again) || again.GetILAsByteArray ()[1] != 42 || Tiny () != 42)
            return 4;
        if (!ReferenceEquals (il, body.GetILAsByteArray ()))
            return 5;

        byte[] call = BodyOf (typeof (Program), "CallsTiny").GetILAsByteArray ();
        int token = typeof (Program).GetMethod ("Tiny", All).MetadataToken;
        if (call.Length != 6 || call[0] != 0x28 || BitConverter.ToInt32 (call, 1) != token || call[5] != 0x2A)
            return 6;

        MethodBody deep = BodyOf (typeof (Program), "DeepStack");
        if (deep.MaxStackSize != 10 || deep.LocalSignatureMetadataToken != 0 || deep.LocalVariables.Count != 0)
            return 7;

        return 0;
    }

    private static int CheckLocals ()
    {
        MethodBody body = BodyOf (typeof (Program), "Locals");

        if (!body.InitLocals || body.LocalSignatureMetadataToken >> 24 != 0x11)
            return 1;

        bool sawInt = false, sawList = false, sawByref = false;
        for (int i = 0; i < body.LocalVariables.Count; i++)
        {
            LocalVariableInfo local = body.LocalVariables[i];
            if (local.LocalIndex != i || local.IsPinned)
                return 2;
            sawInt |= local.LocalType == typeof (int);
            sawList |= local.LocalType == typeof (List<string>);
            sawByref |= local.LocalType == typeof (int).MakeByRefType ();
        }

        if (!sawInt || !sawList || !sawByref)
            return 3;
        if (body.LocalVariables[0].ToString () != "System.Int32 (0)")
            return 4;

        MethodBody skip = BodyOf (typeof (Program), "LocalsNotZeroed");
        if (skip.InitLocals || skip.LocalVariables.Count == 0 || skip.LocalVariables[0].LocalType != typeof (int))
            return 5;

        bool sawPinnedArray = false, sawPinnedByref = false;
        int pointers = 0;
        foreach (LocalVariableInfo local in BodyOf (typeof (Program), "Pins").LocalVariables)
        {
            if (local.IsPinned)
            {
                sawPinnedArray |= local.LocalType == typeof (byte[]);
                sawPinnedByref |= local.LocalType == typeof (int).MakeByRefType ();
                if (local.ToString () != local.LocalType + " (" + local.LocalIndex + ") (pinned)")
                    return 6;
            }
            else if (local.LocalType == typeof (byte*) || local.LocalType == typeof (int*))
            {
                pointers++;
            }
        }

        if (!sawPinnedArray || !sawPinnedByref || pointers != 2)
            return 7;

        return 0;
    }

    private static bool Throws (Func<object> f)
    {
        try
        {
            f ();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    // Each clause's ranges are within the body, the try block before its handler.
    private static bool RangesFit (MethodBody body)
    {
        int length = body.GetILAsByteArray ().Length;

        foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
        {
            if (clause.TryLength <= 0 || clause.HandlerLength <= 0 || clause.TryOffset < 0)
                return false;
            if (clause.TryOffset + clause.TryLength > clause.HandlerOffset)
                return false;
            if (clause.HandlerOffset + clause.HandlerLength > length)
                return false;
        }

        return true;
    }

    private static int CheckClauses ()
    {
        MethodBody body = BodyOf (typeof (Program), "Handlers");
        IList<ExceptionHandlingClause> clauses = body.ExceptionHandlingClauses;

        if (clauses.Count != 3 || !RangesFit (body))
            return 1;

        // The innermost clauses come first, in source order.
        ExceptionHandlingClause typed = clauses[0], filter = clauses[1], final = clauses[2];
        byte[] il = body.GetILAsByteArray ();

        if (typed.Flags != ExceptionHandlingClauseOptions.Clause || typed.CatchType != typeof (InvalidOperationException))
            return 2;
        if (!Throws (() => typed.FilterOffset))
            return 3;
        if (filter.Flags != ExceptionHandlingClauseOptions.Filter || !Throws (() => filter.CatchType))
            return 4;
        if (filter.TryOffset != typed.TryOffset || filter.TryLength != typed.TryLength)
            return 5;

        // The filter runs from its offset to its handler, and ends with `endfilter`.
        if (filter.FilterOffset < typed.HandlerOffset + typed.HandlerLength || filter.FilterOffset >= filter.HandlerOffset)
            return 6;
        if (il[filter.HandlerOffset - 2] != 0xFE || il[filter.HandlerOffset - 1] != 0x11)
            return 7;

        if (final.Flags != ExceptionHandlingClauseOptions.Finally || !Throws (() => final.CatchType))
            return 8;
        if (final.TryOffset > typed.TryOffset || final.HandlerOffset < filter.HandlerOffset + filter.HandlerLength)
            return 9;
        if (il[final.HandlerOffset + final.HandlerLength - 1] != 0xDC)
            return 10;

        Type iterator = Iterator ().GetType ();
        MethodBody moveNext = BodyOf (iterator, "MoveNext");
        if (moveNext.ExceptionHandlingClauses.Count != 1 || !RangesFit (moveNext))
            return 11;
        ExceptionHandlingClause fault = moveNext.ExceptionHandlingClauses[0];
        if (fault.Flags != ExceptionHandlingClauseOptions.Fault || !Throws (() => fault.CatchType))
            return 12;

        MethodInfo open = typeof (Program).GetMethod ("CatchesTypeParameter", All);
        MethodInfo closed = open.MakeGenericMethod (typeof (FormatException));
        if (closed.GetMethodBody ().ExceptionHandlingClauses[0].CatchType != typeof (FormatException))
            return 13;

        return 0;
    }

    private static bool LocalTypesAre (MethodInfo method, params Type[] expected)
    {
        IList<LocalVariableInfo> locals = method.GetMethodBody ().LocalVariables;

        if (locals.Count < expected.Length)
            return false;
        for (int i = 0; i < expected.Length; i++)
        {
            if (locals[i].LocalType != expected[i])
                return false;
        }

        return true;
    }

    private static bool MixLocalsAre (MethodInfo mix, Type t, Type u) =>
        LocalTypesAre (
            mix,
            t,
            u,
            t.MakeArrayType (),
            typeof (Dictionary<,>).MakeGenericType (t, u),
            typeof (KeyValuePair<,>).MakeGenericType (u, typeof (List<>).MakeGenericType (t)));

    private static int CheckGenerics ()
    {
        MethodInfo definition = typeof (Box<>).GetMethod ("Mix");
        Type t = typeof (Box<>).GetGenericArguments ()[0];
        Type u = definition.GetGenericArguments ()[0];
        if (!MixLocalsAre (definition, t, u))
            return 1;

        MethodInfo ofInt = typeof (Box<int>).GetMethod ("Mix");
        if (!MixLocalsAre (ofInt, typeof (int), ofInt.GetGenericArguments ()[0]))
            return 2;
        if (!MixLocalsAre (ofInt.MakeGenericMethod (typeof (string)), typeof (int), typeof (string)))
            return 3;

        // `Box<string>` and `Box<object>` share their code, but not their methods' locals.
        if (!MixLocalsAre (typeof (Box<object>).GetMethod ("Mix").MakeGenericMethod (typeof (string)), typeof (object), typeof (string)))
            return 4;
        if (!MixLocalsAre (typeof (StringBox).GetMethod ("Mix").MakeGenericMethod (typeof (object)), typeof (string), typeof (object)))
            return 5;

        // `Derived<W>`'s base is `Box<W[]>`, over a variable of `Derived` rather than of `Box`.
        MethodInfo inherited = typeof (Derived<>).GetMethod ("Mix");
        Type w = typeof (Derived<>).GetGenericArguments ()[0];
        if (!MixLocalsAre (inherited, w.MakeArrayType (), inherited.GetGenericArguments ()[0]))
            return 6;
        if (!MixLocalsAre (typeof (Derived<int>).GetMethod ("Mix").MakeGenericMethod (typeof (byte)), typeof (int[]), typeof (byte)))
            return 7;

        return 0;
    }

    private static int CheckConstructorsAndStructs ()
    {
        ConstructorInfo ctor = typeof (Abstract).GetConstructor (All, null, Type.EmptyTypes, null);
        byte[] il = ctor.GetMethodBody ().GetILAsByteArray ();
        // `ldarg.0; ldc.i4.7; stfld` or `ldarg.0; call object::.ctor`, by how it was compiled.
        if (il[0] != 0x02 || il[il.Length - 1] != 0x2A)
            return 1;

        ConstructorInfo cctor = typeof (Box<int>).TypeInitializer;
        il = cctor.GetMethodBody ().GetILAsByteArray ();
        // `ldc.i4.3; stsfld; ret`.
        if (il.Length != 7 || il[0] != 0x19 || il[1] != 0x80 || il[6] != 0x2A)
            return 2;

        il = BodyOf (typeof (Struct), "Count").GetILAsByteArray ();
        // `ldarg.0; ldfld; ret`.
        if (il.Length != 7 || il[0] != 0x02 || il[1] != 0x7B || il[6] != 0x2A)
            return 3;
        if (BodyOf (typeof (Struct), "ToString").GetILAsByteArray ().Length != 6)
            return 4;
        if (BodyOf (typeof (IShape), "Doubled") == null || BodyOf (typeof (Abstract), "Seed") == null)
            return 5;

        return 0;
    }

    private static int CheckNoBody ()
    {
        if (BodyOf (typeof (Program), "Imported") != null)
            return 1;
        if (BodyOf (typeof (Program), "Accessor") != null)
            return 2;
        if (BodyOf (typeof (IShape), "Sides") != null)
            return 3;
        if (BodyOf (typeof (Abstract), "Hole") != null || BodyOf (typeof (Abstract), "GenericHole") != null)
            return 4;
        if (BodyOf (typeof (Callback), "Invoke") != null || BodyOf (typeof (Callback), "BeginInvoke") != null)
            return 5;
        if (typeof (Callback).GetConstructors ()[0].GetMethodBody () != null)
            return 6;
        if (BodyOf (typeof (Func<int>), "Invoke") != null)
            return 7;
        if (BodyOf (typeof (int[,]), "Get") != null || typeof (int[,]).GetConstructors ()[0].GetMethodBody () != null)
            return 8;

        // CoreLib's FCalls.
        int fcalls = 0;
        foreach (MethodInfo method in typeof (RuntimeMethodHandle).GetMethods (All | BindingFlags.DeclaredOnly))
        {
            if ((method.MethodImplementationFlags & MethodImplAttributes.InternalCall) == 0)
                continue;
            if (method.GetMethodBody () != null)
                return 9;
            fcalls++;
        }
        if (fcalls == 0)
            return 10;

        return 0;
    }

    // `ReadToFillAsync` is runtime async in .NET 11's framework: its callers run a thunk the runtime
    // makes, but the body reported for it is its own.
    private static int CheckRuntimeAsync ()
    {
        MethodInfo readToFill = typeof (System.Net.Http.HttpClient).Assembly
            .GetType ("System.Net.Http.SocksHelper", true)
            .GetMethod ("ReadToFillAsync", BindingFlags.NonPublic | BindingFlags.Static);
        MethodBody body = readToFill.GetMethodBody ();

        if (body == null || body.GetILAsByteArray ().Length == 0)
            return 1;

        // The body awaits, rather than building a state machine.
        bool isRuntimeAsync = ((int) readToFill.MethodImplementationFlags & 0x2000) != 0;
        bool buildsStateMachine = false;
        foreach (LocalVariableInfo local in body.LocalVariables)
            buildsStateMachine |= typeof (IAsyncStateMachine).IsAssignableFrom (local.LocalType);
        if (isRuntimeAsync == buildsStateMachine)
            return 2;

        return 0;
    }

    public static int Main (string[] args)
    {
        int result = CheckTiny ();
        if (result != 0)
            return result;
        result = CheckLocals ();
        if (result != 0)
            return 10 + result;
        result = CheckClauses ();
        if (result != 0)
            return 20 + result;
        result = CheckGenerics ();
        if (result != 0)
            return 40 + result;
        result = CheckConstructorsAndStructs ();
        if (result != 0)
            return 50 + result;
        result = CheckNoBody ();
        if (result != 0)
            return 60 + result;

        result = CheckRuntimeAsync ();
        if (result != 0)
            return 70 + result;

        // Only the bodies were read above; run them, so that what they describe is a program.
        int target = 1;
        if (Handlers (0) != 10 || Handlers (1) != 9 || Pins (new byte[] { 4 }, ref target) != 5)
            return 80;
        if (DeepStack () != 55 || Locals () != 13 || LocalsNotZeroed () != 5 || CallsTiny () != 42)
            return 81;
        foreach (int i in Iterator ())
        {
            if (i != 1)
                return 82;
        }

        return new Box<int> ().Mix (1, "") == 2 && CatchesTypeParameter<Exception> () == 42 ? 0 : 83;
    }
}
