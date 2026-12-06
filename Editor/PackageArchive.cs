using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Hackebein.DependencyFinder
{
    internal static class PackageArchive
    {
        private const long DownloadLimit = 512L * 1024 * 1024;
        private const long ExpandedLimit = 2L * 1024 * 1024 * 1024;
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { MaxAutomaticRedirections = 5 });

        internal static async Task Verify(InstallPackage package, string archivePath, SortedDictionary<string, string> files, CancellationToken token)
        {
            if (!Uri.TryCreate(package.url, UriKind.Absolute, out var source) || !Https(source))
                throw new InvalidOperationException("The selected package needs a verified HTTPS archive source.");

            using (var response = await Http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                if (!Https(response.RequestMessage.RequestUri) || response.Content.Headers.ContentLength > DownloadLimit)
                    throw new InvalidDataException("The archive download was invalid or too large.");
                using var input = await response.Content.ReadAsStreamAsync();
                using var output = File.Create(archivePath);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                {
                    total += count;
                    if (total > DownloadLimit)
                        throw new InvalidDataException("The archive download was too large.");
                    await output.WriteAsync(buffer, 0, count, token);
                }
            }

            using var stream = File.OpenRead(archivePath);
            if (!string.Equals(Digest(stream), package.sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloadable archive does not match the catalog digest for " + package.name + ".");
            stream.Position = 0;
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var unseen = new HashSet<string>(files.Keys, StringComparer.Ordinal);
            long expanded = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    continue;
                var kind = (entry.ExternalAttributes >> 16) & 0xF000;
                if (entry.Length > ExpandedLimit - expanded || (kind != 0 && kind != 0x8000) || !unseen.Remove(entry.FullName))
                    throw new InvalidDataException("The staged files do not match the archive for " + package.name + ".");
                expanded += entry.Length;
                using var content = entry.Open();
                if (Digest(content) != files[entry.FullName])
                    throw new InvalidDataException("The staged files do not match the archive for " + package.name + ".");
            }
            if (unseen.Count != 0)
                throw new InvalidDataException("The staged files do not match the archive for " + package.name + ".");
        }

        private static bool Https(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

        internal static SortedDictionary<string, string> ReadFiles(string package)
        {
            VpmProject.RequireOrdinaryDirectory(package);
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var remaining = new Stack<string>();
            remaining.Push(package);
            while (remaining.Count > 0)
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(remaining.Pop()))
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("A staged package contains a linked file or folder.");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        remaining.Push(path);
                        continue;
                    }
                    using var file = File.OpenRead(path);
                    files.Add(Path.GetRelativePath(package, path).Replace('\\', '/'), Digest(file));
                }
            }
            return files;
        }

        internal static string TreeDigest(string package) => TreeDigest(ReadFiles(package));

        internal static string TreeDigest(SortedDictionary<string, string> files)
        {
            // Match the journal format used by the earlier Windows helper.
            var json = JsonConvert.SerializeObject(files).Replace("&", "\\u0026").Replace("<", "\\u003c").Replace(">", "\\u003e");
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return Digest(bytes);
        }

        private static string Digest(Stream stream)
        {
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
    }
}
