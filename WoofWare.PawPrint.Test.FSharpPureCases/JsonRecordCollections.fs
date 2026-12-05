/// System.Text.Json round-trips an F# record whose fields are F# collections and arrays. STJ asks
/// every type it meets for a parameterless constructor, array types included.
module JsonRecordCollections

open System.Text.Json

type Inner =
    {
        X : int
        Tags : string list
    }

type Holder =
    {
        Items : int list
        Names : Set<string>
        Counts : Map<string, int>
        Weights : float array
        Inners : Inner array
    }

let main (_argv : string array) : int =
    let holder =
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

    let json = JsonSerializer.Serialize holder

    let expected =
        """{"Items":[1,2,3],"Names":["y","z"],"Counts":{"j":2,"k":1},"Weights":[1.5,-0.25],"Inners":[{"X":2,"Tags":["p"]}]}"""

    if json <> expected then
        System.Console.WriteLine json
        1
    else

    let back = JsonSerializer.Deserialize<Holder> json

    if isNull (box back) then 2
    elif back.Items <> holder.Items then 3
    elif back.Names <> holder.Names then 4
    elif back.Counts <> holder.Counts then 5
    elif back.Weights <> holder.Weights then 6
    elif back.Inners <> holder.Inners then 7
    else 0
