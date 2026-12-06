package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func writeFixture(t *testing.T, root, name, body string) {
	t.Helper()
	file := filepath.Join(root, name)
	if err := os.MkdirAll(filepath.Dir(file), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(file, []byte(body), 0600); err != nil {
		t.Fatal(err)
	}
}

func previewFixture(t *testing.T, existingManifest bool) (string, string, receipt) {
	t.Helper()
	// Match run's canonical project path, including Windows short-name temp paths.
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	writeFixture(t, root, "ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 2022.3.22f1\n")
	writeFixture(t, root, "Packages/manifest.json", `{"dependencies":{}}`)
	work, err := projectWorkDirectory(root)
	if err != nil {
		t.Fatal(err)
	}
	stage := filepath.Join(work, "plan-123", "Project")
	writeFixture(t, stage, "ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 2022.3.22f1\n")
	writeFixture(t, stage, "Packages/manifest.json", `{"dependencies":{}}`)
	if existingManifest {
		writeFixture(t, root, vpmManifest, `{"dependencies":{},"locked":{}}`)
	}
	writeFixture(t, stage, vpmManifest, `{"dependencies":{"creator.tool":{"version":"1.0.0"}},"locked":{"creator.tool":{"version":"1.0.0"},"creator.library":{"version":"2.0.0"}}}`)
	writeFixture(t, stage, "Packages/creator.tool/package.json", `{"name":"creator.tool","version":"1.0.0"}`)
	writeFixture(t, stage, "Packages/creator.library/package.json", `{"name":"creator.library","version":"2.0.0"}`)
	before, err := takeSnapshot(root, nil)
	if err != nil {
		t.Fatal(err)
	}
	after, err := takeSnapshot(stage, nil)
	if err != nil {
		t.Fatal(err)
	}
	plan, err := additivePlan(root, stage, "plan-123", before, after)
	if err != nil {
		t.Fatal(err)
	}
	return root, work, plan
}

func TestApplyAdditivePlan(t *testing.T) {
	for _, fixture := range []struct {
		name             string
		existingManifest bool
	}{{name: "new manifest"}, {name: "existing manifest", existingManifest: true}} {
		t.Run(fixture.name, func(t *testing.T) {
			root, work, plan := previewFixture(t, fixture.existingManifest)
			result, err := applyPlan(root, work, plan)
			if err != nil || len(result.Additions) != 2 {
				t.Fatalf("additive install: %#v %v", result, err)
			}
			for _, added := range result.Additions {
				if _, err := os.Stat(filepath.Join(root, "Packages", added.Name, "package.json")); err != nil {
					t.Fatal(err)
				}
			}
			got, err := os.ReadFile(filepath.Join(root, vpmManifest))
			if err != nil || string(got) != string(plan.AfterManifest) {
				t.Fatalf("manifest after install: %s %v", got, err)
			}
		})
	}
}

func TestApplyRejectsStalePreview(t *testing.T) {
	root, work, plan := previewFixture(t, false)
	writeFixture(t, root, "Packages/creator.other/package.json", `{"name":"creator.other","version":"1.0.0"}`)
	if _, err := applyPlan(root, work, plan); err == nil || !strings.Contains(err.Error(), "changed after preview") {
		t.Fatalf("stale plan error: %v", err)
	}
	if _, err := os.Stat(filepath.Join(root, "Packages", plan.Additions[0].Name)); !os.IsNotExist(err) {
		t.Fatalf("stale plan wrote a package: %v", err)
	}
}

func TestRecoverRestoresOnlyStagedAddition(t *testing.T) {
	root, work, plan := previewFixture(t, false)
	name := plan.Additions[0].Name
	source := filepath.Join(work, plan.ID, "Project", "Packages", name)
	target := filepath.Join(root, "Packages", name)
	if err := os.Rename(source, target); err != nil {
		t.Fatal(err)
	}
	if err := writeJSON(filepath.Join(work, "applying.json"), plan); err != nil {
		t.Fatal(err)
	}
	if err := recoverTransaction(root, work); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(source); err != nil {
		t.Fatal("expected staged package to be restored:", err)
	}
	if _, err := os.Stat(target); !os.IsNotExist(err) {
		t.Fatalf("interrupted package is still active: %v", err)
	}
}

func TestSDKCombination(t *testing.T) {
	for _, names := range [][]string{
		{"com.vrchat.avatars", "com.vrchat.worlds"},
		{"com.vrchat.worlds", "com.vrchat.avatars"},
	} {
		if err := checkSDK(t.TempDir(), snapshot{Names: names}); err == nil {
			t.Fatalf("accepted combined SDKs: %v", names)
		}
	}
	if err := checkSDK(t.TempDir(), snapshot{Names: []string{"com.vrchat.avatars", "com.vrchat.base"}}); err != nil {
		t.Fatal(err)
	}
}

func TestResolutionConflicts(t *testing.T) {
	output := []byte("package prepared\n**Those packages are incompatible with your unity version**\n- creator.tool\n")
	if err := checkResolutionOutput(output); err == nil {
		t.Fatal("accepted an incompatible Unity package from vrc-get")
	}
	if err := checkResolutionOutput([]byte("package prepared\n")); err != nil {
		t.Fatal(err)
	}
}
