using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using Shared.Config;
using Shared.Plugin;
using Shared.Tools;
using VRage;
using VRage.Utils;

namespace Shared.Patches
{
    // MyTexts.Get returns the localized text of an id as the language package's cached
    // StringBuilder. Before that it turns the text into a string and runs the placeholder
    // regex ("{CONTROL:...}" and the like) over it, every call, although almost no text has a
    // placeholder. The HUD looks up texts for every marker every frame, and a server looks
    // them up for weather and other session components.
    //
    // This remembers which of the package's StringBuilders came back from Get unchanged, so
    // had no placeholder, and returns those right away. The memory is keyed on the
    // StringBuilder object and the regex: reloading the language makes new StringBuilders,
    // and registering a new placeholder makes a new regex, so neither can return a stale text.
    [HarmonyPatch(typeof(MyTexts))]
    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [SuppressMessage("ReSharper", "UnusedMember.Local")]
    [SuppressMessage("ReSharper", "UnusedType.Global")]
    public static class MyTextsPatch
    {
        private static IPluginConfig Config => Common.Config;

        // Applied only while the option is on, see OptionalPatch
        private static readonly OptionalPatch Optional = new OptionalPatch(
            typeof(MyTextsPatch),
            () => Config.Enabled && Config.FixMemory
        );

        private static bool Prepare() => Optional.Prepare();

        public static void Update() => Optional.Update();

        private static readonly AccessTools.FieldRef<MyLocalizationPackage> Package =
            AccessTools.StaticFieldRefAccess<MyLocalizationPackage>(
                AccessTools.Field(typeof(MyTexts), "m_package")
            );

        private static readonly AccessTools.FieldRef<MyStringId> Variant =
            AccessTools.StaticFieldRefAccess<MyStringId>(
                AccessTools.Field(typeof(MyTexts), "m_selectedVariant")
            );

        private static readonly AccessTools.FieldRef<Regex> TextReplace =
            AccessTools.StaticFieldRefAccess<Regex>(
                AccessTools.Field(typeof(MyTexts), "m_textReplace")
            );

        // Read-only, set by the game's static constructor
        private static readonly bool CheckMissingTexts = (bool)
            AccessTools.Field(typeof(MyTexts), "m_checkMissingTexts").GetValue(null);

        private sealed class Plain
        {
            public Regex CheckedWith;
        }

        private static readonly ConditionalWeakTable<StringBuilder, Plain> Checked =
            new ConditionalWeakTable<StringBuilder, Plain>();

        [HarmonyPrefix]
        [HarmonyPatch(nameof(MyTexts.Get), typeof(MyStringId))]
        [EnsureCode("6d5ff321")]
        private static bool GetPrefix(
            MyStringId id,
            ref StringBuilder __result,
            out StringBuilder __state
        )
        {
            __state = null;
            var package = Package();
            var regex = TextReplace();
            if (
                CheckMissingTexts
                || package == null
                || regex == null
                || !package.TryGetStringBuilder(id, Variant(), out var text)
            )
                return true;

            if (Checked.TryGetValue(text, out var plain) && plain.CheckedWith == regex)
            {
                __result = text;
                return false;
            }

            // Let the game check it, the postfix remembers the outcome
            __state = text;
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(MyTexts.Get), typeof(MyStringId))]
        private static void GetPostfix(StringBuilder __result, StringBuilder __state)
        {
            // Get returns the package's own StringBuilder only if the regex replaced nothing
            if (__state != null && ReferenceEquals(__result, __state))
                Checked.GetOrCreateValue(__state).CheckedWith = TextReplace();
        }
    }
}
