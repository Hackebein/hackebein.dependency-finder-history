using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hackebein.DependencyFinder
{
    internal sealed class FinderWindow : EditorWindow
    {
        private const int InitialFileCount = 3;
        private const int AdditionalFileCount = 16;
        private const string StylePath = "Packages/hackebein.dependency-finder/Editor/FinderWindow.uss";
        private static FinderWindow instance;
        private readonly HashSet<string> excluded = new HashSet<string>(StringComparer.Ordinal);
        private string operation;
        private bool working;
        private bool showResolved;

        internal static bool IsOpen => instance != null;

        [MenuItem("Hackebein/Dependency Finder")]
        internal static void Open()
        {
            var window = GetWindow<FinderWindow>("Dependency Finder");
            window.minSize = new Vector2(380, 300);
            window.Show();
        }

        private void OnEnable()
        {
            instance = this;
            FinderScanner.Changed += RefreshFindings;
        }

        private void OnDisable()
        {
            if (instance == this)
                instance = null;
            FinderScanner.Changed -= RefreshFindings;
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.AddToClassList("finder-window");
            root.EnableInClassList("finder-dark", EditorGUIUtility.isProSkin);
            var stylesheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StylePath);
            if (stylesheet != null && !root.styleSheets.Contains(stylesheet))
                root.styleSheets.Add(stylesheet);
            Draw();
        }

        private void RefreshFindings() => Draw();

        private void Draw()
        {
            var root = rootVisualElement;
            root.Clear();
            var state = FinderState.Current;
            var ready = state.findings.Where(finding => finding.state == "ready" && finding.provider?.package != null)
                .GroupBy(finding => finding.provider.package.name + "@" + finding.provider.package.version).ToArray();
            var review = state.findings.Where(finding => finding.state == "review");
            var resolved = state.findings.Where(finding => finding.state == "present").ToArray();
            var reviewFiles = GroupFiles(review);

            var header = Styled(new VisualElement(), "finder-header");
            header.Add(Text("Missing packages", "finder-title"));
            header.Add(SettingsMenu(state, resolved.Length > 0));
            root.Add(header);

            var status = Text("", "finder-status");
            var footer = Styled(new VisualElement(), "finder-footer");
            footer.Add(status);
            var available = FinderInstaller.Available;
            CatalogPackage[] Selected() => ready.Where(group => !excluded.Contains(group.Key))
                .Select(group => group.First().provider.package).ToArray();
            var install = Styled(new Button(() => _ = InstallAction(Selected())), "finder-install");
            if (!available)
                install.tooltip = "Package installation requires the bundled Windows vrc-get executable.";

            void RefreshSelection()
            {
                var count = ready.Count(group => !excluded.Contains(group.Key));
                install.text = count > 1 ? $"Install {count} packages" : "Install package";
                install.SetEnabled(count > 0 && !working && !FinderScanner.Busy && available);
                status.text = operation ?? FinderScanner.Status ??
                    (ready.Length > 0 && !available ? "Installation requires the Windows Editor and the bundled vrc-get executable." : "");
                status.style.display = status.text.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                footer.style.display = ready.Length > 0 || status.text.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            }

            var scroll = Styled(new ScrollView { viewDataKey = "dependency-finder-scroll" }, "finder-scroll");
            foreach (var group in ready)
                AddPackage(scroll, group, RefreshSelection);
            if (ready.Length == 0 && reviewFiles.Length == 0)
                scroll.Add(Text(state.scannedImport ? "No missing package references." :
                    "Import assets to check for missing packages.", "finder-empty"));
            AddGroup(scroll, "Needs review", reviewFiles, ready.Length == 0);
            if (showResolved)
                AddGroup(scroll, "Resolved files", GroupFiles(resolved), true);
            if (state.skipped > 0)
                scroll.Add(Text(state.skipped == 1 ? "1 file couldn't be checked." :
                    $"{state.skipped} files couldn't be checked.", "finder-notice"));
            root.Add(scroll);
            if (ready.Length > 0)
                footer.Add(install);
            root.Add(footer);
            RefreshSelection();
        }

        private ToolbarMenu SettingsMenu(FinderState state, bool hasResolved)
        {
            var menu = Styled(new ToolbarMenu { text = "Settings" }, "finder-settings");
            menu.tooltip = "The public catalog uses unresolved GUIDs and assembly names after imports.";
            menu.menu.AppendAction("Public catalog lookup", _ =>
            {
                state.catalogEnabled = !state.catalogEnabled;
                state.SaveState();
            }, _ => FinderScanner.Busy || working ? DropdownMenuAction.Status.Disabled : Checked(state.catalogEnabled));
            if (hasResolved)
                menu.menu.AppendAction("Show resolved files", _ =>
                {
                    showResolved = !showResolved;
                    Draw();
                }, _ => Checked(showResolved));
            return menu;
        }

        private static DropdownMenuAction.Status Checked(bool value) =>
            value ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal;

        private void AddPackage(VisualElement parent, IGrouping<string, Finding> group, Action refreshSelection)
        {
            var package = group.First().provider.package;
            var card = Styled(new VisualElement(), "finder-package");
            var header = Styled(new VisualElement(), "finder-package-header");
            var selection = Styled(new Toggle { text = package.Label, value = !excluded.Contains(group.Key) },
                "finder-package-toggle");
            selection.tooltip = package.Label;
            selection.Q<TextElement>(className: Toggle.textUssClassName).enableRichText = false;
            selection.SetEnabled(!working);
            selection.RegisterValueChangedCallback(change =>
            {
                if (change.newValue)
                    excluded.Remove(group.Key);
                else
                    excluded.Add(group.Key);
                operation = null;
                refreshSelection();
            });
            header.Add(selection);
            header.Add(Text(package.version, "finder-version"));
            card.Add(header);
            AddFiles(card, GroupFiles(group), package);
            parent.Add(card);
        }

        private async Task InstallAction(CatalogPackage[] selected)
        {
            if (working || selected.Length == 0)
                return;
            working = true;
            operation = "Installing selected packages…";
            Draw();
            try
            {
                var installed = await FinderInstaller.Install(selected);
                operation = installed == 0 ? "Selected packages are already installed." :
                    installed == 1 ? "Package installed." : installed + " selected packages installed.";
            }
            catch (Exception error)
            {
                operation = error.Message;
            }
            finally
            {
                working = false;
                if (this)
                    Draw();
            }
        }

        private static IGrouping<string, Finding>[] GroupFiles(IEnumerable<Finding> findings) =>
            findings.GroupBy(finding => finding.reference.path, StringComparer.Ordinal).ToArray();

        private static void AddGroup(VisualElement parent, string label, IGrouping<string, Finding>[] files, bool expanded)
        {
            if (files.Length == 0)
                return;
            var group = Styled(new Foldout { text = $"{label} ({files.Length})", value = expanded }, "finder-group");
            if (expanded)
                AddFiles(group, files, null);
            else
                group.RegisterValueChangedCallback(change =>
                {
                    if (change.newValue && group.contentContainer.childCount == 0)
                        AddFiles(group, files, null);
                });
            parent.Add(group);
        }

        private static void AddFiles(VisualElement parent, IGrouping<string, Finding>[] files, CatalogPackage provider)
        {
            var list = new VisualElement();
            parent.Add(list);
            var visible = Math.Min(InitialFileCount, files.Length);
            for (var index = 0; index < visible; index++)
                AddFile(list, files[index], provider);
            if (visible == files.Length)
                return;

            var more = Styled(new Button { text = $"Show more files ({files.Length - visible})" }, "finder-more");
            more.clicked += () =>
            {
                var end = Math.Min(visible + AdditionalFileCount, files.Length);
                while (visible < end)
                    AddFile(list, files[visible++], provider);
                if (visible == files.Length)
                    more.RemoveFromHierarchy();
                else
                    more.text = $"Show more files ({files.Length - visible})";
            };
            parent.Add(more);
        }

        private static void AddFile(VisualElement parent, IGrouping<string, Finding> findings, CatalogPackage provider)
        {
            var entry = Styled(new VisualElement(), "finder-file");
            var row = Styled(new VisualElement(), "finder-file-row");
            var file = Styled(new Button(() => PingAsset(findings.Key))
            {
                text = Path.GetFileName(findings.Key),
                tooltip = findings.Key,
                enableRichText = false
            }, "finder-filename");
            var details = Styled(new VisualElement(), "finder-details");
            details.style.display = DisplayStyle.None;
            var disclosure = Styled(new Button { text = "Details" }, "finder-disclosure");
            disclosure.tooltip = "Show the reference and the matching package file.";
            disclosure.clicked += () =>
            {
                var open = details.style.display == DisplayStyle.None;
                if (open && details.childCount == 0)
                    AddDetails(details, findings, provider);
                details.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
                disclosure.text = open ? "Hide details" : "Details";
            };
            row.Add(file);
            row.Add(disclosure);
            entry.Add(row);

            if (provider == null)
            {
                var providers = Candidates(findings).Select(match => match.package.Label).Distinct().Take(2).ToArray();
                if (providers.Length == 1)
                    entry.Add(Text(providers[0], "finder-note"));
                foreach (var note in findings.SelectMany(finding => new[] { finding.owner, finding.reason })
                             .Where(note => !string.IsNullOrEmpty(note)).Distinct())
                    entry.Add(Text(note, "finder-note"));
            }

            entry.Add(details);
            parent.Add(entry);
        }

        private static void PingAsset(string path)
        {
            if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(0, path.Length - 5);
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset == null)
                return;
            Selection.activeObject = asset;
            EditorGUIUtility.PingObject(asset);
        }

        private static IEnumerable<CatalogMatch> Candidates(IEnumerable<Finding> findings) =>
            findings.SelectMany(finding => finding.candidates ?? Array.Empty<CatalogMatch>());

        private static void AddDetails(VisualElement parent, IGrouping<string, Finding> findings, CatalogPackage provider)
        {
            parent.Add(Text(findings.Key, "finder-evidence"));
            foreach (var finding in findings)
            {
                var reference = finding.reference;
                var kind = reference.kind == "assemblyName" ? "Assembly" : "GUID";
                var line = reference.line > 0 ? $" · line {reference.line}" : "";
                var key = Text($"{kind} {reference.key}{line}", "finder-evidence");
                key.selection.isSelectable = true;
                if (reference.fileId != 0)
                    key.tooltip = $"File ID {reference.fileId}";
                parent.Add(key);
            }
            var matches = Candidates(findings).ToArray();
            var matchingFiles = matches.Select(match =>
            {
                var prefix = $"Packages/{match.package.name}/";
                var path = match.path != null && match.path.StartsWith(prefix, StringComparison.Ordinal)
                    ? match.path.Substring(prefix.Length) : match.path;
                return provider != null && provider.Identity == match.package.Identity
                    ? path : $"{match.package.Label} {match.package.version} · {path}";
            }).Where(path => !string.IsNullOrEmpty(path)).Distinct();
            foreach (var path in matchingFiles)
                parent.Add(Text($"Matches {path}", "finder-evidence"));
            foreach (var source in matches.SelectMany(match => match.package.sources ?? Array.Empty<string>()).Distinct())
                if (Uri.TryCreate(source, UriKind.Absolute, out var url) && url.Scheme == "https")
                    parent.Add(Styled(new Button(() => Application.OpenURL(url.AbsoluteUri))
                        { text = "View package source", tooltip = source }, "finder-more"));
        }

        private static Label Text(string text, string className) =>
            Styled(new Label(text) { enableRichText = false }, className);

        private static T Styled<T>(T element, string className) where T : VisualElement
        {
            element.AddToClassList(className);
            return element;
        }
    }
}
