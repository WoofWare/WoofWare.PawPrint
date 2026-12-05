namespace WoofWare.PawPrint

/// The newline a CoreLib image's own `Environment.NewLine` answers.
[<RequireQualifiedAccess>]
module CoreLibNewLine =

    /// <summary>
    /// The string <c>System.Environment.get_NewLine</c> in <paramref name="corelib" /> returns, read
    /// from its body, or why it cannot be read.
    /// </summary>
    /// <remarks>
    /// CoreLib is compiled per target, so the answer is a fact of the image ("\n" in a Unix CoreLib,
    /// "\r\n" in a Windows one), not of the machine reading it. The constant it is compiled from is
    /// trimmed from shipped images, leaving the getter's body, <c>ldstr S; ret</c>, as the only record
    /// of it; any other body is refused, naming what was found.
    /// </remarks>
    let ofCoreLib (corelib : DumpedAssembly) : Result<string, string> =
        let where = $"System.Environment.get_NewLine in %s{corelib.Name.FullName}"

        match corelib.TryGetTopLevelTypeDef "System" "Environment" with
        | None -> Error $"%s{corelib.Name.FullName} defines no System.Environment"
        | Some environment ->

        match
            environment.Methods
            |> List.filter (fun m -> m.Name = "get_NewLine" && m.IsStatic)
        with
        | [ getter ] ->
            match getter.Body with
            | MethodBody.Il body ->
                match body.Instructions with
                | [ IlOp.UnaryStringToken (UnaryStringTokenIlOp.Ldstr, StringOperand.FromMetadata token), _
                    IlOp.Nullary NullaryIlOp.Ret, _ ] when token.SourceAssembly.FullName = corelib.Name.FullName ->
                    Ok (corelib.Strings token.Token)
                | instructions ->
                    let found = instructions |> List.map (fst >> string) |> String.concat "; "
                    Error $"%s{where} is `%s{found}`, not `ldstr S; ret`"
            | other -> Error $"%s{where} has no ordinary IL body: %O{other}"
        | getters -> Error $"%s{where}: expected exactly one static getter, found %d{getters.Length}"
