using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Shared.Logging;
using VRage.Scripting;

namespace Shared.Tools;

// Some plugins rewrite mod scripts before compilation, so the compiled assembly depends on
// their code as well, not only on the script source code and the game version. The code of each
// such plugin must therefore contribute to the compilation cache keys, otherwise upgrading one of
// them would keep serving assemblies from the cache which were rewritten by the old build.
// Rebuilding one from unchanged source keeps the keys, see RewriterIdentity.
// What they do can depend on their settings as well, see RewriterProbe.
public static class ModRewriterVersions
{
    // The plugin interface implemented by every plugin main type, matched by name to avoid
    // loading the game assembly which declares it (Initialize runs from the preloader hook
    // on the dedicated server, before the game starts).
    private const string PluginInterfaceName = "VRage.Plugins.IPlugin";

    // The mod rewriting hook, see FindModRewriters
    private const string RewriteMethodName = "Rewrite";

    private const BindingFlags DeclaredMembers =
        BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    // SHA1 over the names and content IDs of the loaded mod rewriting plugin assemblies.
    // Null if none of them are loaded, keeping the cache keys unchanged in that case.
    public static byte[] Hash { get; private set; }

    // Rewriters without settings that change the compiled script, recognized by a type of theirs
    // because Pulsar 2.5 names plugin assemblies after a hash. They need no probe, which keeps the
    // cache keys of 1.24.3 where only these are loaded: LinuxCompat and DotNetCompat.
    private static readonly string[] MarkerTypesWithoutProbe =
    {
        "ClientPlugin.Rewriter.WindowsSemanticsRewriter",
        "ClientPlugin.Rewriter.StringHashRewriter",
        "ServerPlugin.Rewriter.StringHashRewriter",
    };

    private static readonly RewriterProbe probe = new();

    // Human readable form of what was hashed, kept for LogVersions
    private static string rewriterDescriptions;

    private static bool initialized;

    // Detects the loaded mod rewriting plugins and captures the hash of their names and
    // content IDs. Throws on any failure, terminating plugin initialization: the exception is caught by
    // Pulsar/Magnetar, logged as an ERROR and reported. Failing hard is deliberate, silently
    // skipping the rewriters would poison the compilation caches with wrongly keyed entries.
    //
    // Must be called before any mod or script compilation. No logging here: on the dedicated
    // server this runs from the preloader hook, before the game log exists (see LogVersions).
    // Idempotent, because the dedicated server calls it again on the Init fallback path.
    public static void Initialize()
    {
        if (initialized)
            return;
        initialized = true;

        var rewriters = FindModRewriters();
        if (rewriters.Count == 0)
            return;

        rewriters.Sort((a, b) => a.ContentId.CompareTo(b.ContentId));

        // With the names: a cached mod references its rewriter by name, which can differ for the same
        // content (another loader version, or a development folder instead of the hub)
        var identities = string.Join(
            "\n",
            rewriters.Select(r =>
                $"{RewriterIdentity.StableNameOf(r.Assembly.GetName().Name)} {r.ContentId:D}"
            )
        );
        using (var sha1 = SHA1.Create())
            Hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(identities));

        RewriterIdentity.ResolveRewriters(rewriters.Select(r => r.Assembly));

        rewriterDescriptions = string.Join("; ", rewriters.Select(r => r.Description));
    }

    // The rewriters' part of the cache keys: their code and what they do with their current settings.
    // Not known in Initialize yet, that can be too early to run code of other plugins. False if a
    // script has to be compiled without the cache, see RewriterProbe.
    public static bool TryGetKeyPart(
        MyApiTarget target,
        object world,
        IEnumerable<MetadataReference> references,
        IPluginLogger log,
        out string keyPart
    )
    {
        keyPart = Hash == null ? "" : BitConverter.ToString(Hash);
        if (!probe.TryGetResult(target, world, references, log, out var probed))
            return false;

        if (probed != "")
            keyPart += "\n" + probed;
        return true;
    }

    // Logs what Initialize detected, once a working logger is available
    public static void LogVersions(IPluginLogger log)
    {
        if (rewriterDescriptions != null)
            log.Info(
                "Mod rewriting plugins included in the compilation cache keys: {0}",
                rewriterDescriptions
            );
        else
            log.Info(
                "No mod rewriting plugins are loaded, compilation cache keys are not affected"
            );
    }

    // Pulsar and Magnetar wire up mod rewriting by looking for a method named Rewrite declared
    // on the plugin's main type, the one implementing IPlugin (PluginInstance.DependencyInject
    // in their loaders). That contract is detected here directly, on the loaded types, instead
    // of reflecting into the loader's own bookkeeping, whose layout differs between the two and
    // changes between releases.
    private static List<(Assembly Assembly, Guid ContentId, string Description)> FindModRewriters()
    {
        var rewriters = new List<(Assembly Assembly, Guid ContentId, string Description)>();
        var pluginTypeCount = 0;

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
                continue;

            foreach (var type in GetLoadableTypes(assembly))
            {
                if (type.IsInterface || type.IsAbstract)
                    continue;

                if (!type.GetInterfaces().Any(i => i.FullName == PluginInterfaceName))
                    continue;

                pluginTypeCount++;

                // GetMethods instead of GetMethod, the latter would throw on overloads
                var methods = type.GetMethods(DeclaredMembers)
                    .Where(m => m.Name == RewriteMethodName)
                    .ToList();
                if (methods.Count == 0)
                    continue;

                var contentId = RewriterIdentity.ContentId(assembly);
                var name = assembly.GetName();
                rewriters.Add(
                    (
                        assembly,
                        contentId,
                        $"{name.Name ?? "unknown"} {name.Version?.ToString() ?? "unknown"} {type.FullName} {contentId:D}"
                    )
                );

                // The loaders don't call an overloaded one
                if (
                    methods.Count == 1
                    && !MarkerTypesWithoutProbe.Any(t => assembly.GetType(t, false) != null)
                )
                    probe.Add(RewriterIdentity.StableNameOf(name.Name), methods[0]);

                // One entry per assembly, no matter how many plugin types it declares
                break;
            }
        }

        // This plugin itself implements IPlugin, so not finding a single implementation means
        // the detection ran before the plugin assemblies were loaded, or the interface moved.
        if (pluginTypeCount == 0)
            throw new Exception(
                $"ModRewriterVersions: no {PluginInterfaceName} implementations are loaded; has the loader or the game changed?"
            );

        // LEGACY FALLBACK, remove together with LegacyModRewriters: the old Pulsar and Magnetar
        // releases have no Rewrite hook, the compat plugin builds they load rewrite mod scripts
        // by patching the compiler themselves, so they are recognized by their hook types instead
        if (rewriters.Count == 0)
            rewriters = LegacyModRewriters.Find();

        return rewriters;
    }

    // Assemblies with unresolvable references yield only the types which did load
    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.Where(t => t != null);
        }
    }
}
