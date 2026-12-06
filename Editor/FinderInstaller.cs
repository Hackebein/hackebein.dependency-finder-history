using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Hackebein.DependencyFinder
{
    internal static class FinderInstaller
    {
        private static string ProjectRoot => Directory.GetParent(Application.dataPath).FullName;

        private static string Executable
        {
            get
            {
                var package = PackageInfo.FindForAssembly(typeof(FinderInstaller).Assembly);
                return package == null ? null : Path.Combine(package.resolvedPath, "Tools~", "win-x64", "vrc-get.exe");
            }
        }

        internal static bool Busy { get; private set; }
        internal static bool Available => Application.platform == RuntimePlatform.WindowsEditor && File.Exists(Executable);

        internal static string ProjectSdk()
        {
            var registered = PackageInfo.GetAllRegisteredPackages();
            var avatars = registered.Any(package => package.name == "com.vrchat.avatars") ||
                Directory.Exists(Path.Combine(Application.dataPath, "VRCSDK", "SDK3A"));
            var worlds = registered.Any(package => package.name == "com.vrchat.worlds") ||
                Directory.Exists(Path.Combine(Application.dataPath, "VRCSDK", "SDK3"));
            return avatars && worlds ? "both" : avatars ? "avatars" : worlds ? "worlds" : "";
        }

        internal static bool UnsupportedSdk(string project, string required) => project == "both" || required == "both" ||
            (project == "avatars" && required == "worlds") || (project == "worlds" && required == "avatars");

        internal static async Task<InstallPlan> Plan(IEnumerable<CatalogPackage> packages)
        {
            if (Busy || !Available || ProjectSdk() == "both")
                throw new InvalidOperationException("Package installation is unavailable for this project.");
            var installer = new VpmInstaller(ProjectRoot, Executable);
            var entries = packages.Select(package => new InstallPackage
            {
                name = package.name, version = package.version, sha256 = package.archiveSha256,
                url = string.IsNullOrEmpty(package.downloadUrl)
                    ? CatalogClient.Origin + "/files/" + Uri.EscapeDataString(package.name) + "/" +
                        Uri.EscapeDataString(package.version) + "/" + Uri.EscapeDataString(package.archiveSha256)
                    : package.downloadUrl
            }).ToArray();

            Busy = true;
            InstallPlan plan = null;
            try
            {
                plan = await Task.Run(() => installer.Preview(entries));
                CheckProject(plan);
                return plan;
            }
            catch
            {
                Discard(plan);
                throw;
            }
            finally
            {
                Busy = false;
            }
        }

        internal static async Task Apply(InstallPlan plan)
        {
            if (Busy || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Wait for Unity to finish importing or exit Play Mode.");
            CheckProject(plan);

            Busy = true;
            AssetDatabase.DisallowAutoRefresh();
            EditorApplication.LockReloadAssemblies();
            try
            {
                await Task.Run(() => plan.Installer.Apply(plan));
            }
            finally
            {
                Busy = false;
                EditorApplication.UnlockReloadAssemblies();
                AssetDatabase.AllowAutoRefresh();
                AssetDatabase.Refresh();
            }
        }

        internal static void Discard(InstallPlan plan)
        {
            if (plan != null)
                _ = Task.Run(() => plan.Installer.Discard(plan));
        }

        private static void CheckProject(InstallPlan plan)
        {
            if (UnsupportedSdk(ProjectSdk(), plan.Sdk))
                throw new InvalidOperationException("Installation unsupported for this project's VRChat SDK.");
            foreach (var guid in plan.LegacyGuids)
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path) && path.StartsWith("Assets/", StringComparison.Ordinal))
                    throw new InvalidOperationException("The installation would replace a legacy asset at " + path + ".");
            }
        }
    }
}
