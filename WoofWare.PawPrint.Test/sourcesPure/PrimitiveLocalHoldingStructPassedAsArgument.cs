// An `int` local whose four bytes were stored through a pointer to a one-`int` struct is still an
// `int`, so passing it to an `int` parameter is an ordinary call.
//
// Returns 0 on success.
unsafe class Program
{
    struct S
    {
        public int Value;
    }

    static int Identity(int i) => i;

    static int Main(string[] args)
    {
        int x = 1;
        *(S*)&x = new S { Value = 42 };
        return Identity(x) == 42 ? 0 : 1;
    }
}
