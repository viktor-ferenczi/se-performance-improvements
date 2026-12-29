# `Shared/Tools/ModRewriterVersions.cs`

*Detects the loaded mod-rewriting plugins and hashes their names and content IDs, so the code of each rewriter contributes to the mod and in-game script compilation cache keys.*

|  |  |
| --- | --- |
| **Module** | [Shared Tools & Data Structures](../../../modules/tools.md) |
| **Source** | [`ModRewriterVersions.cs`](../../../../Shared/Tools/ModRewriterVersions.cs) (209 lines) |
| **Kind** | Static class `ModRewriterVersions` |
| **Role** | Compilation cache-key component |

## Purpose

[`MyScriptCompilerPatch.cs`](../Patches/ScriptCompiler/MyScriptCompilerPatch.cs.md) caches compiled mod and in-game script assemblies on disk, keyed by a hash of the script sources, the .NET runtime, the game version and the compilation symbols (see [world-loading](../../../modules/world-loading.md)). Some plugins, like dotnet-compat, linux-compat and Bugfixes, rewrite mod scripts before compilation, so the compiled assembly depends on their code too. Without this class, upgrading a rewriter would keep serving cached assemblies produced by the old build. `TryGetKeyPart` returns the rewriters' part of the key, empty when none are loaded.

Detection uses the loaders' own contract instead of their bookkeeping: Pulsar and Magnetar wire up rewriting by looking for a method named `Rewrite` on a plugin's main type, the one implementing `VRage.Plugins.IPlugin`. `FindModRewriters` scans every loaded non-dynamic assembly for such types, matching the interface by name so the declaring game assembly is not loaded (on the dedicated server this runs from the preloader hook, before the game starts) and enumerating types tolerantly for assemblies with unresolvable references. Each matching assembly contributes its name, without a random suffix, and its content ID once, from [`RewriterIdentity.cs`](RewriterIdentity.cs.md), which stays the same when a plugin is rebuilt from unchanged source. The name is part of the key because a compiled mod references its rewriter by name. `Initialize` also has `RewriterIdentity` resolve those references to the loaded rewriters, so the cached assemblies still load after a restart or such a rebuild. When no plugin declares `Rewrite`, the scan falls back to [`LegacyModRewriters.cs`](LegacyModRewriters.cs.md) for the compat builds loaded by old Pulsar and Magnetar releases.

What a rewriter does can also depend on its settings, so the key part includes what it makes of a sample script, see [`RewriterProbe.cs`](RewriterProbe.cs.md). LinuxCompat and DotNetCompat are recognized by a type of theirs and not probed. Where only they are loaded, the keys are the same as in 1.24.3.

`Initialize` fails hard by design. If not a single `IPlugin` implementation is found, the scan ran before the plugin assemblies were loaded or the contract moved, and the exception propagates to the loader, which logs it as an ERROR and reports the plugin as failed. Silently skipping would poison the compilation caches with wrongly keyed entries. It is idempotent because the dedicated server calls it twice: from [`Preloader.cs`](../../ServerPlugin/Preloader.cs.md)`.Finish` (detection only, before the game log exists) and again from [`Common.cs`](../Plugin/Common.cs.md)`.SetPlugin`, which then calls `LogVersions` once a logger is available. The client only has the `SetPlugin` call.

## Key members

| Member | Kind | Description |
| --- | --- | --- |
| `Hash` | `static byte[]` property | SHA1 over the names and content IDs of the loaded rewriter assemblies, sorted by content ID; null when none are loaded. |
| `Initialize()` | Static method | Idempotent; runs `FindModRewriters`, sorts by content ID, hashes the names and content IDs, installs the resolver and records the descriptions. Throws if no `IPlugin` implementation is loaded at all. |
| `TryGetKeyPart(...)` | Static method | `Hash` as text plus the result of the probe for the given script target. False if the probe failed; the script is then compiled without the cache. |
| `LogVersions(IPluginLogger)` | Static method | Logs the detected rewriters, or that none are loaded; deferred until a logger exists. |
| `FindModRewriters()` | Private static method | Scans loaded assemblies for concrete `IPlugin` types declaring a `Rewrite` method; one `(Assembly, ContentId, Description)` per assembly. Falls back to `LegacyModRewriters.Find()` when empty. |
| `GetLoadableTypes(Assembly)` | Private static method | `assembly.GetTypes()` tolerant of `ReflectionTypeLoadException`, yielding only the types that did load. |
| `PluginInterfaceName` / `RewriteMethodName` | `const string` | `"VRage.Plugins.IPlugin"` and `"Rewrite"`, the loader contract matched by name. |

## References

- [`MyScriptCompilerPatch.cs`](../Patches/ScriptCompiler/MyScriptCompilerPatch.cs.md) — adds the key part to the compilation cache key in `GetScriptsHash`.
- [`RewriterIdentity.cs`](RewriterIdentity.cs.md) — the content IDs, and the resolver for cached mods.
- [`RewriterProbe.cs`](RewriterProbe.cs.md) — notices changed settings of the rewriters.
- [`LegacyModRewriters.cs`](LegacyModRewriters.cs.md) — the fallback for compat builds predating the `Rewrite` hook.
- [`Preloader.cs`](../../ServerPlugin/Preloader.cs.md) — first call to `Initialize` on the dedicated server, from the loader's post-hook.
- [`Common.cs`](../Plugin/Common.cs.md) — `SetPlugin` calls `Initialize` (client) or re-enters it idempotently (server), then `LogVersions`.
- [`IPluginLogger.cs`](../Logging/IPluginLogger.cs.md) — the logger `LogVersions` writes to.
- [world-loading](../../../modules/world-loading.md) — the compilation cache this key protects.

---

*[Handbook](../../../TOC.md) · [Module: Shared Tools & Data Structures](../../../modules/tools.md) · [Index](../../../Index.md)*
