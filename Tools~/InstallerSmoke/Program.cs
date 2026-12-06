using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Hackebein.DependencyFinder;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

const string resolver = "com.vrchat.core.vpm-resolver";
const string originalUpm = "{\"dependencies\":{}}";
var executable = Path.GetFullPath(args[0]);
var project = Path.GetFullPath(args[1]);
if (Directory.Exists(project))
    throw new InvalidOperationException("Use a new fixture directory.");
Directory.CreateDirectory(Path.Combine(project, "Assets"));
Directory.CreateDirectory(Path.Combine(project, "Packages"));
Directory.CreateDirectory(Path.Combine(project, "ProjectSettings"));
File.WriteAllText(Path.Combine(project, "ProjectSettings/ProjectVersion.txt"), "m_EditorVersion: 2022.3.22f1\n");
var upm = Path.Combine(project, "Packages/manifest.json");
var vpm = Path.Combine(project, VpmProject.Manifest);
var installed = Path.Combine(project, "Packages", resolver);
File.WriteAllText(upm, originalUpm);
var installer = new VpmInstaller(project, executable);
var stable = Package("0.1.29", "81d3ab96bfa4f7a8efd6699f51400ae69a1dea56cddbe623d3e28500f075bcb9");
var incompatible = Package("0.1.9", "fb282e803c6691853a5bf1b64e10971c5388e9a3059dc671a4c476e414707b7a");

File.WriteAllText(vpm, "{\"locked\":{\"com.vrchat.avatars\":{},\"com.vrchat.worlds\":{}}}");
await Reject(() => installer.Preview(new[] { stable }), "would combine the Avatars and Worlds SDKs");
File.Delete(vpm);
await Reject(() => installer.Preview(new[] { incompatible }), "incompatible with your unity version");
await Reject(() => installer.Preview(new[] { Package(stable.version, new string('0', 64)) }), "does not match the catalog digest");
Unmodified();

var preview = await installer.Preview(new[] { stable });
Pass(preview.additions.Single().version == stable.version, "the pinned CLI preview resolves the requested package");
Unmodified();
File.WriteAllText(upm, originalUpm + "\n");
await Reject(() => Task.Run(() => installer.Apply(preview)), "Project packages changed after the preview");
Pass(!Directory.Exists(installed) && !File.Exists(vpm), "a stale preview writes no package or VPM manifest");
File.WriteAllText(upm, originalUpm);

var work = Path.Combine(project, "Library/Hackebein/DependencyFinder/Install");
var staged = Path.Combine(work, preview.Receipt.id, "Project/Packages", resolver);
Directory.Move(staged, installed);
File.WriteAllText(Path.Combine(work, "applying.json"), JsonConvert.SerializeObject(preview.Receipt));
preview = await installer.Preview(new[] { stable });
Unmodified();
Pass(!File.Exists(Path.Combine(work, "applying.json")), "the next preview recovers an interrupted install");

installer.Apply(preview);
var manifest = JObject.Parse(File.ReadAllText(vpm));
Pass((string)manifest["locked"][resolver]["version"] == stable.version &&
    JObject.Parse(File.ReadAllText(Path.Combine(installed, "package.json")))["version"].Value<string>() == stable.version &&
    File.ReadAllText(upm) == originalUpm, "apply installs the reviewed package and writes its VPM lock");

var existing = Path.Combine(project, "existing-manifest");
Directory.CreateDirectory(Path.Combine(existing, "Packages"));
Directory.CreateDirectory(Path.Combine(existing, "ProjectSettings"));
File.Copy(Path.Combine(project, "ProjectSettings/ProjectVersion.txt"), Path.Combine(existing, "ProjectSettings/ProjectVersion.txt"));
File.WriteAllText(Path.Combine(existing, "Packages/manifest.json"), originalUpm);
var existingManifest = Path.Combine(existing, VpmProject.Manifest);
const string initialVpm = "{\"dependencies\":{},\"locked\":{}}";
File.WriteAllText(existingManifest, initialVpm);
var existingInstaller = new VpmInstaller(existing, executable);
var existingPreview = await existingInstaller.Preview(new[] { stable });
Pass(File.ReadAllText(existingManifest) == initialVpm, "review preserves a pre-existing VPM manifest");
existingInstaller.Apply(existingPreview);
Pass((string)JObject.Parse(File.ReadAllText(existingManifest))["locked"][resolver]["version"] == stable.version,
    "apply replaces a pre-existing VPM manifest with the reviewed lock");

InstallPackage Package(string version, string digest) => new InstallPackage
{
    name = resolver, version = version, sha256 = digest,
    url = $"https://github.com/vrchat/packages/releases/download/resolvers/{resolver}-{version}.zip"
};

void Unmodified() => Pass(!Directory.Exists(installed) && !File.Exists(vpm) && File.ReadAllText(upm) == originalUpm,
    "the review leaves the active project untouched");

static async Task Reject(Func<Task> attempt, string reason)
{
    try { await attempt(); }
    catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("PASS " + reason);
        return;
    }
    catch (InvalidDataException error) when (error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("PASS " + reason);
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + reason);
}

static void Pass(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
