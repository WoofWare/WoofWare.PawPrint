namespace WoofWare.PawPrint

/// One `call` instruction of one compiled body: which instantiation and variant of a method
/// (`StackShapeKey`, which CoreCLR compiles separately), the instruction's IL offset, and the type
/// its `constrained.` prefix names, if any. Everything binding the call's token reads from the
/// calling frame is a function of these.
///
/// `Offset` is declared first so that structural comparison, which compares fields in declaration
/// order, usually decides on an integer rather than on the method's key.
type CallSiteKey =
    {
        Offset : int
        Constrained : ConcreteTypeHandle option
        Method : StackShapeKey
    }
