module PackedOutput

type File =
    {
        path: string
        sha256: string
        bytes: int
    }

type Limits =
    {
        MaximumFiles: int
        MaximumPathBytes: int
        MaximumHeaderBytes: int
        MaximumPackBytes: int
    }

type Pack

val defaultLimits: Limits
val create: limits: Limits -> resources: (string * byte[])[] -> Result<Pack, string>
val files: pack: Pack -> File list
val content: pack: Pack -> byte[]
