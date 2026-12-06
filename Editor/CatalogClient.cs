using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Hackebein.DependencyFinder
{
    [Serializable]
    internal sealed class CatalogPackage
    {
        public string name = null;
        public string version = null;
        public string archiveSha256 = null;
        public string displayName = null;
        public string downloadUrl = null;
        public string[] sources = Array.Empty<string>();
        public bool indexEligible = false;
        public string sdk = null;
        internal string Identity => name + "@" + version + "#" + archiveSha256;
        internal string Label => string.IsNullOrEmpty(displayName) ? name : displayName;
    }

    [Serializable]
    internal sealed class CatalogMatch
    {
        public CatalogPackage package = null;
        public string path = null;
    }

    internal sealed class LookupEvidence
    {
        internal readonly List<CatalogMatch> Matches = new List<CatalogMatch>();
        internal bool Incomplete;
    }

    internal static class CatalogClient
    {
        internal const string Origin = "https://vpmm.dev";
        private const int BatchLimit = 32;
        private const int PageLimit = 4;

        [Serializable]
        private sealed class GuidQuery
        {
            public string[] guids;
        }

        [Serializable]
        private sealed class CatalogGroup
        {
            public string key = null;
            public string role = null;
            public CatalogMatch[] matches = Array.Empty<CatalogMatch>();
        }

        [Serializable]
        private sealed class CatalogPage
        {
            public CatalogGroup[] results = Array.Empty<CatalogGroup>();
            public string nextCursor = null;
            public bool partial = false;
        }

        internal static async Task<Dictionary<string, LookupEvidence>> Find(IEnumerable<AssetReference> unresolved)
        {
            var result = new Dictionary<string, LookupEvidence>(StringComparer.Ordinal);
            foreach (var group in unresolved.GroupBy(reference => reference.kind))
            {
                var keys = group.Select(reference => reference.key).Distinct().ToArray();
                for (var start = 0; start < keys.Length; start += BatchLimit)
                {
                    var batch = keys.Skip(start).Take(BatchLimit).ToArray();
                    var isAsset = group.Key == "asset";
                    var path = isAsset ? "/api/search/guids" : "/api/search/asmdef";
                    var body = isAsset
                        ? JsonUtility.ToJson(new GuidQuery { guids = batch })
                        : JsonUtility.ToJson(new AssemblyDefinition
                        {
                            name = "Hackebein.DependencyFinder.Lookup",
                            references = group.Key == "assemblyGuid" ? batch.Select(key => "GUID:" + key).ToArray() : batch
                        });
                    foreach (var key in batch)
                        result[group.Key + "|" + key] = new LookupEvidence();
                    string cursor = null;
                    var incomplete = false;
                    for (var pageIndex = 0; pageIndex < PageLimit; pageIndex++)
                    {
                        var page = await Post(path + (string.IsNullOrEmpty(cursor) ? "" : "?cursor=" + Uri.EscapeDataString(cursor)), body);
                        incomplete |= page.partial;
                        foreach (var item in page.results ?? Array.Empty<CatalogGroup>())
                        {
                            if (!isAsset && item.role != "reference")
                                continue;
                            var key = group.Key == "assemblyGuid" && item.key != null && item.key.StartsWith("GUID:", StringComparison.Ordinal)
                                ? item.key.Substring(5)
                                : item.key;
                            if (key != null && result.TryGetValue(group.Key + "|" + key, out var evidence))
                                evidence.Matches.AddRange(item.matches ?? Array.Empty<CatalogMatch>());
                        }
                        cursor = page.nextCursor;
                        if (string.IsNullOrEmpty(cursor))
                            break;
                    }
                    foreach (var key in batch)
                        result[group.Key + "|" + key].Incomplete = incomplete || !string.IsNullOrEmpty(cursor);
                }
            }
            return result;
        }

        private static Task<CatalogPage> Post(string path, string body)
        {
            var response = new TaskCompletionSource<CatalogPage>();
            var request = new UnityWebRequest(Origin + path, "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 12
            };
            request.SetRequestHeader("Content-Type", "application/json");
            try
            {
                request.SendWebRequest().completed += _ =>
                {
                    try
                    {
                        if (request.result != UnityWebRequest.Result.Success)
                            throw new InvalidOperationException("Catalog lookup is unavailable (" + request.responseCode + ").");
                        var page = JsonUtility.FromJson<CatalogPage>(request.downloadHandler.text);
                        if (page == null)
                            throw new InvalidOperationException("The catalog returned an invalid response.");
                        response.TrySetResult(page);
                    }
                    catch (Exception error)
                    {
                        response.TrySetException(error);
                    }
                    finally
                    {
                        request.Dispose();
                    }
                };
            }
            catch (Exception error)
            {
                request.Dispose();
                response.TrySetException(error);
            }
            return response.Task;
        }
    }
}
