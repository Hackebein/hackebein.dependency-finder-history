# Hackebein's Dependency Finder

Dependency Finder checks for missing GUID and assembly references after Unity imports your assets.

This preview supports installation on Windows x64 in Unity 2022 and Unity 6.

- Add the [VPM listing](https://raw.githubusercontent.com/Hackebein/hackebein.dependency-finder/main/index.json) to VCC or ALCOM.
- To install manually, extract the ZIP from [Releases](https://github.com/Hackebein/hackebein.dependency-finder/releases) and select its `package.json` through **Add package from disk**.

When a missing package is found, choose **Open** to see which imported files need it. **Ignore** closes the prompt. You can reopen the review from **Hackebein › Dependency Finder**.

Choose **Review install** to see what vrc-get will add, then **Install** to apply the changes. If a publisher is missing from your package sources, add it in your package manager and try again. Avatars and Worlds dependencies require the corresponding SDK project.

Turn off **Public catalog lookup** to keep future checks local. The lookup sends missing GUIDs and assembly names to VPMM.
