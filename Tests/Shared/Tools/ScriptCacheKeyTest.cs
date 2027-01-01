using System.Linq;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools
{
    public class ScriptCacheKeyTest
    {
        private static string Key(params string[] parts) => ScriptCacheKey.Compute(parts);

        [Fact]
        public void DuplicatePartsDoNotCancelOut()
        {
            // A mod with files {A, A, B} must not get the key of {B}
            Assert.NotEqual(Key("a.cs", "A", "a.cs", "A", "b.cs", "B"), Key("b.cs", "B"));
        }

        [Fact]
        public void OrderCounts()
        {
            Assert.NotEqual(Key("a.cs", "A", "b.cs", "B"), Key("b.cs", "B", "a.cs", "A"));
        }

        [Fact]
        public void NamesCount()
        {
            Assert.NotEqual(Key("a.cs", "A"), Key("b.cs", "A"));
        }

        [Theory]
        [InlineData("/nodes/a/data", "/nodes/b/data", "/Mods/1.sbm/Data/Scripts/x.cs")]
        [InlineData("/nodes/a/data/", "/nodes/b/data", "/Mods/1.sbm/Data/Scripts/x.cs")]
        [InlineData(@"C:\a", @"C:\bb\", @"\Mods\1.sbm\Data\Scripts\x.cs")]
        public void DataFolderDoesNotCount(string a, string b, string file)
        {
            string Name(string root) =>
                ScriptCacheKey.ScriptName(root.TrimEnd('/', '\\') + file, root);

            Assert.Equal(file.Substring(1), Name(a));
            Assert.Equal(Key(Name(a), "A"), Key(Name(b), "A"));
        }

        [Theory]
        [InlineData("/nodes/ab/x.cs", "/nodes/a")]
        [InlineData("/steam/1/x.cs", "/nodes/a")]
        [InlineData("Program", "/nodes/a")]
        [InlineData("/nodes/a", "/nodes/a")]
        [InlineData("/x.cs", "")]
        [InlineData("/x.cs", null)]
        [InlineData(null, "/nodes/a")]
        public void NamesOutsideTheDataFolderStay(string name, string root)
        {
            Assert.Equal(name, ScriptCacheKey.ScriptName(name, root));
        }

        [Fact]
        public void ListingOrderOfTheFilesDoesNotCount()
        {
            string Scripts(string root, params string[] files) =>
                Key(
                    ScriptCacheKey
                        .ScriptParts(files.Select(file => (root + file, "code of " + file)), root)
                        .ToArray()
                );

            Assert.Equal(Scripts("/a", "/x.cs", "/y.cs"), Scripts("/b", "/y.cs", "/x.cs"));
            Assert.NotEqual(Scripts("/a", "/x.cs", "/y.cs"), Scripts("/a", "/x.cs"));
            Assert.NotEqual(Scripts("/a", "/x.cs", "/x.cs"), Scripts("/a", "/x.cs"));
        }

        [Fact]
        public void PartBoundariesCount()
        {
            Assert.NotEqual(Key("ab", "c"), Key("a", "bc"));
        }

        [Fact]
        public void SameInputSameKey()
        {
            Assert.Equal(Key("a.cs", "A", null), Key("a.cs", "A", ""));
            Assert.Equal(40, Key("a.cs", "A").Length);
        }
    }
}
