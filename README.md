# Hackebein's Dependency Finder

Dependency Finder checks for missing references after Unity imports your assets. It looks up unresolved GUIDs and assembly names in the public VPMM catalog.

![Dependency Finder showing VRCFury selected and the Worlds SDK blocked](Editor/Documentation~/dependency-finder.png)

This preview supports installation on Windows x64 in Unity 2022 and Unity 6.

- Add the [VPM listing](https://raw.githubusercontent.com/Hackebein/hackebein.dependency-finder/main/index.json) to VCC or ALCOM.
- To install manually, extract the ZIP from [Releases](https://github.com/Hackebein/hackebein.dependency-finder/releases) and select its `package.json` through **Add package from disk**.

When a missing package is found, choose **Open** to see which imported files need it. **Ignore** closes the prompt. You can reopen the review from **Hackebein › Dependency Finder**.

Choose **Install** to add the selected packages to the open Unity project with vrc-get. If a publisher is missing from your package sources, add it in your package manager and try again. Avatars and Worlds dependencies require the corresponding SDK project.
