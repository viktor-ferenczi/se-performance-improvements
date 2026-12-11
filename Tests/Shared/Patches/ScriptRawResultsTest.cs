using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Shared.Patches;
using Xunit;

namespace Tests.Shared.Patches;

// DIS-0170: a script on a worker thread got a separation charge's component from
// block.Components.TryGet(out IMyDestroyBlockComponent charge). The container is no script
// interface, so it and what it hands out reach the script without a proxy, and charge.Detach()
// ran the game's detach on the worker thread instead of being queued. A call on such a raw game
// object that can hand out an object usable through a script interface keeps the script on the
// main thread.
[Collection(nameof(ScriptPolicy))]
public class ScriptRawResultsTest
{
    // The shape of the game's component API: Components on a script interface hands out the
    // container, which is not one
    private const string Game =
        @"namespace Fake.Ingame
{
    public interface ICharge { void Detach(); }
    public interface IEntity { Fake.Components.IContainer Components { get; } }
}
namespace Fake.Components
{
    public interface IContainer
    {
        bool TryGet<T>(out T component);
        bool TryGet(System.Type type, out ComponentBase component);
        T Get<T>() where T : ComponentBase;
        bool Has<T>() where T : ComponentBase;
    }
    public abstract class ComponentBase
    {
        public IContainer ContainerBase => null;
        public virtual T GetAs<T>() where T : class => this as T;
    }
    public class Sink : ComponentBase { public float Input => 0; }
    public class Charge : ComponentBase, Fake.Ingame.ICharge { public void Detach() { } }
}";

    private const string Table =
        "Fake.Ingame.ICharge.Detach\tqueue\t-\n"
        + "Fake.Ingame.IEntity.Components\tpass\t-\n"
        + "Fake.Components.IContainer.TryGet\tpass\t-\n"
        + "Fake.Components.IContainer.Get\tpass\t-\n"
        + "Fake.Components.IContainer.Has\tpass\t-\n"
        + "Fake.Components.ComponentBase.ContainerBase\tpass\t-\n"
        + "Fake.Components.ComponentBase.GetAs\tpass\t-\n"
        + "Fake.Components.Sink.Input\tpass\t-\n";

    public ScriptRawResultsTest()
    {
        ScriptPolicy.Load(new StringReader(Table));
    }

    private static ScriptEligibility.Result Scan(string body) =>
        ScriptEligibility.Of(
            ScriptRegexEligibilityTest.Script(
                Game,
                "Fake.Ingame.IEntity block = null; Fake.Ingame.ICharge charge; " + body
            )
        );

    // The call of the report: Mother OS SeparationChargeModule
    [Fact]
    public void AComponentByScriptInterfaceKeepsTheScriptOnMain()
    {
        var result = Scan("if (block.Components.TryGet(out charge)) charge.Detach();");
        Assert.False(result.OffMain);
        Assert.Contains("Fake.Components.IContainer.TryGet", result.Blocking);
    }

    [Theory]
    // A generic helper of the script: its type parameter may be a script interface
    [InlineData(
        "bool Find<T>(Fake.Ingame.IEntity e, out T c) => e.Components.TryGet(out c); Find(block, out charge);"
    )]
    // A component base class may be a game object with script interfaces
    [InlineData(
        "Fake.Components.ComponentBase c; block.Components.TryGet(typeof(Fake.Components.Sink), out c);"
    )]
    [InlineData(
        "charge = block.Components.Get<Fake.Components.Sink>().GetAs<Fake.Ingame.ICharge>();"
    )]
    [InlineData("Fake.Components.ComponentBase c; block.Components.TryGet(out c);")]
    [InlineData("object c; block.Components.TryGet(out c);")]
    public void OtherWaysToARawScriptObjectKeepTheScriptOnMain(string body)
    {
        Assert.False(Scan(body).OffMain);
    }

    // Components of game classes without script interfaces are used through their class
    // members, which the scan looks up one by one
    [Theory]
    [InlineData("var input = block.Components.Get<Fake.Components.Sink>().Input;")]
    [InlineData(
        "Fake.Components.Sink sink; if (block.Components.TryGet(out sink)) { var input = sink.Input; }"
    )]
    [InlineData("var has = block.Components.Has<Fake.Components.Sink>();")]
    public void ComponentsWithoutScriptInterfacesStayOffMain(string body)
    {
        var result = Scan(body);
        Assert.True(result.OffMain, string.Join(", ", result.Blocking));
    }

    // The script of the report against the game's own assemblies and the plugin's policy table.
    // Skipped when the game is not installed; SE_BIN64 overrides the Bin64 folder.
    [Fact]
    public void TheReportedScriptKeepsToTheMainThread()
    {
        var bin64 =
            Environment.GetEnvironmentVariable("SE_BIN64")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                OperatingSystem.IsWindows()
                    ? @"C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64"
                    : ".steam/steam/steamapps/common/SpaceEngineers/Bin64"
            );
        if (!File.Exists(Path.Combine(bin64, "Sandbox.Common.dll")))
            return;

        string Script(string body) =>
            "using Sandbox.ModAPI.Ingame; using Sandbox.Game.EntityComponents; "
            + "public class Program { public void Main(IMyTerminalBlock block) { "
            + body
            + " } }";
        var references = new[]
        {
            "Sandbox.Common",
            "Sandbox.Game",
            "VRage",
            "VRage.Game",
            "VRage.Library",
            "VRage.Math",
        }
            .Select(n =>
                (MetadataReference)MetadataReference.CreateFromFile(Path.Combine(bin64, n + ".dll"))
            )
            .ToArray();
        Assembly Load(string name, string body)
        {
            var context = new AssemblyLoadContext(null, isCollectible: true);
            context.Resolving += (c, n) =>
            {
                var file = Path.Combine(bin64, n.Name + ".dll");
                return File.Exists(file) ? c.LoadFromAssemblyPath(file) : null;
            };
            var (bytes, _) = ScriptRegexEligibilityTest.Compile(name, Script(body), references);
            return context.LoadFromStream(new MemoryStream(bytes));
        }

        ScriptPolicy.LoadDefault();
        var charge = ScriptEligibility.Of(
            Load(
                "MotherScript",
                "IMyDestroyBlockComponent charge; if (block.Components.TryGet(out charge)) charge.Detach();"
            )
        );
        Assert.False(charge.OffMain);
        Assert.Contains(
            "VRage.Game.Components.Interfaces.IMyComponentContainer.TryGet",
            charge.Blocking
        );

        var sink = ScriptEligibility.Of(
            Load(
                "PowerScript",
                "var sink = block.Components.Get<MyResourceSinkComponent>(); var on = sink.IsPowered;"
            )
        );
        Assert.True(sink.OffMain, string.Join(", ", sink.Blocking));
    }
}
