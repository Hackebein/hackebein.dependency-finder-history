using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Hackebein.DependencyFinder
{
    [Serializable]
    internal sealed class InstallPackage
    {
        public string name;
        public string version;
        public string sha256;
        public string url;
    }

    [Serializable]
    internal sealed class InstallPlan
    {
        public string id;
        public InstallPackage[] additions = Array.Empty<InstallPackage>();
        public string error = null;
    }

    internal static class FinderInstaller
    {
        [Serializable] private sealed class PlanInput { public InstallPackage[] packages; }

        private static string ProjectRoot => Directory.GetParent(Application.dataPath).FullName;
        private static string ToolsPath
        {
            get
            {
                var package = PackageInfo.FindForAssembly(typeof(FinderInstaller).Assembly);
                return package == null ? "" : Path.Combine(package.resolvedPath, "Tools~", "win-x64");
            }
        }

        internal static bool Busy { get; private set; }
        internal static bool Available => Application.platform == RuntimePlatform.WindowsEditor &&
            !string.IsNullOrEmpty(ToolsPath) &&
            File.Exists(Path.Combine(ToolsPath, "dependency-finder-install.exe")) &&
            File.Exists(Path.Combine(ToolsPath, "vrc-get.exe"));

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

        internal static Task<InstallPlan> Plan(IEnumerable<CatalogPackage> packages)
        {
            var entries = packages.Select(package => new InstallPackage
            {
                name = package.name, version = package.version, sha256 = package.archiveSha256,
                url = string.IsNullOrEmpty(package.downloadUrl)
                    ? CatalogClient.Origin + "/files/" + Uri.EscapeDataString(package.name) + "/" +
                        Uri.EscapeDataString(package.version) + "/" + Uri.EscapeDataString(package.archiveSha256)
                    : package.downloadUrl
            }).ToArray();
            return Run("plan", JsonUtility.ToJson(new PlanInput { packages = entries }));
        }

        internal static async Task<InstallPlan> Apply(InstallPlan plan)
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Wait for Unity to finish importing or exit Play Mode.");
            AssetDatabase.DisallowAutoRefresh();
            EditorApplication.LockReloadAssemblies();
            try
            {
                return await Run("apply", JsonUtility.ToJson(new InstallPlan { id = plan.id }));
            }
            finally
            {
                EditorApplication.UnlockReloadAssemblies();
                AssetDatabase.AllowAutoRefresh();
                AssetDatabase.Refresh();
            }
        }

        private static async Task<InstallPlan> Run(string command, string input)
        {
            if (Busy || !Available || ProjectSdk() == "both")
                throw new InvalidOperationException("The install helper is unavailable for this project.");
            Busy = true;
            try
            {
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = Path.Combine(ToolsPath, "dependency-finder-install.exe"),
                        Arguments = command + " \"" + ProjectRoot + "\" \"" + Path.Combine(ToolsPath, "vrc-get.exe") + "\"",
                        WorkingDirectory = ProjectRoot,
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    if (!process.Start())
                        throw new InvalidOperationException("The install helper could not start.");
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    await process.StandardInput.WriteAsync(input);
                    process.StandardInput.Close();
                    await Task.WhenAll(output, error);
                    await Task.Run(() => process.WaitForExit());
                    var plan = string.IsNullOrEmpty(output.Result) ? null : JsonUtility.FromJson<InstallPlan>(output.Result);
                    if (process.ExitCode != 0 || plan == null || !string.IsNullOrEmpty(plan.error))
                        throw new InvalidOperationException(plan?.error ?? "The install helper failed. Check the Unity Console.");
                    return plan;
                }
            }
            finally
            {
                Busy = false;
            }
        }
    }
}
