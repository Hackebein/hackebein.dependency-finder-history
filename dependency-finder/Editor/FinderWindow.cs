using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hackebein.DependencyFinder
{
    internal sealed class FinderWindow : EditorWindow
    {
        private const int InitialFileCount = 3;
        private const int AdditionalFileCount = 16;
        private static FinderWindow instance;
        private readonly HashSet<string> excluded = new HashSet<string>(StringComparer.Ordinal);
        private InstallPlan plan;
        private string operation;
        private bool working;

        internal static bool IsOpen => instance != null;

        [MenuItem("Hackebein/Dependency Finder")]
        internal static void Open()
        {
            var window = GetWindow<FinderWindow>("Dependency Finder");
            window.minSize = new Vector2(420, 290);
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

        public void CreateGUI() => Draw();

        private void RefreshFindings()
        {
            plan = null;
            if (!working)
                operation = null;
            Draw();
        }

        private void Draw()
        {
            var root = rootVisualElement;
            root.Clear();
            root.style.paddingLeft = 10;
            root.style.paddingRight = 10;
            root.style.paddingTop = 8;
            root.style.paddingBottom = 8;
            var state = FinderState.instance;

            var toolbar = Row();
            toolbar.style.flexWrap = Wrap.Wrap;
            var rescan = new Button(() => _ = FinderScanner.ScanProject()) { text = "Scan project" };
            rescan.SetEnabled(!FinderScanner.Busy && !working);
            toolbar.Add(rescan);
            var inspect = new Button(() =>
            {
                var path = EditorUtility.OpenFilePanel("Inspect Unity Package", "", "unitypackage");
                if (!string.IsNullOrEmpty(path))
                    _ = FinderScanner.Inspect(path);
            }) { text = "Inspect Unity Package…" };
            inspect.SetEnabled(!FinderScanner.Busy && !working);
            toolbar.Add(inspect);
            var lookup = new Toggle("Public catalog lookup") { value = state.catalogEnabled };
            lookup.tooltip = "Send unresolved GUIDs and assembly names to the public VPMM catalog.";
            lookup.SetEnabled(!FinderScanner.Busy && !working);
            lookup.RegisterValueChangedCallback(change =>
            {
                state.catalogEnabled = change.newValue;
                state.SaveState();
                _ = FinderScanner.Recheck();
            });
            toolbar.Add(lookup);
            root.Add(toolbar);

            var ready = state.findings.Where(finding => finding.state == "ready" && finding.provider?.package != null)
                .GroupBy(finding => finding.provider.package.Identity).ToArray();
            var uncertain = state.findings.Where(finding => finding.state == "review").ToArray();
            var present = state.findings.Where(finding => finding.state == "present").ToArray();
            var selected = ready.Where(group => !excluded.Contains(group.Key)).Select(group => group.First().provider.package).ToArray();
            root.Add(Text(operation ?? FinderScanner.Status ??
                (ready.Length > 0 ? ready.Length + (ready.Length == 1 ? " package ready to review" : " packages ready to review")
                    : uncertain.Length > 0 ? "Review missing references" : state.initialized || state.findings.Count > 0
                        ? "No missing references found" : "Scan the project or inspect a Unity package.")));

            var scroll = new ScrollView();
            scroll.style.flexGrow = 1;
            foreach (var group in ready)
            {
                var package = group.First().provider.package;
                var selectedPackage = new Toggle(package.Label + "   " + package.version) { value = !excluded.Contains(group.Key) };
                selectedPackage.RegisterValueChangedCallback(change =>
                {
                    if (change.newValue)
                        excluded.Remove(group.Key);
                    else
                        excluded.Add(group.Key);
                    plan = null;
                    Draw();
                });
                selectedPackage.SetEnabled(!working);
                scroll.Add(selectedPackage);
                AddFiles(scroll, group.ToArray());
            }
            AddGroup(scroll, "Needs review", uncertain, ready.Length == 0);
            AddGroup(scroll, "Already in project", present, false);
            if (state.skipped > 0)
                scroll.Add(Text(state.skipped + " files skipped during inspection."));
            if (plan != null)
            {
                var proposed = new Foldout { text = "Proposed changes (" + plan.additions.Length + ")", value = true };
                foreach (var package in plan.additions)
                    proposed.Add(Text(package.name + " " + package.version));
                scroll.Add(proposed);
            }
            root.Add(scroll);

            var footer = Row();
            footer.style.justifyContent = Justify.FlexEnd;
            if (!string.IsNullOrEmpty(state.importPath))
            {
                var import = new Button(() =>
                {
                    var path = state.importPath;
                    state.importPath = null;
                    state.SaveState();
                    AssetDatabase.ImportPackage(path, true);
                }) { text = "Import Unity package" };
                import.SetEnabled(!working && !FinderScanner.Busy);
                footer.Add(import);
            }
            if (selected.Length > 0)
            {
                var action = new Button(() => _ = InstallAction(selected))
                {
                    text = plan == null ? "Review install" : "Install " + plan.additions.Length +
                        (plan.additions.Length == 1 ? " package" : " packages")
                };
                action.SetEnabled(!working && !FinderScanner.Busy && FinderInstaller.Available);
                if (!FinderInstaller.Available)
                    action.tooltip = "The Windows install helper is unavailable for this package.";
                footer.Add(action);
            }
            root.Add(footer);
        }

        private async Task InstallAction(CatalogPackage[] selected)
        {
            if (working)
                return;
            working = true;
            operation = plan == null ? "Preparing install preview…" : "Installing selected packages…";
            Draw();
            try
            {
                if (plan == null)
                {
                    plan = await FinderInstaller.Plan(selected);
                    operation = "Review the proposed package changes.";
                }
                else
                {
                    await FinderInstaller.Apply(plan);
                    plan = null;
                    operation = "Packages installed. Checking references…";
                    FinderScanner.ScheduleRecheck();
                }
            }
            catch (Exception error)
            {
                plan = null;
                operation = error.Message;
            }
            finally
            {
                working = false;
                Draw();
            }
        }

        private static void AddGroup(VisualElement parent, string label, Finding[] findings, bool expanded)
        {
            if (findings.Length == 0)
                return;
            var group = new Foldout { text = label + " (" + findings.Length + ")", value = expanded };
            if (expanded)
                AddFiles(group, findings);
            else
                PopulateOnOpen(group, () => AddFiles(group, findings));
            parent.Add(group);
        }

        private static void AddFiles(VisualElement parent, Finding[] findings)
        {
            var files = new VisualElement();
            parent.Add(files);
            var visible = Math.Min(InitialFileCount, findings.Length);
            for (var index = 0; index < visible; index++)
                AddFile(files, findings[index]);
            if (visible == findings.Length)
                return;

            var more = new Button { text = "Show more files (" + (findings.Length - visible) + ")" };
            more.style.alignSelf = Align.FlexStart;
            more.clicked += () =>
            {
                var end = Math.Min(visible + AdditionalFileCount, findings.Length);
                while (visible < end)
                    AddFile(files, findings[visible++]);
                if (visible == findings.Length)
                    more.RemoveFromHierarchy();
                else
                    more.text = "Show more files (" + (findings.Length - visible) + ")";
            };
            parent.Add(more);
        }

        private static void PopulateOnOpen(Foldout group, Action populate)
        {
            void OnOpen(ChangeEvent<bool> change)
            {
                if (!change.newValue)
                    return;
                group.UnregisterValueChangedCallback(OnOpen);
                populate();
            }
            group.RegisterValueChangedCallback(OnOpen);
        }

        private static void AddFile(VisualElement parent, Finding finding)
        {
            var entry = new VisualElement();
            entry.style.marginLeft = 14;
            var file = new Button(() =>
            {
                var path = finding.reference.path;
                if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    path = path.Substring(0, path.Length - 5);
                var asset = AssetDatabase.LoadMainAssetAtPath(path);
                if (asset != null)
                {
                    Selection.activeObject = asset;
                    EditorGUIUtility.PingObject(asset);
                }
            }) { text = System.IO.Path.GetFileName(finding.reference.path), tooltip = finding.reference.path };
            file.style.alignSelf = Align.FlexStart;
            entry.Add(file);
            if (!string.IsNullOrEmpty(finding.reason))
                entry.Add(Text(finding.reason));
            if (!string.IsNullOrEmpty(finding.owner))
                entry.Add(Text(finding.owner));
            var detail = new Foldout { text = "Reference details", value = false };
            PopulateOnOpen(detail, () =>
            {
                detail.Add(Text(finding.reference.path + (finding.reference.line > 0 ? " · line " + finding.reference.line : "")));
                detail.Add(Text(finding.reference.kind == "assemblyName" ? finding.reference.key :
                    "GUID " + finding.reference.key + (finding.reference.fileId == 0 ? "" : " · File ID " + finding.reference.fileId)));
                var candidates = finding.candidates ?? Array.Empty<CatalogMatch>();
                foreach (var match in candidates)
                    detail.Add(Text(match.package.Label + " " + match.package.version + " · " + match.path));
                foreach (var source in candidates.SelectMany(match => match.package.sources ?? Array.Empty<string>()).Distinct())
                    if (Uri.TryCreate(source, UriKind.Absolute, out var url) && url.Scheme == "https")
                        detail.Add(new Button(() => Application.OpenURL(url.AbsoluteUri)) { text = "View package source" });
            });
            entry.Add(detail);
            parent.Add(entry);
        }

        private static VisualElement Row()
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.marginBottom = 5;
            return row;
        }

        private static Label Text(string text)
        {
            var label = new Label(text);
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.marginBottom = 4;
            return label;
        }
    }
}
