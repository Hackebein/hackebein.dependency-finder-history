using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Hackebein.DependencyFinder
{
    internal sealed class VpmProject
    {
        internal const string Manifest = "Packages/vpm-manifest.json";
        private static readonly string[] ProjectFiles =
        {
            "ProjectSettings/ProjectVersion.txt", "Packages/manifest.json", "Packages/packages-lock.json", Manifest
        };

        private readonly Dictionary<string, byte[]> files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        internal readonly Dictionary<string, JObject> Packages = new Dictionary<string, JObject>(StringComparer.Ordinal);
        internal byte[] ManifestBytes => files[Manifest];
        internal JObject VpmManifest => ReadObject(ManifestBytes);

        internal static VpmProject Read(string project, ISet<string> ignore = null)
        {
            var state = new VpmProject();
            foreach (var file in ProjectFiles)
                state.files.Add(file, ReadFile(Path.Combine(project, file)));
            if (state.files[ProjectFiles[0]] == null)
                throw new InvalidOperationException("Select a Unity project before installing packages.");

            var packages = Path.Combine(project, "Packages");
            RequireOrdinaryDirectory(packages);
            foreach (var directory in Directory.EnumerateDirectories(packages))
            {
                var name = Path.GetFileName(directory);
                if (ignore?.Contains(name) == true || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    continue;
                var file = "Packages/" + name + "/package.json";
                var bytes = ReadFile(Path.Combine(project, file));
                state.files.Add(file, bytes);
                state.Packages.Add(name, ReadObject(bytes));
            }
            return state;
        }

        internal void Stage(string project)
        {
            Directory.CreateDirectory(Path.Combine(project, "Assets"));
            Directory.CreateDirectory(Path.Combine(project, "Packages"));
            foreach (var name in Packages.Keys)
                Directory.CreateDirectory(Path.Combine(project, "Packages", name));
            foreach (var file in files.Where(file => file.Value != null))
            {
                var target = Path.Combine(project, file.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllBytes(target, file.Value);
            }
        }

        internal bool Matches(VpmProject other) => files.Count == other.files.Count &&
            files.All(file => other.files.TryGetValue(file.Key, out var value) && SameBytes(file.Value, value));

        internal void RequireAdditionsOnly(VpmProject after)
        {
            foreach (var file in files.Where(file => file.Key != Manifest))
                if (!after.files.TryGetValue(file.Key, out var value) || !SameBytes(file.Value, value))
                    throw new InvalidOperationException("vrc-get would change " + file.Key + ".");

            var result = after.VpmManifest;
            foreach (var field in VpmManifest.Properties())
            {
                if (field.Name == "locked" || field.Name == "dependencies")
                {
                    foreach (var entry in ObjectField(field.Value).Properties())
                        if (!JToken.DeepEquals(entry.Value, result[field.Name]?[entry.Name]))
                            throw new InvalidOperationException("vrc-get would change the existing package " + entry.Name + ".");
                }
                else if (!JToken.DeepEquals(field.Value, result[field.Name]))
                {
                    throw new InvalidOperationException("vrc-get would change the existing VPM manifest field " + field.Name + ".");
                }
            }
        }

        internal string CheckSdk(string project)
        {
            var manifest = VpmManifest;
            var packages = new HashSet<string>(Packages.Keys, StringComparer.Ordinal);
            foreach (var field in new[] { manifest["locked"], manifest["dependencies"], ReadObject(files["Packages/manifest.json"])["dependencies"] })
                packages.UnionWith(ObjectField(field).Properties().Select(property => property.Name));
            var avatars = packages.Contains("com.vrchat.avatars");
            var worlds = packages.Contains("com.vrchat.worlds");
            if (avatars && worlds)
                throw new InvalidOperationException("Installation unsupported. The plan would combine the Avatars and Worlds SDKs.");
            if ((avatars || worlds) && Directory.Exists(Path.Combine(project, "Assets", "VRCSDK")))
                throw new InvalidOperationException("Installation unsupported. Migrate the legacy VRChat SDK first.");
            return avatars ? "avatars" : worlds ? "worlds" : "";
        }

        internal static bool SameBytes(byte[] left, byte[] right) => left == right ||
            (left != null && right != null && left.AsSpan().SequenceEqual(right));

        internal static JObject ObjectField(JToken field) => field is JObject obj ? obj :
            field == null || field.Type == JTokenType.Null ? new JObject() : throw new InvalidDataException("Invalid package manifest.");

        private static JObject ReadObject(byte[] data) => data == null ? new JObject() :
            JObject.Parse(Encoding.UTF8.GetString(data).TrimStart('\uFEFF'));

        internal static byte[] ReadFile(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                if (Directory.Exists(path))
                    throw new InvalidDataException("Expected a project manifest at " + path + ".");
                return null;
            }
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("Unsupported project manifest " + file.Name + ".");
            return File.ReadAllBytes(path);
        }

        internal static void RequireOrdinaryDirectory(string directory)
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidOperationException("Use an ordinary directory for " + directory + ".");
        }
    }
}
