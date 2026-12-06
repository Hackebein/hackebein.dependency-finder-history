using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Hackebein.DependencyFinder
{
    [Serializable]
    internal sealed class Finding
    {
        public AssetReference reference;
        public string state;
        public string localPath;
        public string owner;
        public string reason;
        public CatalogMatch[] candidates;
        public CatalogMatch provider;
    }

    [FilePath("Library/Hackebein/DependencyFinder/scan.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class FinderState : ScriptableSingleton<FinderState>
    {
        public bool initialized;
        public bool catalogEnabled = true;
        public List<string> pending = new List<string>();
        public List<string> notified = new List<string>();
        public List<Finding> findings = new List<Finding>();
        public string importPath;
        public int skipped;
        internal void SaveState() => Save(true);
    }

    [InitializeOnLoad]
    internal static class FinderScanner
    {
        private const string SpsAssemblySHA256 = "4effb7f92751ac2a0ffcd74b92c9abfa7e8471d009e87564a5388eac0769cbee";
        private static readonly string Root = Directory.GetParent(Application.dataPath).FullName;
        private static double nextScan;
        private static bool showPrompt;
        private static bool refresh;
        private static HashSet<string> changedDuringScan;
        internal static bool Busy { get; private set; }
        internal static string Status { get; private set; }
        internal static event Action Changed;

        static FinderScanner()
        {
            if (Application.isBatchMode)
                return;
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += () => FinderState.instance.SaveState();
            EditorApplication.quitting += () => FinderState.instance.SaveState();
        }

        internal static void RecordChanges(string[] imports, string[] deletes, string[] moves, string[] previousPaths, bool reloaded)
        {
            if (Application.isBatchMode)
                return;
            var state = FinderState.instance;
            if (!state.initialized)
            {
                state.initialized = true;
                state.SaveState();
                return;
            }
            var removed = new HashSet<string>(deletes.Concat(previousPaths).SelectMany(AssetAndMeta), StringComparer.Ordinal);
            if (removed.Count > 0)
            {
                changedDuringScan?.UnionWith(removed);
                state.findings.RemoveAll(finding => removed.Contains(finding.reference.path));
                state.pending.RemoveAll(removed.Contains);
                refresh = true;
            }
            var changed = imports.Concat(moves).ToArray();
            var pending = new HashSet<string>(state.pending, StringComparer.Ordinal);
            foreach (var item in changed)
            {
                if (ReferenceReader.SafeAssetPath(item))
                {
                    if (ReferenceReader.Supports(item))
                    {
                        pending.UnionWith(AssetAndMeta(item));
                        changedDuringScan?.UnionWith(AssetAndMeta(item));
                    }
                }
                refresh |= item.StartsWith("Packages/", StringComparison.Ordinal);
            }
            state.pending = pending.OrderBy(path => path, StringComparer.Ordinal).Take(24000).ToList();
            refresh |= reloaded && state.findings.Count > 0;
            if (changed.Length > 0 || removed.Count > 0 || refresh)
                nextScan = EditorApplication.timeSinceStartup + 0.65;
        }

        private static IEnumerable<string> AssetAndMeta(string path)
        {
            yield return path;
            if (!path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                yield return path + ".meta";
        }

        private static void Tick()
        {
            if (Busy || FinderInstaller.Busy || EditorApplication.isUpdating || EditorApplication.isCompiling ||
                EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.timeSinceStartup < nextScan)
                return;
            if (showPrompt)
            {
                showPrompt = false;
                PromptForNewFindings();
                return;
            }
            var state = FinderState.instance;
            if (!string.IsNullOrEmpty(state.importPath))
            {
                if (refresh)
                {
                    refresh = false;
                    _ = Inspect(state.importPath);
                }
                return;
            }
            if (state.pending.Count != 0 || refresh)
            {
                var checkExisting = refresh;
                refresh = false;
                _ = ScanPaths(state.pending.Take(24000).ToArray(), checkExisting, true);
            }
        }

        internal static Task ScanProject()
        {
            var paths = AssetDatabase.GetAllAssetPaths().Where(path => ReferenceReader.SafeAssetPath(path) && ReferenceReader.Supports(path))
                .SelectMany(AssetAndMeta).Distinct().Take(24000).ToArray();
            FinderState.instance.importPath = null;
            return ScanPaths(paths, true, false);
        }

        internal static async Task Inspect(string path)
        {
            if (Busy || FinderInstaller.Busy || EditorApplication.isCompiling)
                return;
            Busy = true;
            Status = "Inspecting Unity package…";
            Changed?.Invoke();
            try
            {
                var defines = ActiveDefines();
                var scan = await Task.Run(() => ReferenceReader.ReadUnityPackage(path, ParseDefinition, defines));
                var findings = await Resolve(scan.References);
                var state = FinderState.instance;
                state.importPath = path;
                state.findings = findings;
                state.skipped = scan.Skipped;
                state.SaveState();
                Status = null;
            }
            catch (Exception error)
            {
                Status = error.Message;
            }
            finally
            {
                Busy = false;
                Changed?.Invoke();
            }
        }

        internal static async Task Recheck()
        {
            if (Busy)
                return;
            var state = FinderState.instance;
            if (!string.IsNullOrEmpty(state.importPath))
                await Inspect(state.importPath);
            else
                await ScanPaths(Array.Empty<string>(), true, false);
        }

        internal static void ScheduleRecheck()
        {
            refresh = true;
            nextScan = EditorApplication.timeSinceStartup + 0.65;
        }

        private static async Task ScanPaths(string[] paths, bool checkExisting, bool prompt)
        {
            if (Busy || FinderInstaller.Busy)
                return;
            Busy = true;
            changedDuringScan = new HashSet<string>(StringComparer.Ordinal);
            Status = "Checking package references…";
            Changed?.Invoke();
            var state = FinderState.instance;
            var changedPaths = new HashSet<string>(paths, StringComparer.Ordinal);
            var existing = string.IsNullOrEmpty(state.importPath) ? state.findings : new List<Finding>();
            try
            {
                var defines = ActiveDefines();
                var scan = await Task.Run(() => ReadAssets(paths, defines));
                if (checkExisting)
                    scan.References.AddRange(existing.Where(finding => !changedPaths.Contains(finding.reference.path)).Select(finding => finding.reference));
                var findings = await Resolve(scan.References);
                if (!checkExisting)
                    findings.InsertRange(0, existing.Where(finding => !changedPaths.Contains(finding.reference.path)));
                state.importPath = null;
                state.findings = findings.Where(finding => !changedDuringScan.Contains(finding.reference.path)).Take(4096).ToList();
                state.pending.RemoveAll(path => changedPaths.Contains(path) && !changedDuringScan.Contains(path));
                if (paths.Length != 0)
                    state.skipped = scan.Skipped;
                state.SaveState();
                Status = null;
                showPrompt |= prompt;
            }
            catch (Exception error)
            {
                state.pending.RemoveAll(path => changedPaths.Contains(path) && !changedDuringScan.Contains(path));
                state.SaveState();
                Status = error.Message;
            }
            finally
            {
                changedDuringScan = null;
                Busy = false;
                Changed?.Invoke();
            }
        }

        private static ReferenceScan ReadAssets(IEnumerable<string> paths, ISet<string> defines)
        {
            var scan = new ReferenceScan();
            long budget = 32L * 1024 * 1024;
            foreach (var path in paths)
            {
                if (!ReferenceReader.SafeAssetPath(path))
                    continue;
                try
                {
                    var file = new FileInfo(Path.Combine(Root, path));
                    if (!file.Exists)
                        continue;
                    if (file.Length > ReferenceReader.FileLimit || file.Length > budget || scan.References.Count >= 4096)
                    {
                        scan.Skipped++;
                        continue;
                    }
                    budget -= file.Length;
                    ReferenceReader.Append(path, File.ReadAllBytes(file.FullName), ParseDefinition, defines, scan);
                }
                catch (IOException)
                {
                    scan.Skipped++;
                }
                catch (UnauthorizedAccessException)
                {
                    scan.Skipped++;
                }
            }
            return scan;
        }

        private static AssemblyDefinition ParseDefinition(string text) => JsonUtility.FromJson<AssemblyDefinition>(text);

        private static HashSet<string> ActiveDefines() =>
            new HashSet<string>(EditorUserBuildSettings.activeScriptCompilationDefines, StringComparer.Ordinal);

        private static async Task<List<Finding>> Resolve(IEnumerable<AssetReference> references)
        {
            var all = references.GroupBy(reference => reference.Identity).Select(group => group.First()).Take(4096).ToArray();
            var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor);
            var names = new HashSet<string>(assemblies.Select(assembly => assembly.name), StringComparer.Ordinal);
            foreach (var assembly in assemblies)
                foreach (var reference in assembly.compiledAssemblyReferences)
                    names.Add(Path.GetFileNameWithoutExtension(reference));

            var sdk = FinderInstaller.ProjectSdk();
            var findings = new List<Finding>(all.Length);
            foreach (var reference in all)
            {
                var local = reference.kind == "assemblyName"
                    ? (names.Contains(reference.key) ? reference.key : "")
                    : AssetDatabase.GUIDToAssetPath(reference.key);
                if (string.IsNullOrEmpty(local))
                {
                    findings.Add(new Finding { reference = reference, state = "review", reason = "No public match yet." });
                    continue;
                }
                var owner = reference.kind == "assemblyName" ? null : PackageInfo.FindForAssetPath(local);
                var usable = reference.kind == "assemblyGuid"
                    ? Path.GetExtension(local).Equals(".asmdef", StringComparison.OrdinalIgnoreCase)
                    : reference.kind != "asset" || AssetObjectExists(local, reference);
                findings.Add(new Finding
                {
                    reference = reference,
                    localPath = reference.kind == "assemblyName" ? "" : local,
                    state = usable ? "present" : "review",
                    owner = owner == null ? local : owner.displayName + " " + owner.version,
                    reason = usable ? "" : "The GUID exists in this project. The referenced object could not be resolved."
                });
            }

            var missing = findings.Where(finding => finding.state == "review" && string.IsNullOrEmpty(finding.localPath)).ToArray();
            if (!FinderState.instance.catalogEnabled || missing.Length == 0)
                return findings;
            try
            {
                var catalog = await CatalogClient.Find(missing.Select(finding => finding.reference));
                foreach (var finding in missing)
                {
                    var evidence = catalog[finding.reference.kind + "|" + finding.reference.key];
                    finding.candidates = evidence.Matches.Where(match => match?.package?.name != null)
                        .GroupBy(match => match.package.Identity).Select(group => group.First()).ToArray();
                    var eligible = finding.candidates.Where(match => match.package.indexEligible &&
                        !string.IsNullOrEmpty(match.path) && !string.IsNullOrEmpty(match.package.archiveSha256) &&
                        !string.IsNullOrEmpty(match.package.version) && !match.package.version.Split('+')[0].Contains("-")).ToArray();
                    var sps = finding.reference.sourceSha256 == SpsAssemblySHA256 &&
                        (finding.reference.key == "com.vrcfury.api" || finding.reference.key == "cd59bf9231294ffab8427690942c6a35");
                    if (sps)
                        eligible = eligible.Where(match => match.package.name == "com.vrcfury.vrcfury").ToArray();
                    if (evidence.Incomplete || eligible.Select(match => match.package.name).Distinct().Count() != 1)
                    {
                        finding.reason = evidence.Incomplete ? "Catalog results are incomplete."
                            : finding.candidates.Length > 1 ? "Review the matching packages."
                            : finding.candidates.Length == 1 ? "Check the version and source of this match." : "No public match.";
                        continue;
                    }
                    finding.provider = eligible.OrderByDescending(match => ParseVersion(match.package.version)).First();
                    var required = finding.provider.package.sdk;
                    if (FinderInstaller.UnsupportedSdk(sdk, required))
                    {
                        finding.reason = sdk == "both" || required == "both" ? "Installation unsupported for combined SDK projects."
                            : required == "worlds" ? "Installation unsupported in Avatars projects. Requires the Worlds SDK."
                            : required == "avatars" ? "Installation unsupported in Worlds projects. Requires the Avatars SDK."
                            : "Installation unsupported for combined SDK projects.";
                        continue;
                    }
                    finding.state = "ready";
                    finding.reason = null;
                }
            }
            catch (Exception)
            {
                foreach (var finding in missing)
                    finding.reason = "Catalog lookup is unavailable. Rescan to retry.";
            }
            return findings;
        }

        private static bool AssetObjectExists(string path, AssetReference reference)
        {
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long fileId) &&
                    reference.fileId == fileId && string.Equals(reference.key, guid, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static Version ParseVersion(string value) =>
            Version.TryParse(value.Split('+')[0], out var parsed) ? parsed : new Version(0, 0);

        private static void PromptForNewFindings()
        {
            if (FinderWindow.IsOpen)
                return;
            var state = FinderState.instance;
            var known = new HashSet<string>(state.notified, StringComparer.Ordinal);
            var added = state.findings.Where(finding => finding.state == "ready" && !known.Contains(finding.reference.Identity)).ToArray();
            if (added.Length == 0)
                return;
            state.notified.AddRange(added.Select(finding => finding.reference.Identity));
            state.notified = state.notified.TakeLast(8192).ToList();
            state.SaveState();
            var fileCount = added.Select(finding => finding.reference.path).Distinct().Count();
            var packageCount = added.Select(finding => finding.provider.package.name).Distinct().Count();
            var files = fileCount == 1 ? "1 imported file refers" : fileCount + " imported files refer";
            var packages = packageCount == 1 ? "1 missing package" : packageCount + " missing packages";
            if (EditorUtility.DisplayDialog("Missing package references", files + " to " + packages + ".", "Open", "Ignore"))
                FinderWindow.Open();
        }
    }

    internal sealed class FinderImportHook : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets,
            string[] movedAssets, string[] movedFromAssetPaths, bool didDomainReload) =>
            FinderScanner.RecordChanges(importedAssets, deletedAssets, movedAssets, movedFromAssetPaths, didDomainReload);
    }
}
