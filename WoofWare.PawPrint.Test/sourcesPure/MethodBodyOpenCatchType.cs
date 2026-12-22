using System;
using System.Reflection;

// The catch type of a clause that catches a type parameter, in a method body reflected from a generic
// definition: the definition's own type parameter, which `ExceptionHandlingClause.CatchType` finds by
// asking the module to resolve the clause's token under the definition's own generic arguments.
public class Program
{
    private static int OfMethod<TException> () where TException : Exception
    {
        try
        {
            return Environment.TickCount;
        }
        catch (TException)
        {
            return 1;
        }
    }

    private class OfType<TException> where TException : Exception
    {
        public static int Run ()
        {
            try
            {
                return Environment.TickCount;
            }
            catch (TException)
            {
                return 1;
            }
        }
    }

    public static int Main (string[] args)
    {
        MethodInfo ofMethod = typeof (Program).GetMethod ("OfMethod", BindingFlags.NonPublic | BindingFlags.Static);
        if (ofMethod.GetMethodBody ().ExceptionHandlingClauses[0].CatchType != ofMethod.GetGenericArguments ()[0])
            return 1;

        MethodInfo ofType = typeof (OfType<>).GetMethod ("Run");
        if (ofType.GetMethodBody ().ExceptionHandlingClauses[0].CatchType != typeof (OfType<>).GetGenericArguments ()[0])
            return 2;

        return 0;
    }
}
