# `Shared/Tools/RewriterIdentity.cs`

*Content ID of a rewriter plugin that survives a rebuild from unchanged source, and the resolver that lets cached mods find the loaded rewriters.*

|  |  |
| --- | --- |
| **Module** | [Shared Tools & Data Structures](../../../modules/tools.md) |
| **Source** | [`RewriterIdentity.cs`](../../../../Shared/Tools/RewriterIdentity.cs) |
| **Kind** | Internal static class `RewriterIdentity` |
| **Role** | Compilation cache-key component |

## Purpose

Magnetar, and Pulsar before 2.5, compile plugins non-deterministically under a random assembly name, so a rebuild from the same source gets a new name, MVID and timestamp. The name also changes the layout of the string heap, which moves the string offsets in the metadata tables, so hashing the file does not work. Quasar's cluster preparation always rebuilds, because it works in a new folder every time, hub-pinned plugins included. Keying the compilation cache on the MVID recompiled every mod on each deployment.

`ContentId` hashes what the code depends on and leaves out the name: the section holding the method bodies, field data and resources without the metadata, the blob and user string heaps, and the metadata tables with strings in place of their offsets. It leaves out the assembly and module rows except for the version. A file it cannot read falls back to the MVID, which only costs recompilations.

Reusing a compiled mod also needs its references to resolve: linux-compat emits calls to its shims, so a compiled mod references the linux-compat assembly by name. `ResolveRewriters` installs an `AssemblyResolve` handler for that. It covers both ways the loaders name plugins:

- **Random names** (Magnetar, Pulsar before 2.5): `Name_xxxxxxxx.xxx` maps to the loaded rewriter of the same `Name`, whichever build the mod was compiled against. The content ID has already guaranteed that the code is the same.
- **Fixed names** (Pulsar 2.5 names a plugin's assembly after a hash of its ID): the name maps to the loaded rewriter with that name. Pulsar loads each plugin into its own load context, and 2.5.1 resolves a rewriter only for the scripts it rewrote in the running game. Without the handler, a mod loaded from the cache fails with a `FileNotFoundException`, and the world doesn't load (DIS-0258).

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `ContentId(Assembly)` / `ContentId(byte[])` | Static methods | The first 16 bytes of the SHA1 described above, as a `Guid`. |
| `ResolveRewriters(rewriters)` | Static method | Installs the `AssemblyResolve` handler for the loaded rewriters. |
| `StableNameOf(assemblyName)` | Static method | The name references are matched by: without the random suffix if it has one, otherwise unchanged. |
| `PluginNameOf(assemblyName)` | Static method | The name without the random suffix, null if it has none. |

## References

- [`ModRewriterVersions.cs`](ModRewriterVersions.cs.md) and [`LegacyModRewriters.cs`](LegacyModRewriters.cs.md) — the callers.
- [`MyScriptCompilerPatch.cs`](../Patches/ScriptCompiler/MyScriptCompilerPatch.cs.md) — loads the compiled mods, whose references the handler resolves.

---

*[Handbook](../../../TOC.md) · [Module: Shared Tools & Data Structures](../../../modules/tools.md) · [Index](../../../Index.md)*
