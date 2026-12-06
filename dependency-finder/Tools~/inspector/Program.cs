using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Hackebein.DependencyFinder;

if (args.Length != 1 && args.Length != 2)
{
    Console.Error.WriteLine("Usage: dependency-finder-inspect PROJECT [FILE.unitypackage]");
    return 2;
}

try
{
    var project = Path.GetFullPath(args[0]);
    var assets = Path.Combine(project, "Assets");
    if (!Directory.Exists(assets))
        throw new DirectoryNotFoundException("The selected directory has no Unity Assets folder.");
    var json = new JsonSerializerOptions { IncludeFields = true, WriteIndented = true };
    var projectFiles = EnumerateSourceFiles(assets).ToArray();
    var packageFiles = EnumerateSourceFiles(Path.Combine(project, "Packages")).ToArray();
    var allFiles = projectFiles.Concat(packageFiles).ToArray();
    var localGuids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var assemblyNames = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var file in allFiles)
    {
        var extension = Path.GetExtension(file);
        if (extension != ".meta" && extension != ".asmdef")
            continue;
        if (new FileInfo(file).Length > ReferenceReader.FileLimit)
            continue;
        if (extension == ".meta")
        {
            var guid = ReferenceReader.ReadMetaGuid(File.ReadAllText(file));
            if (ReferenceReader.ValidGuid(guid))
                localGuids.TryAdd(guid, Path.GetRelativePath(project, file.Substring(0, file.Length - 5)));
        }
        else
        {
            try
            {
                var name = Parse(File.ReadAllText(file))?.name;
                if (!string.IsNullOrEmpty(name))
                    assemblyNames.TryAdd(name, Path.GetRelativePath(project, file));
            }
            catch (ArgumentException)
            {
                // The scan reports rejected definitions separately.
            }
        }
    }

    ReferenceScan scan;
    if (args.Length == 2)
        scan = ReferenceReader.ReadUnityPackage(args[1], Parse, null);
    else
    {
        scan = new ReferenceScan();
        long remaining = 128L * 1024 * 1024;
        foreach (var file in projectFiles)
        {
            var path = Path.GetRelativePath(project, file).Replace('\\', '/');
            var length = new FileInfo(file).Length;
            if (length > ReferenceReader.FileLimit || length > remaining)
            {
                scan.Skipped++;
                continue;
            }
            remaining -= length;
            ReferenceReader.Append(path, File.ReadAllBytes(file), Parse, null, scan);
        }
    }
    var references = scan.References.GroupBy(reference => reference.Identity).Select(group => group.First()).Select(reference =>
    {
        var keys = reference.kind == "assemblyName" ? assemblyNames : localGuids;
        keys.TryGetValue(reference.key, out var owner);
        return new { reference, localPath = owner, state = owner == null ? "missingOnDisk" : "presentOnDisk" };
    });
    Console.WriteLine(JsonSerializer.Serialize(new { skipped = scan.Skipped, references }, json));
    return 0;

    AssemblyDefinition Parse(string text)
    {
        try { return JsonSerializer.Deserialize<AssemblyDefinition>(text.TrimStart('\uFEFF'), json); }
        catch (JsonException error) { throw new ArgumentException("Malformed assembly definition.", error); }
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static IEnumerable<string> EnumerateSourceFiles(string root)
{
    if (!Directory.Exists(root))
        return Array.Empty<string>();
    var options = new EnumerationOptions
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    return Directory.EnumerateFiles(root, "*", options).Where(ReferenceReader.Supports).Take(24000);
}
