namespace WoofWare.PawPrint.Test

open System
open System.Reflection

/// Marks a module that registers guests of `sourcesImpure`. The module declares
/// `registrations : unit -> ImpureRegistration list`, which gives at least one registration, and
/// `TestImpureCases` runs them with no list naming the module.
///
/// Such a module is in an F# file beside its guests, which the project compiles by a wildcard. The
/// files are compiled in no particular order, so none may refer to another: what several need goes in
/// a file the project names, before the wildcard.
[<AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)>]
type ImpureGuestsAttribute () =
    inherit Attribute ()

/// Finding the modules that `ImpureGuestsAttribute` marks.
[<RequireQualifiedAccess>]
module ImpureGuestDiscovery =

    /// What `guests`, a module `ImpureGuestsAttribute` marks, registers. Fails if the module does not
    /// declare `registrations` as the attribute says, or registers nothing.
    let registrationsOf (guests : Type) : ImpureRegistration list =
        let declared =
            guests.GetMethod ("registrations", BindingFlags.Public ||| BindingFlags.Static, Type.EmptyTypes)
            |> Option.ofObj
            |> Option.filter (fun method -> method.ReturnType = typeof<ImpureRegistration list>)

        match declared with
        | None ->
            failwith
                $"%s{guests.FullName} is marked ImpureGuests, but does not declare a public `registrations : unit -> ImpureRegistration list`"
        | Some method ->

        let registrations = method.CreateDelegate<Func<ImpureRegistration list>>().Invoke ()

        if registrations.IsEmpty then
            failwith $"%s{guests.FullName} is marked ImpureGuests, but registers no guest"

        registrations

    /// What every marked module among `types` registers, in an order that does not depend on that of
    /// `types`.
    let registrationsIn (types : Type seq) : ImpureRegistration list =
        types
        |> Seq.filter (fun candidate -> candidate.IsDefined (typeof<ImpureGuestsAttribute>, false))
        |> Seq.sortWith (fun a b -> String.CompareOrdinal (a.FullName, b.FullName))
        |> Seq.collect registrationsOf
        |> List.ofSeq
