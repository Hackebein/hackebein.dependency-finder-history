using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Hackebein.DependencyFinder
{
    [Serializable]
    internal sealed class AssemblyDefinition
    {
        public string name;
        public string reference = null;
        public string[] references;
        public string[] includePlatforms = Array.Empty<string>();
        public string[] excludePlatforms = Array.Empty<string>();
        public string[] defineConstraints = Array.Empty<string>();
    }

    [Serializable]
    internal sealed class AssetReference
    {
        public string path;
        public string key;
        public string kind;
        public string property;
        public string sourceSha256;
        public long fileId;
        public int line;

        internal string Identity => path + "|" + kind + "|" + key + "|" + fileId;
    }

    internal sealed class ReferenceScan
    {
        internal readonly List<AssetReference> References = new List<AssetReference>();
        internal int Skipped;
    }

    internal static class ReferenceReader
    {
        internal const int FileLimit = 2 * 1024 * 1024;
        private static readonly Regex GuidPattern = new Regex(@"\A[a-fA-F0-9]{32}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ObjectPointer = new Regex(
            @"\{[ \t\r\n]*fileID:[ \t]*(-?[0-9]+),[ \t\r\n]*guid:[ \t]*([a-fA-F0-9]{32})[ \t]*[,}]",
            RegexOptions.CultureInvariant);
        private static readonly HashSet<string> TextAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".unity", ".prefab", ".mat", ".asset", ".anim", ".controller",
            ".overridecontroller", ".preset", ".playable", ".meta"
        };

        internal static bool Supports(string path)
        {
            var extension = Path.GetExtension(path);
            return TextAssets.Contains(extension) || string.Equals(extension, ".asmdef", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extension, ".asmref", StringComparison.OrdinalIgnoreCase);
        }

        internal static List<AssetReference> Read(string path, string text, Func<string, AssemblyDefinition> parseAssembly,
            ISet<string> defines, out bool skipped)
        {
            skipped = false;
            var result = new List<AssetReference>();
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".asmdef" || extension == ".asmref")
            {
                var definition = parseAssembly(text);
                if (definition == null)
                {
                    skipped = true;
                    return result;
                }
                if ((definition.includePlatforms?.Length > 0 && !definition.includePlatforms.Contains("Editor")) ||
                    (definition.excludePlatforms?.Contains("Editor") ?? false))
                    return result;
                if (definition.defineConstraints?.Length > 0 && (defines == null ||
                    !definition.defineConstraints.All(clause => clause.Split(new[] { "||" }, StringSplitOptions.None)
                        .Select(symbol => symbol.Trim())
                        .Any(symbol => symbol.StartsWith("!", StringComparison.Ordinal)
                            ? !defines.Contains(symbol.Substring(1))
                            : defines.Contains(symbol)))))
                    return result;
                var keys = extension == ".asmref" ? new[] { definition.reference } : definition.references;
                foreach (var key in keys ?? Array.Empty<string>())
                {
                    if (string.IsNullOrEmpty(key))
                        continue;
                    if (key.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase) && ValidGuid(key.Substring(5)))
                        result.Add(new AssetReference { path = path, key = key.Substring(5).ToLowerInvariant(), kind = "assemblyGuid", property = "references" });
                    else if (key.Length <= 256 && key.IndexOfAny(new[] { '/', '\\', '\0', ':' }) < 0 && key.Trim() == key)
                        result.Add(new AssetReference { path = path, key = key, kind = "assemblyName", property = "references" });
                }
                return result;
            }

            var header = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (extension != ".meta" && !header.StartsWith("%YAML", StringComparison.Ordinal) &&
                !header.StartsWith("--- !u!", StringComparison.Ordinal))
            {
                skipped = true;
                return result;
            }

            var line = 1;
            var offset = 0;
            foreach (Match match in ObjectPointer.Matches(text))
            {
                if (result.Count >= 512)
                {
                    skipped = true;
                    break;
                }
                var guid = match.Groups[2].Value.ToLowerInvariant();
                if (!ValidGuid(guid) || !long.TryParse(match.Groups[1].Value, out var fileId) || fileId == 0)
                    continue;
                while (offset < match.Index)
                {
                    if (text[offset++] == '\n')
                        line++;
                }
                var lineStart = match.Index == 0 ? 0 : text.LastIndexOf('\n', match.Index - 1) + 1;
                var property = text.Substring(lineStart, match.Index - lineStart).Trim().TrimEnd(':').TrimStart('-').Trim();
                result.Add(new AssetReference { path = path, key = guid, kind = "asset", property = property, fileId = fileId, line = line });
            }
            return result;
        }

        internal static bool ValidGuid(string value) =>
            value != null && GuidPattern.IsMatch(value) && !value.StartsWith("0000000000000000", StringComparison.Ordinal);

        internal static void Append(string path, byte[] bytes, Func<string, AssemblyDefinition> parseAssembly,
            ISet<string> defines, ReferenceScan scan)
        {
            try
            {
                var references = Read(path, Encoding.UTF8.GetString(bytes), parseAssembly, defines, out var skipped);
                if (references.Count > 0 && path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                {
                    using (var hash = SHA256.Create())
                    {
                        var digest = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                        foreach (var reference in references)
                            reference.sourceSha256 = digest;
                    }
                }
                scan.References.AddRange(references);
                if (skipped)
                    scan.Skipped++;
            }
            catch (ArgumentException)
            {
                scan.Skipped++;
            }
        }

        internal static bool SafeProjectPath(string path) => path != null &&
            (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)) &&
            path.IndexOfAny(new[] { '\\', '\0', ':' }) < 0 &&
            !path.Split('/').Any(segment => segment == "." || segment == ".." || segment.Length == 0);
    }
}
