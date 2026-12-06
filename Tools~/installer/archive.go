package main

import (
	"archive/zip"
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"net/http"
	"net/url"
	"os"
	"path"
	"path/filepath"
	"slices"
	"strings"
	"time"
)

type packageManifest struct {
	Name          string            `json:"name"`
	Version       string            `json:"version"`
	LegacyFiles   map[string]string `json:"legacyFiles"`
	LegacyFolders map[string]string `json:"legacyFolders"`
	LegacyPackage []string          `json:"legacyPackages"`
}

func readPackage(data []byte) (packageManifest, error) {
	var manifest packageManifest
	err := json.Unmarshal(data, &manifest)
	return manifest, err
}

func checkLegacy(root string, installed []string, manifest packageManifest) error {
	for _, name := range manifest.LegacyPackage {
		if slices.Contains(installed, name) {
			return fmt.Errorf("%s would replace an existing package", manifest.Name)
		}
	}
	guids := map[string]bool{}
	for _, locations := range []map[string]string{manifest.LegacyFiles, manifest.LegacyFolders} {
		for name, guid := range locations {
			name = filepath.FromSlash(strings.ReplaceAll(name, "\\", "/"))
			if !filepath.IsLocal(name) {
				return fmt.Errorf("%s declares an unsupported legacy path", manifest.Name)
			}
			if _, err := os.Lstat(filepath.Join(root, name)); !errors.Is(err, os.ErrNotExist) {
				return fmt.Errorf("%s would replace a legacy file or folder", manifest.Name)
			}
			if len(guid) == 32 {
				guids[strings.ToLower(guid)] = true
			}
		}
	}
	if len(guids) == 0 {
		return nil
	}
	return filepath.WalkDir(filepath.Join(root, "Assets"), func(file string, entry fs.DirEntry, err error) error {
		if err != nil {
			if errors.Is(err, os.ErrNotExist) {
				return nil
			}
			return err
		}
		if entry.IsDir() || !entry.Type().IsRegular() || !strings.EqualFold(filepath.Ext(file), ".meta") {
			return nil
		}
		data, err := os.ReadFile(file)
		if err != nil {
			return err
		}
		for _, line := range strings.Split(string(data), "\n") {
			if value, ok := strings.CutPrefix(line, "guid:"); ok && guids[strings.ToLower(strings.TrimSpace(value))] {
				return fmt.Errorf("%s would replace an existing legacy asset GUID", manifest.Name)
			}
		}
		return nil
	})
}

func checkSDK(root string, state snapshot) error {
	installed := map[string]bool{}
	for _, file := range []string{vpmManifest, "Packages/manifest.json"} {
		manifest, err := jsonObject(state.Files[file])
		if err != nil {
			return err
		}
		for _, field := range []string{"locked", "dependencies"} {
			entries, _ := manifest[field].(map[string]any)
			for name := range entries {
				installed[name] = true
			}
		}
	}
	for _, name := range state.Names {
		installed[name] = true
	}
	avatars, worlds := installed["com.vrchat.avatars"], installed["com.vrchat.worlds"]
	if avatars && worlds {
		return fmt.Errorf("installation unsupported: the plan would combine the Avatars and Worlds SDKs")
	}
	if avatars || worlds {
		if entry, err := os.Stat(filepath.Join(root, "Assets", "VRCSDK")); err == nil && entry.IsDir() {
			return fmt.Errorf("installation unsupported: migrate the legacy VRChat SDK before applying SDK packages")
		}
	}
	return nil
}

func verifyArchive(ctx context.Context, selected selection, staged string) error {
	const maxArchiveBytes = 512 << 20
	uri, err := url.Parse(selected.URL)
	if err != nil || uri.Scheme != "https" || uri.Host == "" || uri.User != nil {
		return fmt.Errorf("a verified HTTPS archive source is required")
	}
	client := &http.Client{Timeout: 75 * time.Second, CheckRedirect: func(req *http.Request, prior []*http.Request) error {
		if req.URL.Scheme != "https" || req.URL.User != nil || len(prior) > 5 {
			return fmt.Errorf("unsupported archive redirect")
		}
		return nil
	}}
	request, err := http.NewRequestWithContext(ctx, http.MethodGet, uri.String(), nil)
	if err != nil {
		return err
	}
	response, err := client.Do(request)
	if err != nil {
		return fmt.Errorf("download the selected archive: %w", err)
	}
	defer response.Body.Close()
	if response.StatusCode != http.StatusOK || response.ContentLength > maxArchiveBytes {
		return fmt.Errorf("archive download unavailable (HTTP %d)", response.StatusCode)
	}
	// Use a sibling of the staging project and delete the download immediately.
	file, err := os.CreateTemp(filepath.Dir(filepath.Dir(staged)), ".archive-*.zip")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	hash := sha256.New()
	n, err := io.Copy(io.MultiWriter(file, hash), io.LimitReader(response.Body, maxArchiveBytes+1))
	if err := errors.Join(err, file.Close()); err != nil {
		return err
	}
	if n > maxArchiveBytes || !strings.EqualFold(fmt.Sprintf("%x", hash.Sum(nil)), selected.SHA256) {
		return fmt.Errorf("the downloadable archive does not match the catalog digest")
	}
	return verifyArchiveFiles(file.Name(), staged)
}

func verifyArchiveFiles(archivePath, staged string) error {
	archive, err := zip.OpenReader(archivePath)
	if err != nil {
		return err
	}
	defer archive.Close()
	expected, err := treeFiles(staged)
	if err != nil {
		return err
	}
	var expanded uint64
	for _, entry := range archive.File {
		if entry.FileInfo().IsDir() {
			continue
		}
		name := entry.Name
		if !filepath.IsLocal(filepath.FromSlash(name)) || path.Clean(name) != name || strings.Contains(name, "\\") || !entry.Mode().IsRegular() {
			return fmt.Errorf("unsupported package archive entry")
		}
		digest, exists := expected[name]
		if !exists {
			return fmt.Errorf("the staged archive has different files")
		}
		if entry.UncompressedSize64 > (2<<30)-expanded {
			return fmt.Errorf("the expanded archive exceeds the verification limit")
		}
		expanded += entry.UncompressedSize64
		stream, err := entry.Open()
		if err != nil {
			return err
		}
		hash := sha256.New()
		_, copyErr := io.Copy(hash, stream)
		if err := errors.Join(copyErr, stream.Close()); err != nil {
			return err
		}
		if fmt.Sprintf("%x", hash.Sum(nil)) != digest {
			return fmt.Errorf("the staged archive has different content")
		}
		delete(expected, name)
	}
	if len(expected) != 0 {
		return fmt.Errorf("the staged archive contains additional files")
	}
	return nil
}
