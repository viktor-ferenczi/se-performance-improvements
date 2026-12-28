using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Shared.Tools
{
    // Cache key of a compiled script assembly: one SHA1 over an ordered sequence of
    // length-prefixed strings, so duplicate parts don't cancel out and order counts.
    public static class ScriptCacheKey
    {
        // Bump when the key layout or the cache file format changes, so old cache files never match
        public const string Format = "ScriptCache/3";

        // The game names a mod's script by its full path. Servers with a data folder each, such as the nodes
        // of a cluster, only find each other's copied cache files when that folder is not part of the key.
        public static string ScriptName(string name, string userDataPath)
        {
            var root = userDataPath?.TrimEnd('/', '\\');
            return
                !string.IsNullOrEmpty(root)
                && name != null
                && name.Length > root.Length
                && name.StartsWith(root, StringComparison.Ordinal)
                && (name[root.Length] == '/' || name[root.Length] == '\\')
                ? name.Substring(root.Length + 1)
                : name;
        }

        // Each script's name and code, by name: the game lists a mod's files as the file system does, which
        // differs between machines.
        public static IEnumerable<string> ScriptParts(
            IEnumerable<(string Name, string Code)> scripts,
            string userDataPath
        ) =>
            scripts
                .Select(script => (Name: ScriptName(script.Name, userDataPath), script.Code))
                .OrderBy(script => script.Name, StringComparer.Ordinal)
                .SelectMany(script => new[] { script.Name, script.Code });

        public static string Compute(IEnumerable<string> parts)
        {
            using (var buffer = new MemoryStream())
            {
                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
                {
                    writer.Write(Format);
                    foreach (var part in parts)
                        writer.Write(part ?? "");
                }

                byte[] hash;
                using (var sha1 = SHA1.Create())
                    hash = sha1.ComputeHash(buffer.GetBuffer(), 0, (int)buffer.Length);

                var hex = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                    hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }
    }
}
