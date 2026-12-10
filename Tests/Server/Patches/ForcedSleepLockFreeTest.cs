using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Tests.Server.Patches
{
    // ForcedSleepPatch asks ForcedSleepService from the thruster, gyro and ActivatePhysics updates
    // and from every HkEntity.Activate, about 560 times per tick on large worlds and from up to 9
    // threads at once. ConcurrentDictionary.IsEmpty and Count take every lock of the dictionary
    // (IsEmpty only when it is empty, which is always the case while Sleep supported grids is
    // off), so those threads queued for the same locks (SE-2601). ContainsKey and TryGetValue
    // take none.
    public class ForcedSleepLockFreeTest
    {
        private static readonly string[] CalledFromParallelUpdates =
        {
            "IsSlept",
            "IsGridSlept",
            "HoldActivation",
            "WakeGroup",
        };

        private static string RepoRoot([CallerFilePath] string path = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), "..", "..", ".."));

        [Fact]
        public void Sleep_checks_take_no_dictionary_lock()
        {
            var file = Path.Combine(RepoRoot(), "ServerPlugin/Patches/ForcedSleepService.cs");
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            var methods = root.DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Where(m => CalledFromParallelUpdates.Contains(m.Identifier.Text))
                .ToList();

            Assert.Equal(
                CalledFromParallelUpdates.OrderBy(n => n),
                methods.Select(m => m.Identifier.Text).Distinct().OrderBy(n => n)
            );
            var dictionaries = root.DescendantNodes()
                .OfType<FieldDeclarationSyntax>()
                .Where(f => f.Declaration.Type.ToString().StartsWith("ConcurrentDictionary"))
                .SelectMany(f => f.Declaration.Variables.Select(v => v.Identifier.Text))
                .ToHashSet();
            Assert.Contains("m_slept", dictionaries);
            Assert.Contains("m_sleptBodies", dictionaries);

            foreach (var method in methods)
            {
                var locking = method
                    .DescendantNodes()
                    .OfType<MemberAccessExpressionSyntax>()
                    .Where(a => a.Name.Identifier.Text is "IsEmpty" or "Count")
                    .Where(a => dictionaries.Contains(a.Expression.ToString()))
                    .Select(a => a.ToString())
                    .ToList();
                Assert.True(
                    locking.Count == 0,
                    $"{method.Identifier.Text} reads {string.Join(", ", locking)}, which takes every lock of a ConcurrentDictionary"
                );
            }
        }
    }
}
