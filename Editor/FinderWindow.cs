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
            var missing = state.findings.Where(finding => finding.state == "ready" || finding.state == "review").ToArray();
            var packages = missing.Where(finding => finding.provider?.package != null)
                .GroupBy(finding => finding.provider.package.name + "@" + finding.provider.package.version).ToArray();
            var ready = packages.Where(IsInstallable).ToArray();
            var unassigned = GroupFiles(missing.Where(finding => finding.provider?.package == null));
            var resolved = state.findings.Where(finding => finding.state == "present").ToArray();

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
            foreach (var group in packages)
                AddPackage(scroll, group, RefreshSelection);
            if (unassigned.Length > 0)
            {
                var files = Styled(new VisualElement(), "finder-unassigned");
                AddFiles(files, unassigned);
                scroll.Add(files);
            }
            if (missing.Length == 0)
                scroll.Add(Text(state.scannedImport ? "No missing package references." :
                    "Import assets to check for missing packages.", "finder-empty"));
            if (showResolved && resolved.Length > 0)
            {
                var files = GroupFiles(resolved);
                var group = Styled(new Foldout { text = $"Resolved files ({files.Length})", value = true }, "finder-group");
                AddFiles(group, files);
                scroll.Add(group);
            }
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

        private static bool IsInstallable(IEnumerable<Finding> findings) => findings.All(finding => finding.state == "ready");

        private void AddPackage(VisualElement parent, IGrouping<string, Finding> group, Action refreshSelection)
        {
            var package = group.First().provider.package;
            var installable = IsInstallable(group);
            var card = Styled(new VisualElement(), "finder-package");
            var header = Styled(new VisualElement(), "finder-package-header");
            var heading = Styled(new VisualElement(), "finder-package-heading");
            var selection = Styled(new Toggle { value = installable && !excluded.Contains(group.Key) },
                "finder-package-toggle");
            selection.tooltip = package.Label;
            selection.SetEnabled(installable && !working);
            var title = Text(package.Label, "finder-package-name");
            heading.Add(selection);
            heading.Add(title);
            if (installable)
            {
                title.pickingMode = PickingMode.Position;
                title.AddManipulator(new Clickable(() =>
                {
                    if (selection.enabledSelf)
                        selection.value = !selection.value;
                }));
                selection.RegisterValueChangedCallback(change =>
                {
                    if (change.newValue)
                        excluded.Remove(group.Key);
                    else
                        excluded.Add(group.Key);
                    operation = null;
                    refreshSelection();
                });
            }
            else
                heading.Add(Warning(group, "This package could not be verified for installation."));
            header.Add(heading);
            header.Add(Text(package.version, "finder-version"));
            card.Add(header);
            AddFiles(card, GroupFiles(group));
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

        private static void AddFiles(VisualElement parent, IGrouping<string, Finding>[] files)
        {
            var list = new VisualElement();
            parent.Add(list);
            var visible = Math.Min(InitialFileCount, files.Length);
            for (var index = 0; index < visible; index++)
                AddFile(list, files[index]);
            if (visible == files.Length)
                return;

            var more = Styled(new Button { text = $"Show more files ({files.Length - visible})" }, "finder-more");
            more.clicked += () =>
            {
                var end = Math.Min(visible + AdditionalFileCount, files.Length);
                while (visible < end)
                    AddFile(list, files[visible++]);
                if (visible == files.Length)
                    more.RemoveFromHierarchy();
                else
                    more.text = $"Show more files ({files.Length - visible})";
            };
            parent.Add(more);
        }

        private static void AddFile(VisualElement parent, IGrouping<string, Finding> findings)
        {
            var entry = Styled(new VisualElement(), "finder-file");
            var owners = findings.Select(finding => finding.owner).Where(owner => !string.IsNullOrEmpty(owner)).Distinct();
            var file = Styled(new Button(() => PingAsset(findings.Key))
            {
                text = Path.GetFileName(findings.Key),
                tooltip = string.Join("\n", new[] { findings.Key }.Concat(owners)) + "\nRight-click for reference details.",
                displayTooltipWhenElided = false,
                enableRichText = false
            }, "finder-filename");
            file.AddManipulator(new ContextualMenuManipulator(menu => AddReferenceMenu(menu.menu, findings)));
            entry.Add(file);
            if (findings.Any(finding => finding.state != "present" && finding.provider?.package == null))
                entry.Add(Warning(findings, "No package could be confirmed for this file."));
            parent.Add(entry);
        }

        private static Image Warning(IEnumerable<Finding> findings, string fallback)
        {
            var reason = string.Join("\n", findings.Select(finding => finding.reason)
                .Where(reason => !string.IsNullOrEmpty(reason)).Distinct());
            return Styled(new Image
            {
                image = EditorGUIUtility.IconContent("console.erroricon.sml").image,
                pickingMode = PickingMode.Position,
                tooltip = reason.Length > 0 ? reason : fallback
            }, "finder-warning");
        }

        private static void AddReferenceMenu(DropdownMenu menu, IGrouping<string, Finding> findings)
        {
            menu.AppendAction("Copy asset path", _ => EditorGUIUtility.systemCopyBuffer = findings.Key);
            var keys = findings.Select(finding => (finding.reference.kind, finding.reference.key)).Distinct().Take(2).ToArray();
            if (keys.Length == 1)
            {
                var key = keys[0];
                var copy = key.kind == "assemblyName" ? "Copy assembly name" : "Copy GUID";
                menu.AppendAction(copy, _ => EditorGUIUtility.systemCopyBuffer = key.key);
            }
            menu.AppendAction("Copy reference details", _ => EditorGUIUtility.systemCopyBuffer = ReferenceDetails(findings));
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

        private static string ReferenceDetails(IGrouping<string, Finding> findings)
        {
            var lines = new List<string> { findings.Key };
            foreach (var finding in findings)
            {
                var reference = finding.reference;
                var kind = reference.kind == "assemblyName" ? "Assembly" : "GUID";
                var line = reference.line > 0 ? $" · line {reference.line}" : "";
                var fileId = reference.fileId != 0 ? $" · File ID {reference.fileId}" : "";
                lines.Add("");
                lines.Add($"{kind} {reference.key}{line}{fileId}");
                if (!string.IsNullOrEmpty(finding.owner))
                    lines.Add(finding.owner);
                if (!string.IsNullOrEmpty(finding.reason))
                    lines.Add(finding.reason);
                foreach (var match in finding.candidates ?? Array.Empty<CatalogMatch>())
                {
                    if (match?.package == null)
                        continue;
                    lines.Add($"{match.package.Label} {match.package.version} · {match.path}");
                    foreach (var source in match.package.sources ?? Array.Empty<string>())
                        if (Uri.TryCreate(source, UriKind.Absolute, out var url) && url.Scheme == "https")
                            lines.Add(url.AbsoluteUri);
                }
            }
            return string.Join("\n", lines);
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
