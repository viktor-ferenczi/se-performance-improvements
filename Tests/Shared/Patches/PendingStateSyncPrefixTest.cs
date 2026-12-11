using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Tests.Shared.Patches
{
    // PendingStateSyncPatch replaces MyReplicationServer.FilterStateSync with its own copy. It
    // has to run after the other prefixes and send nothing when one of them cancelled the
    // original: the cluster plugin's SuspendedClientStateSyncPatch stops the sending to a client
    // in a handover that way (SE-2228). And the copy has to be guarded by the original's hash.
    public class PendingStateSyncPrefixTest
    {
        private static string RepoRoot([CallerFilePath] string path = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), "..", "..", ".."));

        private static MethodDeclarationSyntax Prefix()
        {
            var file = Path.Combine(RepoRoot(), "Shared/Patches/Network/PendingStateSyncPatch.cs");
            return CSharpSyntaxTree
                .ParseText(File.ReadAllText(file))
                .GetRoot()
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.Text == "FilterStateSyncPrefix");
        }

        [Fact]
        public void RunsLastAndIsGuardedByTheHash()
        {
            var attributes = Prefix()
                .AttributeLists.SelectMany(list => list.Attributes)
                .Select(attribute => attribute.ToString())
                .ToList();
            Assert.Contains("HarmonyPriority(Priority.Last)", attributes);
            Assert.Contains(attributes, a => a.StartsWith("EnsureCode(\""));
        }

        [Fact]
        public void SendsNothingWhenAnotherPrefixCancelled()
        {
            var prefix = Prefix();
            Assert.Contains(
                prefix.ParameterList.Parameters,
                p => p.Identifier.Text == "__runOriginal" && p.Type.ToString() == "bool"
            );
            var call = prefix
                .DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Single(i => i.Expression.ToString() == "FilterStateSync");
            var guard = call.Ancestors().OfType<IfStatementSyntax>().FirstOrDefault();
            Assert.NotNull(guard);
            Assert.Equal("__runOriginal", guard.Condition.ToString());
        }
    }
}
