# Hackebein's Dependency Finder

Dependency Finder checks imported Unity assets for missing GUID and assembly references. Use **Hackebein › Dependency Finder** in the Unity Editor to review findings and preview approved installs through vrc-get.

This preview supports installation on Windows x64 in Unity 2022 and Unity 6.

- Add the [VPM listing](https://raw.githubusercontent.com/Hackebein/hackebein.dependency-finder/main/index.json) to VCC or ALCOM.
- To install manually, extract the ZIP from [Releases](https://github.com/Hackebein/hackebein.dependency-finder/releases) and select its package.json through **Add package from disk**.

## Package source

The [package directory](dependency-finder/) contains the source for the `0.1.0-beta.1` release and its Unity `.meta` files.

- [Reference scanner](dependency-finder/Editor/FinderScanner.cs) queues changed assets, checks the local project, and builds the findings. [Reference reader](dependency-finder/Editor/ReferenceReader.cs) parses Unity assets and unopened `.unitypackage` files.
- [Review window](dependency-finder/Editor/FinderWindow.cs) shows affected files, matching packages, and the proposed install. [Catalog client](dependency-finder/Editor/CatalogClient.cs) looks up missing references in VPMM.
- [Windows installer](dependency-finder/Tools~/installer/main.go) stages the vrc-get plan, checks it, and applies the approved changes. [Standalone inspector](dependency-finder/Tools~/inspector/Program.cs) reads project and archive references outside Unity.

The [Windows preview workflow](.github/workflows/check-dependency-finder.yml) runs installer checks and builds the VPM ZIP and inspector. The downloadable release ZIP includes the Windows installer and the pinned vrc-get executable.
