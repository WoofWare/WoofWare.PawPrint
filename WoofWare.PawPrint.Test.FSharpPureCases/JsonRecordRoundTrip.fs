module JsonRecordRoundTrip

open System.Text.Json

type Person =
    {
        Name : string
        Age : int
    }

/// Serialise an F# record with `System.Text.Json` and deserialise it back. An F# record has no
/// parameterless constructor and its properties have no setters, so deserialisation goes through
/// the record's one public constructor, matching JSON properties to its parameters by name.
///
/// Each failure gets its own exit code so a partial implementation is distinguishable from a
/// total one.
let main (_argv : string array) : int =
    let person =
        {
            Name = "Alice"
            Age = 42
        }

    let json = JsonSerializer.Serialize person

    if json <> """{"Name":"Alice","Age":42}""" then
        System.Console.WriteLine json
        1
    else

    let back = JsonSerializer.Deserialize<Person> json

    if isNull (box back) then 2
    elif back.Name <> "Alice" then 3
    elif back.Age <> 42 then 4
    elif back <> person then 5
    else 0
