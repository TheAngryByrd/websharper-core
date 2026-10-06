namespace PerTypeLibrary

open WebSharper

[<Class; JavaScript>]
type Greeting =
    static member Message: unit -> string
