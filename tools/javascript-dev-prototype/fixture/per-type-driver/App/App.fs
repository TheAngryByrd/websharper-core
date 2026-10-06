namespace PerTypeApp

open WebSharper
open PerTypeLibrary
open PerTypeResourceSupport

[<JavaScript>]
module Client =
    [<Inline "globalThis.perTypeObserve($message, $entry)">]
    let publish (message: string) (entry: string) = ()

    let identity (value: int) = value

    [<SPAEntryPoint>]
    let main () =
        publish (Greeting.Message()) ("entry-baseline" + Alpha.Value())
