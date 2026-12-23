namespace WoofWare.PawPrint.Test

open System
open FsUnitTyped
open NUnit.Framework

/// `ImpureGuestDiscovery` finds what marked modules register, and refuses a marked module that would
/// otherwise register nothing without saying so.
///
/// The modules here stand in for marked ones, but are not marked themselves, since the impure fixture
/// would then run their guests.
[<TestFixture>]
[<Parallelizable(ParallelScope.All)>]
module TestImpureGuestDiscovery =

    module TwoGuests =
        let registrations () : ImpureRegistration list =
            [ "First.cs" ; "Second.cs" ]
            |> List.map (fun name -> ImpureRegistration.runs (ImpureCase.make name OraclePolicy.Never))

    module NoGuest =
        let registrations () : ImpureRegistration list = []

    module NoRegistrations =
        let cases () : ImpureRegistration list = TwoGuests.registrations ()

    module RegistrationsOfAnotherType =
        let registrations () : EndToEndTestCase list = []

    module Throwing =
        let registrations () : ImpureRegistration list = failwith "a seed did not parse"

    let private moduleNamed (name : string) : Type =
        typeof<ImpureRegistration>.Assembly.GetType ($"WoofWare.PawPrint.Test.TestImpureGuestDiscovery+%s{name}", true)

    [<Test>]
    let ``a module's registrations are found in its order`` () : unit =
        ImpureGuestDiscovery.registrationsOf (moduleNamed "TwoGuests")
        |> List.map _.Case.FileName
        |> shouldEqual [ "First.cs" ; "Second.cs" ]

    [<TestCase("NoGuest", "registers no guest")>]
    [<TestCase("NoRegistrations", "does not declare a public `registrations")>]
    [<TestCase("RegistrationsOfAnotherType", "does not declare a public `registrations")>]
    [<TestCase("Throwing", "a seed did not parse")>]
    let ``a module whose registrations cannot be used is refused`` (name : string, message : string) : unit =
        let exn =
            Assert.Catch (fun () ->
                ImpureGuestDiscovery.registrationsOf (moduleNamed name)
                |> ignore<ImpureRegistration list>
            )

        exn.Message |> shouldContainText message

    [<Test>]
    let ``only marked modules are discovered, in an order that does not depend on the types' order`` () : unit =
        let types = typeof<ImpureRegistration>.Assembly.GetTypes ()

        let names (types : Type[]) : string list =
            ImpureGuestDiscovery.registrationsIn types |> List.map _.Case.FileName

        let discovered = names types
        discovered |> shouldNotEqual []
        discovered |> List.contains "First.cs" |> shouldEqual false
        names (Array.rev types) |> shouldEqual discovered
