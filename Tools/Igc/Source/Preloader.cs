using System;
using HarmonyLib;
using Sandbox;
using Sandbox.Definitions;

// Magnetar discovers this class by its unqualified name.
public static class Preloader
{
    internal static bool TouchEarly => Environment.GetEnvironmentVariable("IGC_EARLY") == "1";
    internal static MyDefinitionManager EarlyManager;

    public static void Finish()
    {
        if (!TouchEarly)
            return;

        new Harmony("IgcProbe.Early").Patch(
            AccessTools.Method(typeof(MyInitializer), nameof(MyInitializer.InvokeBeforeRun)),
            postfix: new HarmonyMethod(typeof(Preloader), nameof(TouchDefinitions))
            {
                before = new[] { "Performance.Bootstrap" },
            }
        );
    }

    private static void TouchDefinitions()
    {
        EarlyManager = MyDefinitionManager.Static;
        var index = EarlyManager.m_definitions.m_factionDefinitionsByTag;
        if (
            index.Count != 0
            || !ReferenceEquals(index.Comparer, StringComparer.InvariantCultureIgnoreCase)
        )
            throw new InvalidOperationException("Expected an empty, unpatched definition index");
        Console.WriteLine("IgcProbe: touched empty definition index before Performance");
    }
}
