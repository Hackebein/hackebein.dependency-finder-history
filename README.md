# Hackebein's Dependency Finder

Dependency Finder checks imported Unity assets for missing GUID and assembly references. Use **Hackebein › Dependency Finder** in the Unity Editor to review findings and preview approved installs through vrc-get.

This preview supports installation on Windows x64 in Unity 2022 and Unity 6.

- Add the [VPM listing](https://raw.githubusercontent.com/Hackebein/hackebein.dependency-finder/main/index.json) to VCC or ALCOM.
- To install manually, extract the ZIP from [Releases](https://github.com/Hackebein/hackebein.dependency-finder/releases) and select its package.json through **Add package from disk**.

## Package source

The package directory contains the source and Unity `.meta` files for the `0.1.0-beta.1` release. [Package source](dependency-finder/)

- The scanner checks changed assets against the local project. The reader parses Unity assets and unopened `.unitypackage` files. [Reference scanner](dependency-finder/Editor/FinderScanner.cs) · [Reference reader](dependency-finder/Editor/ReferenceReader.cs)
- The review window shows affected files, matching packages, and the proposed install. The catalog client looks up missing references in VPMM. [Review window](dependency-finder/Editor/FinderWindow.cs) · [Catalog client](dependency-finder/Editor/CatalogClient.cs)
- The installer stages and applies the approved vrc-get plan. The standalone inspector reads references outside Unity. [Windows installer](dependency-finder/Tools~/installer/main.go) · [Standalone inspector](dependency-finder/Tools~/inspector/Program.cs)

The Windows preview workflow runs installer checks and builds the VPM ZIP and inspector. The downloadable release ZIP includes the Windows installer and the pinned vrc-get executable. [Preview workflow](.github/workflows/check-dependency-finder.yml)
