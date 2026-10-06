namespace BundleApp

open WebSharper
open BundleLibrary

type PublicState = { Text: string }

[<JavaScript>]
module Client =
    [<Inline "globalThis.prototypeMessage = $value">]
    let publish (value: string) = ()

    [<SPAEntryPoint>]
    let main () =
        publish (Greeting.Message())
