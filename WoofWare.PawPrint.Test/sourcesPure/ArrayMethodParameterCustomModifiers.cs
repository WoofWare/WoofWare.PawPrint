// The custom modifiers of an array type's synthesised methods' parameters and return. CoreCLR
// reads them from the signature `ArrayClass::GenerateArrayAccessorCallSig` (vm/array.cpp) wrote,
// which carries none, so every answer is an empty array.

using System;
using System.Reflection;

class Program
{
    static int Check(MethodBase method, int failureBase)
    {
        foreach (ParameterInfo parameter in method.GetParameters())
        {
            if (parameter.GetOptionalCustomModifiers().Length != 0) return failureBase + 1;
            if (parameter.GetRequiredCustomModifiers().Length != 0) return failureBase + 2;
        }

        if (method is MethodInfo info)
        {
            if (info.ReturnParameter.GetOptionalCustomModifiers().Length != 0) return failureBase + 3;
            if (info.ReturnParameter.GetRequiredCustomModifiers().Length != 0) return failureBase + 4;
        }

        return 0;
    }

    public static int Main(string[] argv)
    {
        int result;
        if ((result = Check(typeof(int[]).GetMethod("Get"), 0)) != 0) return result;
        if ((result = Check(typeof(string[]).GetMethod("Set"), 10)) != 0) return result;
        if ((result = Check(typeof(int[,]).GetMethod("Address"), 20)) != 0) return result;
        if ((result = Check(typeof(int[][]).GetConstructors()[1], 30)) != 0) return result;
        return 0;
    }
}
