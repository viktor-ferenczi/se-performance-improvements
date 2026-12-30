using System;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shared.Logging;
using Shared.Tools;
using VRage.Plugins;
using VRage.Scripting;
using Xunit;

namespace Tests.Shared.Tools
{
    // Seen by ModRewriterVersions as a loaded rewriter plugin, this test assembly being its assembly
    public class FakeRewriterPlugin : IPlugin
    {
        public static bool Enabled;
        public static bool Throws;
        public static bool ReturnsNull;
        public static string NewLine = "\n";
        public static string FilePath = "";
        public static int Calls;

        [ThreadStatic]
        public static string CompilingName;

        public static CSharpCompilation Rewrite(CSharpCompilation compilation, MyApiTarget target)
        {
            Calls++;
            CompilingName = null;
            if (Throws)
                throw new InvalidOperationException();
            if (ReturnsNull)
                return null;
            if (!Enabled || target != MyApiTarget.Mod)
                return compilation;
            return compilation.AddSyntaxTrees(
                CSharpSyntaxTree.ParseText($"class A{NewLine}{{ }}", path: FilePath)
            );
        }

        public static void Reset()
        {
            Enabled = Throws = ReturnsNull = false;
            NewLine = "\n";
            FilePath = "";
            Calls = 0;
        }

        public void Init(object gameInstance) { }

        public void Update() { }

        public void Dispose() { }
    }

    public class RewriterProbeTest : IDisposable
    {
        private static readonly MetadataReference[] References = (
            (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
        )
            .Split(System.IO.Path.PathSeparator)
            .Append(typeof(VRageMath.Vector3D).Assembly.Location)
            .Distinct()
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();

        private readonly IPluginLogger log = DispatchProxy.Create<IPluginLogger, CountingLogger>();
        private int Errors => ((CountingLogger)(object)log).Errors;

        public RewriterProbeTest()
        {
            FakeRewriterPlugin.Reset();
            ModRewriterVersions.Initialize();
        }

        public void Dispose() => FakeRewriterPlugin.Reset();

        private bool TryKey(out string key, object world, MetadataReference[] references = null) =>
            ModRewriterVersions.TryGetKeyPart(
                MyApiTarget.Mod,
                world,
                references ?? References,
                log,
                out key
            );

        // As after a restart
        private string NewKey()
        {
            Assert.True(TryKey(out var key, new object()));
            return key;
        }

        [Fact]
        public void Setting_changes_the_key_and_back()
        {
            var off = NewKey();
            FakeRewriterPlugin.Enabled = true;
            var on = NewKey();
            Assert.NotEqual(off, on);
            Assert.Equal(on, NewKey());
            FakeRewriterPlugin.Enabled = false;
            Assert.Equal(off, NewKey());
        }

        [Fact]
        public void Paths_and_line_ends_do_not_count()
        {
            FakeRewriterPlugin.Enabled = true;
            var key = NewKey();
            FakeRewriterPlugin.NewLine = "\r\n";
            FakeRewriterPlugin.FilePath = "/some/node/A.cs";
            Assert.Equal(key, NewKey());
        }

        [Fact]
        public void Probes_once_per_world_and_target()
        {
            var world = new object();
            FakeRewriterPlugin.Enabled = true;
            Assert.True(TryKey(out var mod, world));
            Assert.True(TryKey(out _, world));
            Assert.Equal(1, FakeRewriterPlugin.Calls);

            Assert.True(
                ModRewriterVersions.TryGetKeyPart(
                    MyApiTarget.Ingame,
                    world,
                    References,
                    log,
                    out var ingame
                )
            );
            Assert.Equal(2, FakeRewriterPlugin.Calls);
            Assert.NotEqual(mod, ingame);
        }

        [Fact]
        public void Failing_rewriter_turns_the_cache_off_and_is_logged_once()
        {
            var probe = new RewriterProbe();
            probe.Add("A", typeof(FakeRewriterPlugin).GetMethod("Rewrite"));
            bool Try(object world, params MetadataReference[] references) =>
                probe.TryGetResult(MyApiTarget.Mod, world, references, log, out _);

            var first = new object();
            FakeRewriterPlugin.Throws = true;
            Assert.False(Try(first, References));
            Assert.False(Try(first, References));
            Assert.Equal(1, FakeRewriterPlugin.Calls);

            FakeRewriterPlugin.Throws = false;
            FakeRewriterPlugin.ReturnsNull = true;
            Assert.False(Try(new object(), References));

            // The sample doesn't compile, so the rewriter would leave it alone
            FakeRewriterPlugin.ReturnsNull = false;
            Assert.False(Try(new object()));
            Assert.Equal(1, Errors);

            Assert.True(Try(new object(), References));
        }

        [Fact]
        public void Thread_static_data_of_the_rewriter_is_left_alone()
        {
            FakeRewriterPlugin.CompilingName = "PB";
            NewKey();
            Assert.Equal(1, FakeRewriterPlugin.Calls);
            Assert.Equal("PB", FakeRewriterPlugin.CompilingName);
        }

        [Fact]
        public void Key_part_without_probe_is_the_code_hash()
        {
            var assembly = typeof(FakeRewriterPlugin).Assembly;
            var identity = $"{assembly.GetName().Name} {RewriterIdentity.ContentId(assembly):D}";
            var old = BitConverter.ToString(SHA1.HashData(Encoding.UTF8.GetBytes(identity)));
            Assert.StartsWith(old + "\n", NewKey());

            Assert.True(
                new RewriterProbe().TryGetResult(MyApiTarget.Mod, null, [], log, out var none)
            );
            Assert.Equal("", none);
        }

        public class CountingLogger : DispatchProxy
        {
            public int Errors;

            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name == nameof(IPluginLogger.Error))
                    Errors++;
                return method.ReturnType == typeof(bool) ? false : null;
            }
        }
    }
}
