# Hackebein's Dependency Finder

Open **Hackebein › Dependency Finder** in the Unity Editor. Scan the current project or select **Inspect Unity Package…** to review an unopened `.unitypackage`. New imports can show a short prompt when a missing reference has an exact catalog match. **Ignore** dismisses the prompt and the review stays available from the menu.

The public VPMM lookup sends unresolved Unity GUIDs and assembly names. Turn off **Public catalog lookup** to inspect local references only.

On Windows x64, **Review install** prepares a vrc-get plan using the package sources available to your project. The review lists all proposed additions before **Install** applies them. Add a missing publisher source through your package manager and prepare the plan again. Avatars and Worlds dependencies require the corresponding SDK project.

If Unity cannot load Editor tools because compilation failed, close the project and run the standalone inspection utility. It reports file references and on-disk GUID owners. Unity checks imported sub-assets and compiled assemblies when the Editor can load.

```text
dependency-finder-inspect PROJECT [FILE.unitypackage]
```

The preview workflow builds the Windows VPM ZIP and standalone inspector from the same commit. For a manual Unity install, extract the ZIP, then use **Window › Package Manager › Add package from disk** and select its `package.json`.

To prepare a VPM listing after verifying the ZIP and inspector, supply the public HTTPS destinations for the listing and archive to `Tools~/build_package.py`. The command emits `index.json` with the exact ID, version, publisher, and archive digest. Pass `--previous-listing PATH` when moving an existing listing to a new version so former versions remain installable.

```text
python -B Tools~/build_package.py . Dist~ --listing-url LISTING_HTTPS_URL --archive-url ZIP_HTTPS_URL
```
