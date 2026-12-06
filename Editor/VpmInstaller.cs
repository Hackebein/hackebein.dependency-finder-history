using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Hackebein.DependencyFinder
{
    internal sealed class VpmInstaller
    {
        internal const string Avatars = "com.vrchat.avatars";
        internal const string Worlds = "com.vrchat.worlds";
        internal const string SdkConflict = "Installation unsupported. Avatars and Worlds SDKs cannot be combined.";

        private const string Confirmation = "Do you want to apply those changes? [y/n] ";
        private const string InstallHeading = "You're installing the following packages:";
        private static readonly Regex PackageName = new Regex(@"\A[a-z0-9][a-z0-9.-]{1,253}\z");
        private static readonly Regex PackageVersion = new Regex(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.+-]+)?\z");
        private static readonly Regex InstallLine = new Regex(@"\A- ([a-z0-9][a-z0-9.-]+) version (\S+)(?: \(yanked\))?\z");
        private static readonly (string Marker, string Message)[] ResolverConflicts =
        {
            ("You're removing the following packages:", "This install would remove existing packages."),
            ("You're removing the following legacy assets:", "This install would remove legacy assets."),
            ("**Those changes conflicts with the following packages**", "The selected package conflicts with existing packages."),
            ("**Those packages are incompatible with your unity version**", "The selected package is incompatible with this Unity version."),
            ("**Those directories are will be removed**", "This install would remove existing package folders.")
        };

        private readonly string project;
        private readonly string executable;
        private readonly IReadOnlyDictionary<string, string> registered;

        internal VpmInstaller(string project, string executable, IReadOnlyDictionary<string, string> registered = null)
        {
            this.project = Path.GetFullPath(project);
            this.executable = executable;
            this.registered = registered ?? new Dictionary<string, string>();
        }

        internal async Task<bool> Install(string name, string version, string sdk = null)
        {
            if (!PackageName.IsMatch(name ?? "") || !PackageVersion.IsMatch(version ?? ""))
                throw new InvalidOperationException("The selected package has an invalid name or version.");
            var installed = InstalledPackages();
            var problem = CheckSdk(installed, new[] { name }, sdk);
            if (problem != null)
                throw new InvalidOperationException(problem);
            if (installed.Contains(name))
            {
                var existing = (string)ReadManifest("Packages/" + name + "/package.json")["version"];
                if (existing == null)
                    registered.TryGetValue(name, out existing);
                if (existing == version)
                    return false;
                throw new InvalidOperationException(name + " is already installed. Use your package manager to change its version.");
            }

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable, Arguments = $"install {name} {version} --project \"{project}\"",
                    WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                }
            };
            if (!process.Start())
                throw new InvalidOperationException("Could not start the bundled vrc-get.");

            var errors = process.StandardError.ReadToEndAsync();
            var output = new StringBuilder();
            var buffer = new char[1024];
            string refusal = null;
            var replied = false;
            int count;
            while ((count = await process.StandardOutput.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                output.Append(buffer, 0, count);
                if (!replied && output.ToString().EndsWith(Confirmation, StringComparison.Ordinal))
                {
                    // vrc-get 1.9.3 prompts before applying more than the requested package or handling a conflict.
                    try
                    {
                        refusal = CheckConfirmation(output.ToString(), name, version, sdk);
                    }
                    catch (Exception error)
                    {
                        refusal = "Could not check the proposed changes. " + error.Message;
                    }
                    await process.StandardInput.WriteLineAsync(refusal == null ? "y" : "n");
                    process.StandardInput.Close();
                    replied = true;
                }
            }
            await Task.Run(() => process.WaitForExit());
            var errorText = (await errors).Trim();
            if (refusal != null)
                throw new InvalidOperationException(refusal);
            if (process.ExitCode != 0)
            {
                var details = (output + "\n" + errorText).Trim();
                var end = details.Length > 800 ? details.Substring(details.Length - 800) : details;
                throw new InvalidOperationException("vrc-get could not install " + name + ". " + end);
            }
            return true;
        }

        private string CheckConfirmation(string output, string name, string version, string sdk)
        {
            var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var heading = Array.IndexOf(lines, InstallHeading);
            var packages = lines.Skip(heading + 1).TakeWhile(line => line.StartsWith("- ", StringComparison.Ordinal))
                .Select(line => InstallLine.Match(line)).ToArray();
            var installed = InstalledPackages();
            var changes = packages.Where(match => match.Success).Select(match => match.Groups[1].Value).ToArray();
            var problem = CheckSdk(installed, changes, sdk);
            if (problem != null)
                return problem;

            var conflict = ResolverConflicts.FirstOrDefault(item => output.Contains(item.Marker)).Message;
            if (conflict != null)
                return "Installation unsupported. " + conflict;
            if (heading < 0 || packages.Any(match => !match.Success) || !packages.Any(match =>
                    match.Groups[1].Value == name && match.Groups[2].Value == version))
                return "vrc-get asked to confirm changes that could not be verified. Use your package manager to review them.";
            if (changes.Any(installed.Contains))
                return "This install would change an existing package. Use your package manager to apply those changes.";
            return null;
        }

        private HashSet<string> InstalledPackages()
        {
            var names = new HashSet<string>(registered.Keys, StringComparer.Ordinal);
            names.UnionWith(Directory.EnumerateDirectories(Path.Combine(project, "Packages")).Select(Path.GetFileName));
            names.UnionWith(Names(ReadManifest("Packages/manifest.json")["dependencies"]));
            return names;
        }

        private string CheckSdk(HashSet<string> installed, IEnumerable<string> additions, string sdk)
        {
            var vpm = ReadManifest("Packages/vpm-manifest.json");
            var packages = new HashSet<string>(installed, StringComparer.Ordinal);
            packages.UnionWith(Names(vpm["locked"]));
            packages.UnionWith(Names(vpm["dependencies"]));

            var legacy = Path.Combine(project, "Assets", "VRCSDK");
            var addsAvatars = additions.Contains(Avatars);
            var addsWorlds = additions.Contains(Worlds);
            var avatars = addsAvatars || packages.Contains(Avatars) || sdk == "avatars" || Directory.Exists(Path.Combine(legacy, "SDK3A"));
            var worlds = addsWorlds || packages.Contains(Worlds) || sdk == "worlds" || Directory.Exists(Path.Combine(legacy, "SDK3"));
            if ((avatars && worlds) || sdk == "both")
                return SdkConflict;
            if ((addsAvatars || addsWorlds) && Directory.Exists(legacy))
                return "Installation unsupported. Migrate the legacy VRChat SDK first.";
            return null;
        }

        private JObject ReadManifest(string relativePath)
        {
            var path = Path.Combine(project, relativePath);
            return File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
        }

        private static IEnumerable<string> Names(JToken token) => token is JObject map
            ? map.Properties().Select(property => property.Name)
            : Enumerable.Empty<string>();
    }
}
