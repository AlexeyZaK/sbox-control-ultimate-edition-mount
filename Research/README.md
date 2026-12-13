# Research

Notes and work-in-progress mounts that are not part of the Control mount itself.

| Folder | What it is | State |
|---|---|---|
| `alan_wake_notes.md`, `exe_*.txt/md`, `cid_table.tsv`, `staticobject_schema.md` | Northlight engine reverse-engineering notes behind the Control mount | reference |
| `GtaIVMount/` | GTA IV mount (RAGE `.img`/`.rpf`, `.wdr`/`.wdd` drawables, `.wtd` textures, `.ipl`/`.ide` placement, streaming) | loads the whole city on a real install: 258 archives, ~30k models, ~176k instances |
| `DishonoredMount/` | Dishonored mount (UE3 801/30: packages, LZO, static meshes, textures incl. `.tfc`, material instances, levels) | iterating on real-install logs: geometry + textures load, BSP / skeletal meshes not yet |

Each mount folder is self-contained: `Build/` (csproj that produces the precompiled mount dll), `Code/`, `Assets/shaders/`,
`dist/mounts/<Game>/` (what gets zipped for users, minus the dll), `Tests/FormatTests/` (synthetic fixtures + checks).
Build: `cd Build && dotnet build -c Release` (needs the s&box reference assemblies, see each README).
