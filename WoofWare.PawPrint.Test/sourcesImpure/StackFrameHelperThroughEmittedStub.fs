namespace WoofWare.PawPrint.Test.ImpureGuests

open WoofWare.PawPrint.Test

/// Registers `StackFrameHelperThroughEmittedStub.cs`.
[<ImpureGuests>]
module StackFrameHelperThroughEmittedStub =

    let registrations () : ImpureRegistration list =
        [
            // `StackTrace.GetStackFramesInternal` reached through an emitted invoke stub, whose
            // frame has CoreLib for its assembly and no declaring type.
            ImpureRegistration.runs
                { ImpureCase.make "StackFrameHelperThroughEmittedStub.cs" OraclePolicy.Never with
                    AppContext = ImpureCase.dynamicCodeSupported
                }
        ]
