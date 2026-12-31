# Sieve

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="Sieve/Assets/sieve-logo-light.svg">
  <img src="Sieve/Assets/sieve-logo-dark.svg" alt="Sieve" width="280">
</picture>

Sieve is a Rhino 8 utility plugin for launching Grasshopper with a controlled set of loadable plugins.

## Download and install

Sieve targets Rhino **8.20 or newer** with the .NET runtime on Windows and macOS. On Windows, select .NET Core with `SetDotNetRuntime` if Rhino is using .NET Framework. [Rhino runtime guide](https://developer.rhino3d.com/guides/rhinocommon/moving-to-dotnet-core/)

1. Download the Rhino 8 `.yak` installer from [Sieve releases](https://github.com/ToolWorksLAB/Sieve/releases).
2. Drag the `.yak` file onto a running Rhino 8 window. You can also run `_-PackageManager _Install "<full path to the .yak file>"` in Rhino. [McNeel’s installation instructions](https://discourse.mcneel.com/t/rhino-for-mac-drag-drop-install-for-yak-files/164505/5)
3. Restart Rhino and run `Sieve` before opening Grasshopper.

To build the plug-in, run `dotnet build Sieve/Sieve.csproj --configuration Release` with the .NET 8 SDK. To build the installer, copy `Sieve/bin/Release/net8.0/Sieve.rhp` and `Sieve/manifest.yml` to an empty staging directory and run `yak build --platform any --rhino 8.20` there with Yak 0.20 or later.

## Current workflow

1. Run the Rhino command `Sieve`.
2. The minimal native Eto home screen opens immediately.
3. Use `Basics` to launch Grasshopper with known external plugins blocked.
4. Use `All Plugins` to enable managed plugin groups and launch Grasshopper. Sieve keeps plugins with a known startup blocker disabled and reports the reason.
5. Use `+` to start a new preset.
6. Use `Manual` for the compact plugin table and scan controls.
7. Press `Scan` only when you want to refresh plugin discovery.
8. Save the selection as a named preset if it is a repeatable workflow. Presets can include an icon, a short description, and can be exported as a `.txt` summary.

Sieve blocks unselected candidates by renaming the loadable file with a `.sieve-disabled` suffix before Grasshopper starts. On Rhino shutdown, Sieve tries to restore plugins that can be enabled automatically. If Rhino crashes or is force-closed, reopen Rhino, run `Sieve`, and press `Restore`. Files with a known startup blocker stay disabled until the underlying issue is resolved.

## Export and import presets

Open the **⋮** menu on a preset and choose **Export package** to save an importable `.sievepack`. It includes that preset’s name, icon, description, selected plug-ins, and available companion files. Use **Export as .txt** for a readable list.

Use **Import package** in Sieve’s Settings to install a package and add its preset. Settings also has an export for the full library, including pins. Share third-party files only when their licenses permit redistribution.

## Important constraint

Grasshopper cannot unload assemblies that are already initialized in the current Rhino process. Sieve should be used before opening Grasshopper in a fresh Rhino session. Once Grasshopper has loaded a plugin, disabling that plugin affects the next Grasshopper startup, not the already-running session.

### LeafVein startup error

One legacy LeafVein build can stop Grasshopper startup with an `Expected string, got NoneType` breakpoint in `satuma_import` when its `leafvein.dll` companion is missing. Sieve recognizes the affected build and keeps it disabled during launch and package import when the DLL is absent. To use LeafVein, install the complete vendor package with `leafvein.dll` in Grasshopper's Libraries folder, then restart Rhino and enable LeafVein in Sieve.

## Scanned plugin types

Sieve currently detects:

- `.gha`
- `.ghpy`
- `.ghuser`

Sieve intentionally does not manage `.rhp`, `.dll`, or Rhino install-folder component files by default. `.rhp` files are Rhino-side plugins and many native `.gha` files live inside protected Rhino install folders, so renaming them can cause access-denied errors and can affect Rhino/Grasshopper itself. `.dll` files are usually dependencies, not direct Grasshopper load targets.

## Plugin icons

Sieve shows each plugin's own icon, read from its files without running the plugin. It looks for the icon the plugin gives Grasshopper, then its ribbon tab icon, then the image in its Yak package, then one of its component icons. User objects use the icon of one of their components. Plugins with no readable icon show their initials.

## Duplicate handling

Sieve groups files by plugin identity so users see one compact table row per plugin instead of many repeated file rows. If several copies of the same plugin are found, Sieve selects one preferred active copy and marks the other copies as blocked. The preferred copy is chosen by:

1. Higher version number when available.
2. Shorter/stabler path as a final tie-breaker.

Each duplicate card exposes its variants so the user can pick a different active version.

## User objects

`.ghuser` files are grouped by Grasshopper toolbar category instead of being listed one component at a time. When Sieve can read the serialized user object metadata, it uses `Category` as the plugin row name and shows subcategories/components in the details. If the metadata is not readable, Sieve falls back to the package or folder name.

## Grasshopper document analysis

Use `Open GH file` on the home screen to analyze a `.gh` or `.ghx` file. You can choose a file or drag and drop it onto the document page. Sieve scans the document archive for component/plugin signatures, including serialized data inside cluster chunks when GH_IO can normalize the archive. It then matches required plugins against the installed scan:

- Exact version is preferred.
- If the exact version is not installed, Sieve selects the closest installed version.
- Dependency assembly names such as `Something.Gh.CommonSdk` are mapped back to the closest loadable `.gha` in the same plugin family.
- Missing requirements are listed before launch.
- `Load set` applies the matched plugin set.
- `Load + launch` applies the matched plugin set and opens Grasshopper.

Use **Choose file** if the definition uses paths relative to its own folder. Grasshopper opens the original file when you use the picker. Dragging a file into Sieve stages a temporary copy.

## UI note

Sieve uses an Eto `WebView` for the HTML interface. Its look lives in `Sieve/Assets/sieve.css` and follows the Tool Works Lab site; the logo files are drawn by `Sieve/Design/make-logo.mjs`. The UI is served from a tiny local loopback server inside the plugin, so buttons are normal browser links instead of custom WebView callback events. This keeps the modern HTML UI while avoiding the unreliable custom-scheme navigation bridge.

## UX ideas worth adding next

- A startup profile prompt: show a compact preset launcher automatically when Rhino opens.
- Conflict groups: detect plugins that share dependency DLLs and warn before partial disabling.
- Health checks: record Grasshopper startup time and last load errors per preset.
- Dry-run mode: show exactly which files will be renamed before applying.
- Author/vendor extraction from assembly metadata and Yak package metadata.
