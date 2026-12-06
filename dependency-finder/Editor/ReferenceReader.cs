using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
        internal readonly HashSet<string> IncludedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal int Skipped;
    }

    internal static class ReferenceReader
    {
        internal const int FileLimit = 2 * 1024 * 1024;
        private const long ArchiveLimit = 512L * 1024 * 1024;
        private const int ArchiveSampleLimit = 24 * 1024 * 1024;
        private static readonly Regex GuidPattern = new Regex(@"\A[a-fA-F0-9]{32}\z", RegexOptions.CultureInvariant);
        private static readonly Regex MetaGuidPattern = new Regex(@"^guid:[ \t]*([a-fA-F0-9]{32})[ \t\r]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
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
            return TextAssets.Contains(extension) || extension == ".asmdef" || extension == ".asmref";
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

        internal static string ReadMetaGuid(string text) => MetaGuidPattern.Match(text).Groups[1].Value.ToLowerInvariant();

        internal static ReferenceScan ReadUnityPackage(string filename, Func<string, AssemblyDefinition> parseAssembly, ISet<string> defines)
        {
            var scan = new ReferenceScan();
            var assets = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            var header = new byte[512];
            long total = 0;
            var sampled = 0;
            using (var file = File.OpenRead(filename))
            using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            {
                while (ReadBlock(gzip, header))
                {
                    total += header.Length;
                    if (header[0] == 0)
                        break;
                    var name = ReadTarString(header, 0, 100);
                    var size = Convert.ToInt64(ReadTarString(header, 124, 12).Trim(), 8);
                    if (size < 0 || size > ArchiveLimit || total + size > ArchiveLimit)
                        throw new InvalidDataException("Unity package exceeds the inspection size limit.");
                    total += size;
                    var parts = name.Split('/');
                    if (parts.Length == 2 && ValidGuid(parts[0]) &&
                        (header[156] == 0 || header[156] == '0') && assets.Count < 16000)
                    {
                        if (!assets.TryGetValue(parts[0], out var entry))
                        {
                            entry = new ArchiveEntry();
                            assets.Add(parts[0], entry);
                        }
                        if (parts[1] == "asset")
                            entry.HasAsset = true;
                        var wanted = parts[1] == "asset" || parts[1] == "asset.meta" || parts[1] == "pathname";
                        if (wanted && size <= FileLimit && sampled + size <= ArchiveSampleLimit)
                        {
                            var bytes = new byte[(int)size];
                            if (!ReadBlock(gzip, bytes))
                                throw new EndOfStreamException("Truncated Unity package.");
                            sampled += bytes.Length;
                            switch (parts[1])
                            {
                                case "asset": entry.Asset = bytes; break;
                                case "asset.meta": entry.Meta = bytes; break;
                                case "pathname": entry.Path = Encoding.UTF8.GetString(bytes).TrimEnd('\0', '\r', '\n'); break;
                            }
                            size = 0;
                        }
                    }
                    Skip(gzip, size);
                    var originalSize = Convert.ToInt64(ReadTarString(header, 124, 12).Trim(), 8);
                    Skip(gzip, (512 - originalSize % 512) % 512);
                }
            }

            foreach (var entry in assets.Values)
            {
                if (!SafeAssetPath(entry.Path))
                    continue;
                if (entry.Meta != null && entry.HasAsset)
                {
                    var guid = ReadMetaGuid(Encoding.UTF8.GetString(entry.Meta));
                    if (ValidGuid(guid))
                        scan.IncludedGuids.Add(guid);
                }
                if (Supports(entry.Path))
                {
                    if (entry.Asset == null)
                        scan.Skipped++;
                    else
                        Append(entry.Path, entry.Asset, parseAssembly, defines, scan);
                }
                if (entry.Meta != null)
                    Append(entry.Path + ".meta", entry.Meta, parseAssembly, defines, scan);
            }
            scan.References.RemoveAll(reference => reference.kind != "assemblyName" && scan.IncludedGuids.Contains(reference.key));
            return scan;
        }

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

        internal static bool SafeAssetPath(string path) => path != null &&
            path.StartsWith("Assets/", StringComparison.Ordinal) &&
            path.IndexOfAny(new[] { '\\', '\0', ':' }) < 0 &&
            !path.Split('/').Any(segment => segment == "." || segment == ".." || segment.Length == 0);

        private static string ReadTarString(byte[] header, int start, int count) =>
            Encoding.UTF8.GetString(header, start, count).Split('\0')[0];

        private static bool ReadBlock(Stream stream, byte[] buffer)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var count = stream.Read(buffer, offset, buffer.Length - offset);
                if (count == 0)
                {
                    if (offset == 0)
                        return false;
                    throw new EndOfStreamException("Truncated Unity package.");
                }
                offset += count;
            }
            return true;
        }

        private static void Skip(Stream stream, long count)
        {
            if (count == 0)
                return;
            var buffer = new byte[8192];
            while (count > 0)
            {
                var size = stream.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
                if (size == 0)
                    throw new EndOfStreamException("Truncated Unity package.");
                count -= size;
            }
        }

        private sealed class ArchiveEntry
        {
            internal string Path;
            internal byte[] Asset;
            internal byte[] Meta;
            internal bool HasAsset;
        }
    }
}
