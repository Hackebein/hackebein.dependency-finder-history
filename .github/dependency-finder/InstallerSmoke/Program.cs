using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Hackebein.DependencyFinder;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

const string upmContents = "{\"dependencies\":{}}";
const string resolver = "com.vrchat.core.vpm-resolver";
const string leaf = "hackebein.fixture.leaf";
const string consumer = "hackebein.fixture.consumer";
const string needsWorlds = "hackebein.fixture.needs-worlds";
const string needsAvatars = "hackebein.fixture.needs-avatars";
const string sdkVersion = "99.0.0";
var executable = Path.GetFullPath(args[0]);
var fixture = Path.GetFullPath(args[1]);
if (Directory.Exists(fixture))
    throw new InvalidOperationException("Use a new fixture directory.");

var project = CreateProject("Open Unity project");
var installer = new VpmInstaller(project, executable);
await Reject(() => installer.Install(resolver, "0.1.9"), "incompatible with this Unity version");
Pass(!File.Exists(Path.Combine(project, "Packages/vpm-manifest.json")), "the incompatible package writes no VPM manifest");
Pass(await installer.Install(resolver, "0.1.29"), "a single install adds the official Resolver to the open project");
Pass(HasPackage(project, resolver, "0.1.29"), "the Resolver files and lock are in the open project");
Pass(!await installer.Install(resolver, "0.1.29"), "an installed package at the requested version is left alone");
Pass(File.ReadAllText(Path.Combine(project, "Packages/manifest.json")) == upmContents &&
    !Directory.Exists(Path.Combine(project, "Library/Hackebein/DependencyFinder/Install")), "the installer uses the open project without a staging project");

var localSources = new List<string>();
try
{
    await Register(leaf, "1.0.0");
    await Register(consumer, "1.0.0", leaf, "1.0.0");
    var avatars = await Register(VpmInstaller.Avatars, sdkVersion);
    var worlds = await Register(VpmInstaller.Worlds, sdkVersion);
    await Register(needsWorlds, "1.0.0", VpmInstaller.Worlds, sdkVersion);
    await Register(needsAvatars, "1.0.0", VpmInstaller.Avatars, sdkVersion);

    var additive = CreateProject("Project with a transitive dependency");
    Pass(await new VpmInstaller(additive, executable).Install(consumer, "1.0.0") &&
        HasPackage(additive, consumer, "1.0.0") && HasPackage(additive, leaf, "1.0.0"),
        "vrc-get's prompt is answered for compatible dependency additions");

    await CheckOppositeSdk("Avatars project", VpmInstaller.Avatars, avatars, VpmInstaller.Worlds, needsWorlds);
    await CheckOppositeSdk("Worlds project", VpmInstaller.Worlds, worlds, VpmInstaller.Avatars, needsAvatars);
}
finally
{
    foreach (var source in localSources)
        await UserPackage("remove", source);
}

string CreateProject(string name)
{
    var path = Path.Combine(fixture, name);
    Directory.CreateDirectory(Path.Combine(path, "Assets"));
    Directory.CreateDirectory(Path.Combine(path, "Packages"));
    Directory.CreateDirectory(Path.Combine(path, "ProjectSettings"));
    File.WriteAllText(Path.Combine(path, "ProjectSettings/ProjectVersion.txt"), "m_EditorVersion: 2022.3.22f1\n");
    File.WriteAllText(Path.Combine(path, "Packages/manifest.json"), upmContents);
    return path;
}

async Task<string> Register(string name, string version, string dependency = null, string required = null)
{
    var path = Path.Combine(fixture, "Sources", name);
    Directory.CreateDirectory(path);
    var manifest = new JObject { ["name"] = name, ["version"] = version };
    if (dependency != null)
        manifest["vpmDependencies"] = new JObject { [dependency] = required };
    File.WriteAllText(Path.Combine(path, "package.json"), manifest.ToString(Formatting.None));
    await UserPackage("add", path);
    localSources.Add(path);
    return path;
}

async Task UserPackage(string action, string path)
{
    var start = new ProcessStartInfo { FileName = executable, UseShellExecute = false };
    foreach (var argument in new[] { "user-package", action, path })
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start);
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
        throw new InvalidOperationException("Could not " + action + " fixture package " + path);
}

async Task CheckOppositeSdk(string label, string existing, string source, string opposite, string dependsOnOpposite)
{
    var path = CreateProject(label);
    var current = Path.Combine(path, "Packages", existing);
    Directory.CreateDirectory(current);
    File.Copy(Path.Combine(source, "package.json"), Path.Combine(current, "package.json"));
    var target = new VpmInstaller(path, executable);
    await Reject(() => target.Install(opposite, sdkVersion), VpmInstaller.SdkConflict);
    await Reject(() => target.Install(dependsOnOpposite, "1.0.0"), VpmInstaller.SdkConflict);
    Pass(Directory.GetDirectories(Path.Combine(path, "Packages")).Single() == current &&
        !File.Exists(Path.Combine(path, "Packages/vpm-manifest.json")), label + " blocks direct and transitive opposite SDK installs");
}

static bool HasPackage(string project, string name, string version)
{
    var file = Path.Combine(project, "Packages", name, "package.json");
    var vpm = Path.Combine(project, "Packages/vpm-manifest.json");
    return File.Exists(file) && (string)JObject.Parse(File.ReadAllText(file))["version"] == version &&
        (string)JObject.Parse(File.ReadAllText(vpm))["locked"]?[name]?["version"] == version;
}

static async Task Reject(Func<Task> attempt, string reason)
{
    try { await attempt(); }
    catch (InvalidOperationException error) when (error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase))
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
