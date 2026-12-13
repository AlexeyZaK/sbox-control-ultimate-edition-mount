// Metadata s&box expects on a precompiled mount assembly (engine/Sandbox.Engine/Game/Mount/Directory.cs,
// LoadAssemblies: the "Ident" entry is required; the rest matches what the in-engine compiler stamps,
// cf. the shipped package.local.doom.dll).
using System.Reflection;

[assembly: AssemblyMetadata( "Ident", "local.control" )]
[assembly: AssemblyMetadata( "EngineVersion", "39" )]
[assembly: AssemblyMetadata( "EngineMinorVersion", "1" )]
