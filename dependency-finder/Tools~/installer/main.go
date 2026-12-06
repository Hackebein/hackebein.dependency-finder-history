// The install helper stages vrc-get changes outside the active Unity asset
// tree. It commits only verified package additions and a VPM manifest update.
package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"os"
	"os/exec"
	"path/filepath"
	"reflect"
	"regexp"
	"runtime"
	"slices"
	"strings"
	"time"
)

const vrcGetVersion = "1.9.3"
const vpmManifest = "Packages/vpm-manifest.json"

var (
	packageID  = regexp.MustCompile(`^[a-z0-9][a-z0-9.-]{1,253}$`)
	versionID  = regexp.MustCompile(`^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.+-]+)?$`)
	planID     = regexp.MustCompile(`^plan-[0-9]+$`)
	trackFiles = []string{"ProjectSettings/ProjectVersion.txt", "Packages/manifest.json", "Packages/packages-lock.json", vpmManifest}
)

type selection struct {
	Name    string `json:"name"`
	Version string `json:"version"`
	SHA256  string `json:"sha256,omitempty"`
	URL     string `json:"url,omitempty"`
}

type request struct {
	ID       string      `json:"id"`
	Packages []selection `json:"packages"`
}

type response struct {
	ID        string      `json:"id,omitempty"`
	Additions []selection `json:"additions,omitempty"`
	Error     string      `json:"error,omitempty"`
}

type receipt struct {
	ID             string            `json:"id"`
	Baseline       string            `json:"baseline"`
	BeforeManifest []byte            `json:"beforeManifest"`
	AfterManifest  []byte            `json:"afterManifest"`
	Additions      []selection       `json:"additions"`
	Trees          map[string]string `json:"trees"`
}

type snapshot struct {
	Files map[string][]byte
	Names []string
}

func main() {
	result, err := run(os.Args[1:], os.Stdin)
	if err != nil {
		_ = json.NewEncoder(os.Stdout).Encode(response{Error: err.Error()})
		os.Exit(1)
	}
	_ = json.NewEncoder(os.Stdout).Encode(result)
}

func run(args []string, input io.Reader) (response, error) {
	if len(args) != 3 || (args[0] != "plan" && args[0] != "apply") {
		return response{}, fmt.Errorf("usage: dependency-finder-install plan|apply PROJECT VRC-GET")
	}
	root, err := filepath.Abs(args[1])
	if err != nil {
		return response{}, err
	}
	root, err = filepath.EvalSymlinks(root)
	if err != nil {
		return response{}, err
	}
	if _, err := os.Stat(filepath.Join(root, "ProjectSettings", "ProjectVersion.txt")); err != nil {
		return response{}, fmt.Errorf("this folder is not a Unity project: %w", err)
	}
	work, err := projectWorkDirectory(root)
	if err != nil {
		return response{}, err
	}
	lock, err := acquireLock(filepath.Join(work, "transaction.lock"))
	if err != nil {
		return response{}, fmt.Errorf("another Dependency Finder operation holds the project lock: %w", err)
	}
	defer lock.Close()
	if err := recoverTransaction(root, work); err != nil {
		return response{}, err
	}
	var req request
	reader := json.NewDecoder(io.LimitReader(input, 128<<10))
	if err := reader.Decode(&req); err != nil {
		return response{}, fmt.Errorf("invalid install request: %w", err)
	}
	if args[0] == "apply" {
		if !planID.MatchString(req.ID) {
			return response{}, fmt.Errorf("invalid install preview")
		}
		plan, err := readReceipt(filepath.Join(work, req.ID, "plan.json"))
		if err != nil {
			return response{}, fmt.Errorf("open install preview: %w", err)
		}
		if plan.ID != req.ID {
			return response{}, fmt.Errorf("install preview ID changed")
		}
		return applyPlan(root, work, plan)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Minute)
	defer cancel()
	return createPlan(ctx, root, work, args[2], req.Packages)
}

func projectWorkDirectory(root string) (string, error) {
	here := root
	for _, name := range []string{"Library", "Hackebein", "DependencyFinder", "Install"} {
		here = filepath.Join(here, name)
		if err := os.Mkdir(here, 0700); err != nil && !errors.Is(err, os.ErrExist) {
			return "", err
		}
		resolved, err := filepath.EvalSymlinks(here)
		if err != nil || !samePath(resolved, here) {
			return "", fmt.Errorf("the install directory must be inside the Unity project")
		}
	}
	return here, nil
}

func samePath(a, b string) bool {
	if runtime.GOOS == "windows" {
		return strings.EqualFold(filepath.Clean(a), filepath.Clean(b))
	}
	return filepath.Clean(a) == filepath.Clean(b)
}

func takeSnapshot(root string, except map[string]bool) (snapshot, error) {
	packages := filepath.Join(root, "Packages")
	resolved, err := filepath.EvalSymlinks(packages)
	if err != nil || !samePath(packages, resolved) {
		return snapshot{}, fmt.Errorf("Packages must be an ordinary project directory")
	}
	entries, err := os.ReadDir(packages)
	if err != nil {
		return snapshot{}, err
	}
	state := snapshot{Files: make(map[string][]byte)}
	files := append([]string(nil), trackFiles...)
	for _, entry := range entries {
		if !entry.IsDir() || except[entry.Name()] {
			continue
		}
		state.Names = append(state.Names, entry.Name())
		files = append(files, "Packages/"+entry.Name()+"/package.json")
	}
	for _, file := range files {
		target := filepath.Join(root, file)
		info, err := os.Lstat(target)
		if errors.Is(err, os.ErrNotExist) {
			continue
		}
		if err != nil {
			return snapshot{}, err
		}
		resolved, err := filepath.EvalSymlinks(target)
		if err != nil || !samePath(resolved, target) || !info.Mode().IsRegular() || info.Size() > 8<<20 {
			return snapshot{}, fmt.Errorf("unsupported project manifest %s", file)
		}
		data, err := os.ReadFile(target)
		if err != nil {
			return snapshot{}, err
		}
		state.Files[file] = data
	}
	return state, nil
}

func (s snapshot) fingerprint() string {
	data, _ := json.Marshal(s)
	return fmt.Sprintf("%x", sha256.Sum256(data))
}

func createPlan(ctx context.Context, root, work, engine string, requested []selection) (response, error) {
	if len(requested) == 0 || len(requested) > 16 {
		return response{}, fmt.Errorf("select between one and sixteen packages")
	}
	seen := map[string]bool{}
	for _, item := range requested {
		_, err := hex.DecodeString(item.SHA256)
		if !packageID.MatchString(item.Name) || !versionID.MatchString(item.Version) ||
			len(item.SHA256) != 64 || err != nil || seen[item.Name] {
			return response{}, fmt.Errorf("invalid selected package identity")
		}
		seen[item.Name] = true
	}
	version, err := exec.CommandContext(ctx, engine, "--version").Output()
	if err != nil || strings.TrimSpace(string(version)) != "vrc-get "+vrcGetVersion {
		return response{}, fmt.Errorf("vrc-get %s is required", vrcGetVersion)
	}
	before, err := takeSnapshot(root, nil)
	if err != nil {
		return response{}, err
	}
	dir, err := os.MkdirTemp(work, "plan-")
	if err != nil {
		return response{}, err
	}
	keep := false
	defer func() {
		if !keep {
			_ = os.RemoveAll(dir)
		}
	}()
	stage := filepath.Join(dir, "Project")
	for _, name := range append([]string{"Assets", "Packages"}, before.Names...) {
		target := filepath.Join(stage, "Packages", name)
		if name == "Assets" || name == "Packages" {
			target = filepath.Join(stage, name)
		}
		if err := os.MkdirAll(target, 0700); err != nil {
			return response{}, err
		}
	}
	for name, data := range before.Files {
		target := filepath.Join(stage, name)
		if err := os.MkdirAll(filepath.Dir(target), 0700); err != nil {
			return response{}, err
		}
		if err := os.WriteFile(target, data, 0600); err != nil {
			return response{}, err
		}
	}
	var resolutionConflict error
	for _, item := range requested {
		command := exec.CommandContext(ctx, engine, "install", item.Name, item.Version, "--project", stage, "--yes")
		command.Dir = stage
		output, err := command.CombinedOutput()
		if err != nil {
			return response{}, fmt.Errorf("vrc-get could not resolve %s %s from configured sources: %s", item.Name, item.Version, shortOutput(output))
		}
		if err := checkResolutionOutput(output); err != nil {
			resolutionConflict = err
		}
	}
	after, err := takeSnapshot(stage, nil)
	if err != nil {
		return response{}, err
	}
	plan, err := additivePlan(root, stage, filepath.Base(dir), before, after)
	if err != nil {
		return response{}, err
	}
	if resolutionConflict != nil {
		return response{}, resolutionConflict
	}
	for _, item := range requested {
		if !slices.ContainsFunc(plan.Additions, func(added selection) bool { return added.Name == item.Name && added.Version == item.Version }) {
			return response{}, fmt.Errorf("the resolved plan did not add %s at the selected version", item.Name)
		}
		if err := verifyArchive(ctx, item, filepath.Join(stage, "Packages", item.Name)); err != nil {
			return response{}, fmt.Errorf("verify %s: %w", item.Name, err)
		}
	}
	if err := writeJSON(filepath.Join(dir, "plan.json"), plan); err != nil {
		return response{}, err
	}
	keep = true
	return response{ID: plan.ID, Additions: plan.Additions}, nil
}

func checkResolutionOutput(output []byte) error {
	// vrc-get 1.9.3 prints these conflict headings even when --yes makes it exit successfully.
	for _, heading := range []string{
		"**Those changes conflicts with the following packages**",
		"**Those packages are incompatible with your unity version**",
		"**Those directories are will be removed**",
	} {
		if strings.Contains(string(output), heading) {
			return fmt.Errorf("vrc-get reported a conflict for this project: %s", shortOutput(output))
		}
	}
	return nil
}

func shortOutput(data []byte) string {
	text := strings.TrimSpace(string(data))
	if len(text) > 800 {
		return text[len(text)-800:]
	}
	return text
}

func jsonObject(data []byte) (map[string]any, error) {
	object := map[string]any{}
	if len(data) != 0 {
		if err := json.Unmarshal(data, &object); err != nil || object == nil {
			return nil, fmt.Errorf("invalid project manifest")
		}
	}
	return object, nil
}

func additivePlan(root, stage, id string, before, after snapshot) (receipt, error) {
	oldManifest, err := jsonObject(before.Files[vpmManifest])
	if err != nil {
		return receipt{}, err
	}
	newManifest, err := jsonObject(after.Files[vpmManifest])
	if err != nil {
		return receipt{}, err
	}
	for field, value := range oldManifest {
		if field != "locked" && field != "dependencies" && !reflect.DeepEqual(value, newManifest[field]) {
			return receipt{}, fmt.Errorf("vrc-get would change the existing VPM manifest field %s", field)
		}
	}
	for _, field := range []string{"locked", "dependencies"} {
		older, _ := oldManifest[field].(map[string]any)
		newer, _ := newManifest[field].(map[string]any)
		for name, value := range older {
			if !reflect.DeepEqual(value, newer[name]) {
				return receipt{}, fmt.Errorf("vrc-get would change the existing %s entry for %s", field, name)
			}
		}
	}
	for name, data := range before.Files {
		if name != vpmManifest && !reflect.DeepEqual(data, after.Files[name]) {
			return receipt{}, fmt.Errorf("vrc-get would change %s", name)
		}
	}
	for _, name := range trackFiles {
		if name != vpmManifest && !reflect.DeepEqual(before.Files[name], after.Files[name]) {
			return receipt{}, fmt.Errorf("vrc-get would change %s", name)
		}
	}
	for _, name := range before.Names {
		if !slices.Contains(after.Names, name) {
			return receipt{}, fmt.Errorf("vrc-get would remove %s", name)
		}
	}
	plan := receipt{ID: id, Baseline: before.fingerprint(), BeforeManifest: before.Files[vpmManifest],
		AfterManifest: after.Files[vpmManifest], Trees: map[string]string{}}
	locked, _ := newManifest["locked"].(map[string]any)
	for _, name := range after.Names {
		if slices.Contains(before.Names, name) {
			continue
		}
		manifest, err := readPackage(after.Files["Packages/"+name+"/package.json"])
		if err != nil || !packageID.MatchString(name) || manifest.Name != name || !versionID.MatchString(manifest.Version) {
			return receipt{}, fmt.Errorf("unexpected staged package %s", name)
		}
		entry, _ := locked[name].(map[string]any)
		if entry["version"] != manifest.Version {
			return receipt{}, fmt.Errorf("the staged package %s has no matching VPM lock", name)
		}
		if err := checkLegacy(root, before.Names, manifest); err != nil {
			return receipt{}, err
		}
		digest, err := treeDigest(filepath.Join(stage, "Packages", name))
		if err != nil {
			return receipt{}, err
		}
		plan.Additions = append(plan.Additions, selection{Name: name, Version: manifest.Version})
		plan.Trees[name] = digest
	}
	if len(plan.Additions) == 0 {
		return receipt{}, fmt.Errorf("the selected packages are already installed")
	}
	if err := checkSDK(root, after); err != nil {
		return receipt{}, err
	}
	return plan, nil
}

func writeJSON(path string, value any) error {
	data, err := json.Marshal(value)
	if err != nil {
		return err
	}
	return atomicWrite(path, data)
}

func atomicWrite(path string, data []byte) error {
	file, err := os.CreateTemp(filepath.Dir(path), ".dependency-finder-")
	if err != nil {
		return err
	}
	temp := file.Name()
	defer os.Remove(temp)
	_, writeErr := file.Write(data)
	syncErr := file.Sync()
	closeErr := file.Close()
	if err := errors.Join(writeErr, syncErr, closeErr); err != nil {
		return err
	}
	return os.Rename(temp, path)
}

func readReceipt(path string) (receipt, error) {
	var plan receipt
	data, err := os.ReadFile(path)
	if err == nil {
		err = json.Unmarshal(data, &plan)
	}
	if err == nil && (!planID.MatchString(plan.ID) || len(plan.Additions) == 0) {
		err = fmt.Errorf("invalid install receipt")
	}
	for _, addition := range plan.Additions {
		if !packageID.MatchString(addition.Name) || plan.Trees[addition.Name] == "" {
			return receipt{}, fmt.Errorf("invalid install receipt package")
		}
	}
	return plan, err
}

func applyPlan(root, work string, plan receipt) (response, error) {
	current, err := takeSnapshot(root, nil)
	if err != nil || current.fingerprint() != plan.Baseline {
		return response{}, fmt.Errorf("project packages changed after preview; prepare a new plan")
	}
	dir := filepath.Join(work, plan.ID)
	stage := filepath.Join(dir, "Project", "Packages")
	staged, err := takeSnapshot(filepath.Dir(stage), nil)
	if err != nil {
		return response{}, fmt.Errorf("read staged project: %w", err)
	}
	rechecked, err := additivePlan(root, filepath.Dir(stage), plan.ID, current, staged)
	if err != nil {
		return response{}, err
	}
	if !reflect.DeepEqual(plan, rechecked) {
		return response{}, fmt.Errorf("the staged change no longer matches the install preview")
	}
	added := map[string]bool{}
	for _, addition := range plan.Additions {
		added[addition.Name] = true
	}
	journal := filepath.Join(work, "applying.json")
	if err := writeJSON(journal, plan); err != nil {
		return response{}, err
	}
	for _, addition := range plan.Additions {
		name := addition.Name
		destination := filepath.Join(root, "Packages", name)
		if _, err := os.Lstat(destination); !errors.Is(err, os.ErrNotExist) {
			return response{}, errors.Join(fmt.Errorf("target package %s changed during install", name), recoverTransaction(root, work))
		}
		if err := os.Rename(filepath.Join(stage, name), destination); err != nil {
			return response{}, errors.Join(err, recoverTransaction(root, work))
		}
	}
	current, err = takeSnapshot(root, added)
	if err != nil || current.fingerprint() != plan.Baseline {
		return response{}, errors.Join(fmt.Errorf("project packages changed during install"), recoverTransaction(root, work))
	}
	if err := atomicWrite(filepath.Join(root, vpmManifest), plan.AfterManifest); err != nil {
		return response{}, errors.Join(err, recoverTransaction(root, work))
	}
	if err := recoverTransaction(root, work); err != nil {
		return response{}, err
	}
	return response{ID: plan.ID, Additions: plan.Additions}, nil
}

func recoverTransaction(root, work string) error {
	journal := filepath.Join(work, "applying.json")
	plan, err := readReceipt(journal)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	dir := filepath.Join(work, plan.ID)
	stage := filepath.Join(dir, "Project", "Packages")
	live, err := os.ReadFile(filepath.Join(root, vpmManifest))
	if err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	committed := reflect.DeepEqual(live, plan.AfterManifest)
	if !committed && !reflect.DeepEqual(live, plan.BeforeManifest) {
		return fmt.Errorf("the VPM manifest changed outside Dependency Finder; review the interrupted install before retrying")
	}
	for _, addition := range plan.Additions {
		name := addition.Name
		target := filepath.Join(root, "Packages", name)
		_, liveErr := os.Lstat(target)
		_, stagedErr := os.Lstat(filepath.Join(stage, name))
		if !committed && stagedErr == nil {
			continue
		}
		if liveErr != nil {
			return fmt.Errorf("package %s is missing after interrupted install", name)
		}
		digest, err := treeDigest(target)
		if err != nil || digest != plan.Trees[name] {
			return fmt.Errorf("package %s changed outside Dependency Finder; review the interrupted install", name)
		}
		if !committed {
			if err := os.Rename(target, filepath.Join(stage, name)); err != nil {
				return err
			}
		}
	}
	if err := os.Remove(journal); err != nil {
		return err
	}
	if committed {
		_ = os.RemoveAll(dir)
	}
	return nil
}

func treeDigest(root string) (string, error) {
	digests, err := treeFiles(root)
	if err != nil {
		return "", err
	}
	data, _ := json.Marshal(digests)
	return fmt.Sprintf("%x", sha256.Sum256(data)), nil
}

func treeFiles(root string) (map[string]string, error) {
	digests := map[string]string{}
	err := filepath.WalkDir(root, func(file string, entry fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		resolved, err := filepath.EvalSymlinks(file)
		if err != nil || !samePath(file, resolved) {
			return fmt.Errorf("unsupported package path %s", file)
		}
		if entry.IsDir() {
			return nil
		}
		if !entry.Type().IsRegular() {
			return fmt.Errorf("unsupported package file %s", file)
		}
		stream, err := os.Open(file)
		if err != nil {
			return err
		}
		hash := sha256.New()
		_, err = io.Copy(hash, stream)
		closeErr := stream.Close()
		if err := errors.Join(err, closeErr); err != nil {
			return err
		}
		rel, err := filepath.Rel(root, file)
		if err != nil {
			return err
		}
		digests[filepath.ToSlash(rel)] = fmt.Sprintf("%x", hash.Sum(nil))
		return nil
	})
	return digests, err
}
