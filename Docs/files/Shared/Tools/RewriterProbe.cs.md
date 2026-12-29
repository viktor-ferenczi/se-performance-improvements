# `Shared/Tools/RewriterProbe.cs`

*Runs the mod-rewriting plugins on a sample script, so a changed setting of theirs changes the compilation cache keys.*

|  |  |
| --- | --- |
| **Module** | [Shared Tools & Data Structures](../../../modules/tools.md) |
| **Source** | [`RewriterProbe.cs`](../../../../Shared/Tools/RewriterProbe.cs) |
| **Kind** | Internal class `RewriterProbe` |
| **Role** | Compilation cache-key component |

## Purpose

Bugfixes rewrites scripts only while its `IsolateMathStatics` setting is on. The cache key covered the code of the rewriters but not their settings, so scripts cached before the setting was switched stayed as they were (SE-3327). The probe calls each rewriter's `Rewrite` on a sample that writes a static field of VRage.Math and hashes the text of the resulting syntax trees. File paths, references and line ends are left out, so servers sharing or copying a cache get the same hash.

- **When:** at the first key for each target (mod or in-game script) in each world. Rewriters may not be ready earlier, and Bugfixes logs a line for every rewrite, so it isn't done for every script. A setting that takes effect in a running game is noticed at the next world load. Bugfixes applies its settings only after a restart.
- **Failure:** if a rewriter throws or returns no compilation, or the sample itself doesn't compile, nothing is read from or written to the cache until the next world load, and the error is logged once. Leaving the rewriter out of the key instead could store files under the wrong key, which would then be used until the next update.
- **Thread:** the sample runs on a thread of its own, because rewriters keep data of the current compilation in thread static fields.

The loader's own chain of rewriters is not used, because it disables a rewriter that throws.

A setting is only noticed if it changes what happens to the sample. Extend `Sample` for other rewriters; that changes the keys.

## References

- [`ModRewriterVersions.cs`](ModRewriterVersions.cs.md) — the caller.
- [`ScriptCacheKey.cs`](ScriptCacheKey.cs.md) — makes the hash.
- [`MyScriptCompilerPatch.cs`](../Patches/ScriptCompiler/MyScriptCompilerPatch.cs.md) — the cache the key is for.

---

*[Handbook](../../../TOC.md) · [Module: Shared Tools & Data Structures](../../../modules/tools.md) · [Index](../../../Index.md)*
