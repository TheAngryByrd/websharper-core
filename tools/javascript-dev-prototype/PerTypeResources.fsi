module PerTypeResources

open System
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools

type DependencyOutputOptions =
    {
        SourceMap: bool
        TypeScript: bool
        TypeScriptDeclaration: bool
    }

module DependencyOutputOptions =
    val ofConfigurations: source: WsConfig -> entry: WsConfig -> DependencyOutputOptions

type ReferenceInputs =
    {
        Assemblies: FrontEnd.Assembly list
        Metadata: (string * WebSharper.Core.Metadata.Info) list
        EditableAssemblyName: string
        OutputOptions: DependencyOutputOptions
    }

type SourceInputs =
    {
        Config: WsConfig
        Compilation: Compilation
        Resources: FrontEnd.GeneratedResources
        WorkerScripts: (string * string) list
    }

type EntryPointInputs =
    {
        Config: WsConfig
        Compilation: Compilation
        CurrentMetadata: WebSharper.Core.Metadata.Info
    }

type Request =
    {
        Source: SourceInputs
        EntryPoint: EntryPointInputs
    }

type Output =
    {
        Files: (string * byte[])[]
        OrderedEntryModules: string list
        HeaderHtmlPath: string
        HeaderJavaScriptPath: string
        StyleSheetPath: string
        ResourceContractFingerprint: string
    }

type Error =
    | UnsupportedConfiguration of string
    | ResourceFailure of string
    | CompilationFailure of string

type Session

val createSession: ReferenceInputs -> Result<Session, Error list>

val generate:
    logger: LoggerBase ->
    observeStage: (string -> TimeSpan -> unit) ->
    session: Session ->
    request: Request ->
        Result<Output, Error list>
