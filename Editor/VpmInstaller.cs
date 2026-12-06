using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Hackebein.DependencyFinder
{
    internal sealed class InstallPackage
    {
        public string name;
        public string version;
        public string sha256;
        public string url;
    }

    internal sealed class InstallReceipt
    {
        public string id;
        public byte[] beforeManifest;
        public byte[] afterManifest;
        public InstallPackage[] additions;
        public Dictionary<string, string> trees;
    }

    internal sealed class InstallPlan
    {
        internal VpmInstaller Installer { get; }
        internal VpmProject Before { get; }
        internal InstallReceipt Receipt { get; }
        internal string Sdk { get; }
        internal string[] LegacyGuids { get; }
        internal InstallPackage[] additions => Receipt.additions;

        internal InstallPlan(VpmInstaller installer, VpmProject before, InstallReceipt receipt, string sdk, string[] legacyGuids)
        {
            Installer = installer;
            Before = before;
            Receipt = receipt;
            Sdk = sdk;
            LegacyGuids = legacyGuids;
        }
    }

    internal sealed class VpmInstaller
    {
        private static readonly Regex PackageName = new Regex(@"\A[a-z0-9][a-z0-9.-]{1,253}\z");
        private static readonly Regex Version = new Regex(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.+-]+)?\z");
        private static readonly Regex Sha256 = new Regex(@"\A[a-fA-F0-9]{64}\z");
        private static readonly Regex PlanId = new Regex(@"\Aplan-[a-f0-9]{1,32}\z");
        private static readonly string[] ResolverConflicts =
        {
            "**Those changes conflicts with the following packages**",
            "**Those packages are incompatible with your unity version**",
            "**Those directories are will be removed**",
            "You're removing the following legacy assets:",
            "You're removing the following packages:"
        };

        private readonly string root;
        private readonly string executable;
        private readonly string work;
        private string Journal => Path.Combine(work, "applying.json");

        internal VpmInstaller(string project, string executable)
        {
            root = Path.GetFullPath(project);
            this.executable = executable;
            work = Path.Combine(root, "Library", "Hackebein", "DependencyFinder", "Install");
        }

        internal async Task<InstallPlan> Preview(InstallPackage[] requested)
        {
            if (requested.Length == 0 || requested.Length > 16 ||
                requested.Any(item => !ValidPackage(item) || !Sha256.IsMatch(item.sha256 ?? "")) ||
                requested.Select(item => item.name).Distinct(StringComparer.Ordinal).Count() != requested.Length)
                throw new InvalidOperationException("Select between one and sixteen distinct packages with known archive digests.");

            using var operation = Lock();
            Recover();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var before = VpmProject.Read(root);
            before.CheckSdk(root);
            var id = "plan-" + Guid.NewGuid().ToString("N");
            var stage = Stage(id);
            var keep = false;
            try
            {
                if ((await Run("--version", root, timeout.Token)).Trim() != "vrc-get 1.9.3")
                    throw new InvalidOperationException("Dependency Finder requires the bundled vrc-get 1.9.3.");
                before.Stage(stage);
                foreach (var package in requested)
                    await Run($"install {package.name} {package.version} --project \"{stage}\" --yes", stage, timeout.Token);

                var after = VpmProject.Read(stage);
                before.RequireAdditionsOnly(after);
                var sdk = after.CheckSdk(root);
                var locked = VpmProject.ObjectField(after.VpmManifest["locked"]);
                var additions = after.Packages.Keys.Except(before.Packages.Keys, StringComparer.Ordinal).Select(name =>
                {
                    var manifest = after.Packages[name];
                    var item = new InstallPackage { name = name, version = (string)manifest["version"] };
                    if (!ValidPackage(item) || (string)manifest["name"] != name || (string)locked[name]?["version"] != item.version)
                        throw new InvalidDataException("The staged package has no matching VPM lock for " + name + ".");
                    return item;
                }).ToArray();
                foreach (var package in requested)
                    if (!additions.Any(item => item.name == package.name && item.version == package.version))
                        throw new InvalidOperationException("vrc-get did not add the selected version of " + package.name + ".");

                var guids = CheckLegacy(before, after, additions);
                var trees = new Dictionary<string, string>(StringComparer.Ordinal);
                var archivePath = Path.Combine(work, id, "verified.zip");
                foreach (var item in additions)
                {
                    var files = PackageArchive.ReadFiles(Path.Combine(stage, "Packages", item.name));
                    var selected = requested.FirstOrDefault(package => package.name == item.name);
                    if (selected != null)
                        await PackageArchive.Verify(selected, archivePath, files, timeout.Token);
                    trees.Add(item.name, PackageArchive.TreeDigest(files));
                }
                File.Delete(archivePath);
                var receipt = new InstallReceipt
                {
                    id = id, beforeManifest = before.ManifestBytes, afterManifest = after.ManifestBytes,
                    additions = additions, trees = trees
                };
                keep = true;
                return new InstallPlan(this, before, receipt, sdk, guids);
            }
            finally
            {
                if (!keep)
                    RemoveStage(id);
            }
        }

        internal void Apply(InstallPlan plan)
        {
            using var operation = Lock();
            Recover();
            var before = VpmProject.Read(root);
            if (!plan.Before.Matches(before))
                throw new InvalidOperationException("Project packages changed after the preview. Review the install again.");

            var receipt = plan.Receipt;
            var stage = Stage(receipt.id);
            var after = VpmProject.Read(stage);
            before.RequireAdditionsOnly(after);
            after.CheckSdk(root);
            CheckLegacy(before, after, receipt.additions);
            if (!VpmProject.SameBytes(after.ManifestBytes, receipt.afterManifest) ||
                !after.Packages.Keys.Except(before.Packages.Keys, StringComparer.Ordinal).ToHashSet().SetEquals(receipt.trees.Keys))
                throw new InvalidOperationException("The staged packages no longer match the preview.");
            foreach (var item in receipt.additions)
                RequireReviewedFiles(Path.Combine(stage, "Packages", item.name), receipt, item.name);

            var folder = Path.GetDirectoryName(stage);
            var savedReceipt = Path.Combine(folder, "applying.json");
            var manifest = Path.Combine(folder, "vpm-manifest.new");
            File.WriteAllBytes(manifest, receipt.afterManifest);
            File.WriteAllText(savedReceipt, JsonConvert.SerializeObject(receipt));
            File.Move(savedReceipt, Journal);
            try
            {
                foreach (var item in receipt.additions)
                    Directory.Move(Path.Combine(stage, "Packages", item.name), Path.Combine(root, "Packages", item.name));
                if (!before.Matches(VpmProject.Read(root, receipt.trees.Keys.ToHashSet(StringComparer.Ordinal))))
                    throw new InvalidOperationException("Project packages changed during the install.");
                var target = Path.Combine(root, VpmProject.Manifest);
                if (before.ManifestBytes == null)
                    File.Move(manifest, target);
                else
                    File.Replace(manifest, target, null);
            }
            finally
            {
                Recover();
            }
        }

        internal void Discard(InstallPlan plan)
        {
            if (!File.Exists(Journal))
                RemoveStage(plan.Receipt.id);
        }

        private FileStream Lock()
        {
            var path = root;
            foreach (var name in new[] { "Library", "Hackebein", "DependencyFinder", "Install" })
            {
                path = Path.Combine(path, name);
                Directory.CreateDirectory(path);
                VpmProject.RequireOrdinaryDirectory(path);
            }
            return new FileStream(Path.Combine(work, "transaction.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private string Stage(string id) => Path.Combine(work, id, "Project");

        private void Recover()
        {
            var bytes = VpmProject.ReadFile(Journal);
            if (bytes == null)
                return;
            var receipt = JsonConvert.DeserializeObject<InstallReceipt>(Encoding.UTF8.GetString(bytes));
            if (receipt == null || !PlanId.IsMatch(receipt.id ?? "") || receipt.afterManifest == null ||
                receipt.trees == null || receipt.additions == null || receipt.additions.Any(item =>
                    !ValidPackage(item) || !receipt.trees.TryGetValue(item.name, out var tree) || !Sha256.IsMatch(tree ?? "")))
                throw new InvalidDataException("The interrupted install has an invalid receipt.");

            var stage = Stage(receipt.id);
            VpmProject.RequireOrdinaryDirectory(Path.Combine(root, "Packages"));
            var manifest = VpmProject.ReadFile(Path.Combine(root, VpmProject.Manifest));
            // A missing package can already be in the lock, so the manifest bytes may be identical.
            var beforeMatches = VpmProject.SameBytes(manifest, receipt.beforeManifest);
            var committed = VpmProject.SameBytes(manifest, receipt.afterManifest) && (!beforeMatches ||
                receipt.additions.All(item => !Directory.Exists(Path.Combine(stage, "Packages", item.name))));
            if (!committed)
            {
                if (!beforeMatches)
                    throw new InvalidOperationException("The VPM manifest changed outside Dependency Finder. Review the interrupted install.");
                VpmProject.RequireOrdinaryDirectory(Path.Combine(work, receipt.id));
                VpmProject.RequireOrdinaryDirectory(stage);
                VpmProject.RequireOrdinaryDirectory(Path.Combine(stage, "Packages"));
            }
            foreach (var item in receipt.additions)
            {
                var staged = Path.Combine(stage, "Packages", item.name);
                if (!committed && Directory.Exists(staged))
                    continue;
                var live = Path.Combine(root, "Packages", item.name);
                RequireReviewedFiles(live, receipt, item.name);
                if (!committed)
                    Directory.Move(live, staged);
            }
            File.Delete(Journal);
            RemoveStage(receipt.id);
        }

        private static void RequireReviewedFiles(string path, InstallReceipt receipt, string name)
        {
            if (!Directory.Exists(path) || PackageArchive.TreeDigest(path) != receipt.trees[name])
                throw new InvalidOperationException("The files for " + name + " changed outside Dependency Finder.");
        }

        private string[] CheckLegacy(VpmProject before, VpmProject after, InstallPackage[] additions)
        {
            var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in additions)
            {
                var manifest = after.Packages[item.name];
                if (manifest["legacyPackages"] is JArray names && names.Values<string>().Any(before.Packages.ContainsKey))
                    throw new InvalidOperationException(item.name + " would replace an existing package.");
                foreach (var field in new[] { "legacyFiles", "legacyFolders" })
                {
                    foreach (var entry in VpmProject.ObjectField(manifest[field]).Properties())
                    {
                        var path = Path.GetFullPath(Path.Combine(root, entry.Name));
                        if (Path.IsPathRooted(entry.Name) || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException(item.name + " declares an invalid legacy path.");
                        if (File.Exists(path) || Directory.Exists(path))
                            throw new InvalidOperationException(item.name + " would replace a legacy file or folder.");
                        var guid = (string)entry.Value;
                        if (guid?.Length == 32)
                            guids.Add(guid);
                    }
                }
            }
            return guids.ToArray();
        }

        private void RemoveStage(string id)
        {
            var directory = Path.Combine(work, id);
            try
            {
                if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                {
                    Directory.Delete(directory, true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private async Task<string> Run(string arguments, string directory, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable, Arguments = arguments, WorkingDirectory = directory,
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                }
            };
            if (!process.Start())
                throw new InvalidOperationException("Could not start the bundled vrc-get.");
            process.StandardInput.Close();
            var reading = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            var exited = Task.Run(() => process.WaitForExit());
            if (await Task.WhenAny(exited, Task.Delay(Timeout.Infinite, token)) != exited)
            {
                if (!process.HasExited)
                    process.Kill();
                await exited;
                throw new TimeoutException("vrc-get timed out while preparing the install.");
            }
            await exited;
            var output = string.Join("\n", await reading).Trim();
            if (process.ExitCode != 0 || ResolverConflicts.Any(output.Contains))
            {
                var end = output.Length > 800 ? output.Substring(output.Length - 800) : output;
                throw new InvalidOperationException("vrc-get could not prepare the install. " + end);
            }
            return output;
        }

        private static bool ValidPackage(InstallPackage item) => item != null &&
            PackageName.IsMatch(item.name ?? "") && Version.IsMatch(item.version ?? "");
    }
}
