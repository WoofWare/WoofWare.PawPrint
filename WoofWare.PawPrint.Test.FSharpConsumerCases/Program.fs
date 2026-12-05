/// Scenarios from FSharp.SystemTextJson, one per argument, each run by TestFSharpConsumerCases under
/// PawPrint and under real .NET, which compares the two runs' endings and standard output. Each
/// serialises an F# value that stock System.Text.Json cannot, checks the JSON against the text
/// expected, and deserialises it back.
///
/// Exit codes: 0 when the scenario ran as expected; 1 when a value it computed was wrong, with what
/// differed on standard output; 2 for an argument that names no scenario; 3 when a scenario threw,
/// with the exception on standard output. The argument `list` prints every scenario's name, one per
/// line, in the order the fixture states them.
///
/// Every line a scenario prints must be the same in every process: real .NET randomises string
/// hashing per process, so nothing here prints in the order of a hashed collection.
module Program

open System
open System.Text.Json
open System.Text.Json.Serialization

type Shape =
    | Circle of radius : float
    | Rect of width : float * height : float
    | Empty

type Wrapper = | Wrapper of string

type Inner =
    {
        X : int
        Tags : string list
    }

type WithOption =
    {
        Name : string
        Nick : string option
        Score : int voption
    }

type Holder =
    {
        Items : int list
        Names : Set<string>
        Counts : Map<string, int>
        Weights : float array
        Inners : Inner array
    }

/// A value a scenario computed was not the one it expected.
exception CheckFailed of string

/// Serializer options with FSharp.SystemTextJson's converter, configured by `fsharp`.
let private options (fsharp : JsonFSharpOptions) : JsonSerializerOptions =
    let options = JsonSerializerOptions ()
    options.Converters.Add (JsonFSharpConverter fsharp)
    options

/// Serialise `value` under the converter configured by `fsharp`, print the JSON, check it is
/// `expected`, and check it deserialises back to `value`. Each scenario's `expected` is one stock
/// System.Text.Json would not write, so a scenario fails if the converter is not used.
let private roundTripWith<'a when 'a : equality> (fsharp : JsonFSharpOptions) (value : 'a) (expected : string) : int =
    let options = options fsharp
    let json = JsonSerializer.Serialize (value, options)
    Console.WriteLine json

    if json <> expected then
        raise (CheckFailed $"serialised as %s{json}, expected %s{expected}")

    let back = JsonSerializer.Deserialize<'a> (json, options)

    if back <> value then
        raise (CheckFailed $"deserialised as %A{back}, expected %A{value}")

    Console.WriteLine "round-trip equal"
    0

let private roundTrip<'a when 'a : equality> (value : 'a) (expected : string) : int =
    roundTripWith (JsonFSharpOptions.Default ()) value expected

let private union () : int =
    roundTrip
        [ Circle 1.0 ; Rect (2.0, 3.0) ; Empty ]
        """[{"Case":"Circle","Fields":[1]},{"Case":"Rect","Fields":[2,3]},{"Case":"Empty"}]"""

let private singleCase () : int = roundTrip (Wrapper "w") "\"w\""

let private result () : int =
    roundTrip [ Ok 5 ; Error "no" ] """[{"Case":"Ok","Fields":[5]},{"Case":"Error","Fields":["no"]}]"""

/// Options unwrapped, and a `None` field left out, where stock System.Text.Json writes `null`.
let private option () : int =
    roundTripWith
        (JsonFSharpOptions.Default().WithSkippableOptionFields true)
        [
            {
                Name = "a"
                Nick = Some "b"
                Score = ValueSome 3
            }
            {
                Name = "c"
                Nick = None
                Score = ValueNone
            }
        ]
        """[{"Name":"a","Nick":"b","Score":3},{"Name":"c"}]"""

let private tuple () : int =
    roundTrip (1, "one", true) """[1,"one",true]"""

let private mapIntKey () : int =
    roundTrip (Map.ofList [ 2, "b" ; 1, "a" ]) """[[1,"a"],[2,"b"]]"""

/// F# collections, with the string-keyed map as an array of pairs, where stock System.Text.Json
/// writes an object.
let private collections () : int =
    roundTripWith
        (JsonFSharpOptions.Default().WithMapFormat MapFormat.ArrayOfPairs)
        {
            Items = [ 1 ; 2 ; 3 ]
            Names = Set.ofList [ "z" ; "y" ]
            Counts = Map.ofList [ "k", 1 ; "j", 2 ]
            Weights = [| 1.5 ; -0.25 |]
            Inners =
                [|
                    {
                        X = 2
                        Tags = [ "p" ]
                    }
                |]
        }
        """{"Items":[1,2,3],"Names":["y","z"],"Counts":[["j",2],["k",1]],"Weights":[1.5,-0.25],"Inners":[{"X":2,"Tags":["p"]}]}"""

/// A union case the type does not have is refused as malformed JSON, naming the case.
let private unknownCase () : int =
    try
        JsonSerializer.Deserialize<Shape> ("""{"Case":"Triangle"}""", options (JsonFSharpOptions.Default ()))
        |> fun shape -> raise (CheckFailed $"deserialised an unknown case as %A{shape}")
    with :? JsonException as e ->
        Console.WriteLine $"refused: %s{e.GetType().FullName}: %s{e.Message}"

        if not (e.Message.Contains "Triangle") then
            raise (CheckFailed "the refusal does not name the unknown case Triangle")

        0

let private scenarios : (string * (unit -> int)) list =
    [
        "fsjson-union", union
        "fsjson-single-case", singleCase
        "fsjson-result", result
        "fsjson-option", option
        "fsjson-tuple", tuple
        "fsjson-map-int-key", mapIntKey
        "fsjson-collections", collections
        "fsjson-unknown-case", unknownCase
    ]

[<EntryPoint>]
let main (argv : string array) : int =
    match argv with
    | [| "list" |] ->
        for name, _ in scenarios do
            Console.WriteLine name

        0
    | [| name |] ->
        match scenarios |> List.tryFind (fun (scenario, _) -> scenario = name) with
        | None ->
            Console.WriteLine $"unknown scenario %s{name}"
            2
        | Some (_, run) ->
            try
                run ()
            with
            | CheckFailed message ->
                Console.WriteLine $"CHECK FAILED: %s{message}"
                1
            | e ->
                Console.WriteLine $"GUEST EXCEPTION %s{e.GetType().FullName}: %s{e.Message}"
                3
    | _ ->
        Console.WriteLine $"expected one argument, a scenario's name or `list`; got %d{argv.Length}"
        2
