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
                return package == null ? null : Path.Combine(package.resolvedPath, "Editor", "vrc-get~", "vrc-get.exe");
            }
        }

        internal static bool Busy { get; private set; }
        internal static bool Available => Application.platform == RuntimePlatform.WindowsEditor && File.Exists(Executable);

        internal static string ProjectSdk()
        {
            var registered = PackageInfo.GetAllRegisteredPackages();
            var avatars = registered.Any(package => package.name == VpmInstaller.Avatars) ||
                Directory.Exists(Path.Combine(Application.dataPath, "VRCSDK", "SDK3A"));
            var worlds = registered.Any(package => package.name == VpmInstaller.Worlds) ||
                Directory.Exists(Path.Combine(Application.dataPath, "VRCSDK", "SDK3"));
            return avatars && worlds ? "both" : avatars ? "avatars" : worlds ? "worlds" : "";
        }

        internal static bool UnsupportedSdk(string project, string required) => project == "both" || required == "both" ||
            (project == "avatars" && required == "worlds") || (project == "worlds" && required == "avatars");

        internal static async Task<int> Install(IReadOnlyList<CatalogPackage> packages)
        {
            if (Busy || EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Wait for Unity to finish importing or exit Play Mode.");
            if (!Available)
                throw new InvalidOperationException("Installing packages requires the bundled Windows vrc-get executable.");

            var sdk = ProjectSdk();
            var addsAvatars = packages.Any(package => package.sdk == "avatars" || package.name == VpmInstaller.Avatars);
            var addsWorlds = packages.Any(package => package.sdk == "worlds" || package.name == VpmInstaller.Worlds);
            if (packages.Any(package => UnsupportedSdk(sdk, package.sdk)) ||
                (addsAvatars && (addsWorlds || sdk == "worlds")) || (addsWorlds && sdk == "avatars"))
                throw new InvalidOperationException(VpmInstaller.SdkConflict);
            if (packages.GroupBy(package => package.name).Any(group => group.Select(package => package.version).Distinct().Count() > 1))
                throw new InvalidOperationException("Select one version of each package.");

            var registered = PackageInfo.GetAllRegisteredPackages()
                .ToDictionary(package => package.name, package => package.version, StringComparer.Ordinal);
            var installer = new VpmInstaller(ProjectRoot, Executable, registered);
            var installed = 0;

            Busy = true;
            AssetDatabase.DisallowAutoRefresh();
            EditorApplication.LockReloadAssemblies();
            try
            {
                foreach (var package in packages)
                    if (await Task.Run(() => installer.Install(package.name, package.version, package.sdk)))
                        installed++;
                return installed;
            }
            catch (Exception error) when (installed > 0)
            {
                var finished = installed == 1 ? "Installed 1 selected package. " : "Installed " + installed + " selected packages. ";
                throw new InvalidOperationException(finished + error.Message, error);
            }
            finally
            {
                Busy = false;
                EditorApplication.UnlockReloadAssemblies();
                AssetDatabase.AllowAutoRefresh();
                AssetDatabase.Refresh();
            }
        }
    }
}
