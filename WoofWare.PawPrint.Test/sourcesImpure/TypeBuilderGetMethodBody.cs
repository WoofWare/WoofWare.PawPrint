using System;
using System.Reflection;
using System.Reflection.Emit;

// `MethodBase.GetMethodBody` of the methods of a type created by `TypeBuilder`, whose bodies the
// runtime encoded itself.
public class Program
{
    private static int CheckCreatedType ()
    {
        ModuleBuilder module = AssemblyBuilder
            .DefineDynamicAssembly (new AssemblyName ("Dyn"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule ("Dyn");
        TypeBuilder builder = module.DefineType ("T", TypeAttributes.Public | TypeAttributes.Abstract);

        ILGenerator il = builder
            .DefineMethod ("Guarded", MethodAttributes.Public | MethodAttributes.Static, typeof (int), new[] { typeof (int) })
            .GetILGenerator ();
        il.DeclareLocal (typeof (int));
        il.DeclareLocal (typeof (string), true);
        il.BeginExceptionBlock ();
        il.BeginExceptionBlock ();
        il.Emit (OpCodes.Ldarg_0);
        il.Emit (OpCodes.Stloc_0);
        il.BeginCatchBlock (typeof (InvalidOperationException));
        il.Emit (OpCodes.Pop);
        il.EndExceptionBlock ();
        il.BeginFinallyBlock ();
        il.Emit (OpCodes.Ldloc_0);
        il.Emit (OpCodes.Ldc_I4_1);
        il.Emit (OpCodes.Add);
        il.Emit (OpCodes.Stloc_0);
        il.EndExceptionBlock ();
        il.Emit (OpCodes.Ldloc_0);
        il.Emit (OpCodes.Ret);

        builder.DefineMethod (
            "Hole",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual,
            typeof (void),
            Type.EmptyTypes);

        Type created = builder.CreateType ();
        MethodInfo guarded = created.GetMethod ("Guarded");
        MethodBody body = guarded.GetMethodBody ();

        if (body.MaxStackSize != 2 || !body.InitLocals || body.LocalSignatureMetadataToken != 0x11000001)
            return 1;
        if (body.LocalVariables.Count != 2)
            return 2;
        if (body.LocalVariables[0].LocalType != typeof (int) || body.LocalVariables[0].IsPinned)
            return 3;
        if (body.LocalVariables[1].LocalType != typeof (string) || !body.LocalVariables[1].IsPinned)
            return 4;
        if (body.ExceptionHandlingClauses.Count != 2)
            return 5;

        ExceptionHandlingClause caught = body.ExceptionHandlingClauses[0];
        ExceptionHandlingClause final = body.ExceptionHandlingClauses[1];
        if (caught.Flags != ExceptionHandlingClauseOptions.Clause || caught.CatchType != typeof (InvalidOperationException))
            return 6;
        // `ldarg.0; stloc.0; leave; pop; leave; leave; ldloc.0; ldc.i4.1; add; stloc.0; endfinally`.
        if (caught.TryOffset != 0 || caught.TryLength != 7 || caught.HandlerOffset != 7 || caught.HandlerLength != 6)
            return 7;
        if (final.Flags != ExceptionHandlingClauseOptions.Finally)
            return 8;
        // The emitter writes `mdTypeRefNil` for a finally's class token, which means nothing and which
        // `CatchType` refuses to read.
        FieldInfo token = final.GetType ().GetField ("_catchMetadataToken", BindingFlags.NonPublic | BindingFlags.Instance);
        if ((int) token.GetValue (final) != 0x01000000)
            return 13;
        if (final.TryOffset != 0 || final.TryLength != 18 || final.HandlerOffset != 18 || final.HandlerLength != 5)
            return 9;

        byte[] code = body.GetILAsByteArray ();
        if (code.Length != 25 || code[0] != 0x02 || code[1] != 0x0A || code[22] != 0xDC || code[24] != 0x2A)
            return 10;
        if ((int) guarded.Invoke (null, new object[] { 4 }) != 5)
            return 11;
        if (created.GetMethod ("Hole").GetMethodBody () != null)
            return 12;

        return 0;
    }

    public static int Main (string[] args) => CheckCreatedType ();
}
