# Release checklist

How TurboHTTP versions are numbered, distributed and cut (#101, #6). Follow it for every tag.

## Distribution

TurboHTTP is an open-source UPM package (owner decision 2026-11-02, #6, #4). Users install it in two ways:

- **Git URL with a tag:** `https://github.com/fatal10110/turboHTTP.git#vX.Y.Z`. Unity clones the repository at
  that tag and imports the package root. It skips folders ending in `~` (`Development~`, `Tools~`, and
  `Samples~`/`Documentation~`, which the Package Manager exposes as samples and docs) and dot folders
  (`.claude`, `.github`, `.githooks`, `.config`).
- **OpenUPM:** `com.turbohttp.complete` on `https://package.openupm.com`, built by OpenUPM from the same tags
  (`npm pack`, filtered by `.npmignore`). The listing is described in [`openupm.md`](openupm.md).

What a user receives is `Runtime/`, `Editor/` (customer-facing build hooks and settings), `Plugins/`, `Tests/`,
`Samples~/`, `Documentation~/`, `package.json`, `README.md`, `CHANGELOG.md`, `LICENSE.md`,
`Third-Party Notices.md`, and the public contributor files `AGENTS.md`, `CLAUDE.md` and `CONTRIBUTING.md`.
Internal material (`Development~/`, `Tools~/`, `.claude/`, `.github/`) is never imported. Check the OpenUPM
contents with `npm pack --dry-run` from the repository root.

**Asset Store:** a **free** listing was chosen (owner decision 2026-12-13, #101). The upload and the
submission are the owner's, in the publisher portal. The store gets its own copy of each tag, built by
[`store_package.py`](../../Tools~/release/store_package.py) and attached to the GitHub Release; see
[Asset Store copy](#asset-store-copy). There is no `.unitypackage` in the repository or on the Release.
The old Asset Store tasks in [`phases/phase-17-release.md`](phases/phase-17-release.md) (17.3, 17.6) are
superseded by this document.

## Versioning

[Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html), with
[Keep a Changelog](https://keepachangelog.com/en/1.0.0/) sections in `CHANGELOG.md`.

- Tags are `v<package.json version>`: `v1.0.0-pre.1`, `v1.0.0-pre.2`, …, `v1.0.0`, `v1.0.1`, `v1.1.0`.
  `.github/workflows/release.yml` rejects any other shape.
- **Until 1.0.0 GA**, every release is `1.0.0-pre.N`, cut from `main` while the physical-device matrix (#99)
  waits for hardware. A tag with `-` is published as a GitHub pre-release.
- **1.0.0** needs the #99 device sign-off and a green full host-editor run on the release commit.
- **After GA:** patch for fixes, minor for backward-compatible features, major for breaking changes.
  Removing or changing public API is a major release (record it under `### Breaking`).
- Never move, delete or re-push a published tag. Git URL users and OpenUPM pin tags; a bad release is
  fixed by the next version.

## Before the tag

Work from a clean worktree of the commit you will tag (normally `origin/main`).

1. **Scope.** Every issue in the release's milestone is closed or moved, and `main` is green on the
   required `ci` check.
2. **Third-party notices (#5).** `Third-Party Notices.md` and `Runtime/Transport/BouncyCastle/README.md`
   name the same bc-csharp upstream commit and strip commit as the vendored `Runtime/Transport/BouncyCastle/Lib/`.
   Refresh both in the same PR as any BouncyCastle re-sync, and add a notice for any newly vendored code.
   `LICENSE.md` stays MIT (#4).
3. **Repository gates.** `'./Tools~/ci/check.sh' --full` passes.
4. **Host-editor full run.** All the steps in [`agents/testing.md`](agents/testing.md), "Host-editor gates", run on the release
   commit: full EditMode and PlayMode suites with the skip baseline, the `ExternalNetwork` run, and the
   player builds.

   ```bash
   export UNITY_PATH=<Unity 2022.3.62f3 editor binary>
   './Tools~/unity/run-tests.sh' --platform EditMode
   './Tools~/unity/run-tests.sh' --platform PlayMode
   './Tools~/unity/run-tests.sh' --platform PlayMode --category ExternalNetwork
   './Tools~/unity/build-player.sh' --target win64-mono
   './Tools~/unity/build-player.sh' --target android-il2cpp
   './Tools~/unity/build-player.sh' --target android-il2cpp --bouncycastle
   './Tools~/unity/run-samples.sh'
   ```

   Record the results (commit, pass and skip counts, build sizes) in the release PR.

   **Certification matrix (release candidates, #404).** On the same commit, run the certification suites on
   every target at hand ([`agents/testing.md`](agents/testing.md), "Host-editor gates", item 8): the full
   PlayMode run, both Win64 standalone players, the Android emulator levels and the arm64 phone (the
   Linux player when a Linux host is available). Run them through `run`, which keeps each run's output and
   exit code in a directory of this commit, then gate the matrix over exactly the result files these runs
   printed (each prints `results <xml>, log <log>`; the emulator levels print it in their per-level logs). The
   shared cache also holds result files of earlier commits and of scoped runs, so never gate on
   `<cache>/results-*.xml`:

   ```bash
   rc="TestResults~/rc-$(git rev-parse --short HEAD)"; mkdir -p "$rc"
   run() { "$@" > "$rc/run-$(date +%s%N).log" 2>&1; echo "exit $? $*" >> "$rc/exits.txt"; }
   run './Tools~/unity/run-tests.sh' --platform PlayMode
   run './Tools~/unity/run-tests.sh' --platform StandaloneWindows64 --backend Mono
   run './Tools~/unity/run-tests.sh' --platform StandaloneWindows64 --backend IL2CPP
   run './Tools~/unity/run-emulator-tests.sh'
   run './Tools~/unity/run-device-tests.sh' --serial <phone serial>
   cat "$rc/exits.txt"
   emu="$(sed -n 's/^run-emulator-tests: .*; logs in //p' "$rc"/run-*.log)"
   mapfile -t xmls < <(sed -n 's/^run-[a-z-]*: results \(.*\), log .*/\1/p' "$rc"/run-*.log "$emu"/api*.log)
   python3 'Tools~/unity/platform_matrix.py' --fresh --out TestResults~/unity-platform-matrix.json --gate "${xmls[@]}"
   ```

   The PlayMode line here is the full PlayMode run of the block above: run that one through `run` rather than
   twice. Every row of `exits.txt` reads `exit 0`, or the release PR records that row's exit code and why (for
   example the IL2CPP player without a Visual Studio C++ toolchain on the host). Check it before the gate: a run
   that printed no result file leaves its cell at its absent status (`not-run` or `needs-device-validation`),
   which `--gate` does not fail. The phone run passes `--serial` so its device log covers the whole run
   ([`agents/testing.md`](agents/testing.md), item 4).

   `--gate` exits 1 on a `fail` or `incomplete` cell; fix it before the version bump. Cells that read
   `needs-device-validation` or `policy-disabled` are listed in the release notes. Keep
   `TestResults~/unity-platform-matrix.json` for step 8.
5. **Device matrix (GA only).** #99 is signed off. Pre-releases list it as pending in the release notes.
6. **Version bump PR.** In one PR against `main`:
   - `package.json` `version` is the new version.
   - `CHANGELOG.md` has a `## [X.Y.Z] - YYYY-MM-DD` section with the release date. Its entries come from
     `## [Unreleased]`, if that section exists. The section is what the GitHub Release shows, so write it
     for users.
   - `README.md` "Installation" names the new tag in its Git URL examples.
   - Preview the release notes. This command also checks that the tag matches `package.json`:
     `python3 'Tools~/ci/release_notes.py' vX.Y.Z`.

## Cut the release

7. Tag the merge commit of the version bump PR on `main` and push the tag:

   ```bash
   git fetch origin main
   git tag -a vX.Y.Z -m "TurboHTTP X.Y.Z" origin/main
   git push origin vX.Y.Z
   ```

8. The **Release** workflow (`.github/workflows/release.yml`) checks that the tag is on `main`, takes the
   notes from the CHANGELOG section, and creates the GitHub Release (a pre-release when the tag contains `-`).
   As its last step it attaches the [Asset Store copy](#asset-store-copy),
   `TurboHTTP-vX.Y.Z-asset-store.zip`. If it fails before the Release exists, fix the cause on `main` and release
   the next version. Do not re-tag. If only that last step fails, the tag and the Release stay as they are:
   attach the zip by hand (Asset Store copy, below). Once the Release exists,
   attach the certification matrix of step 4:
   `gh release upload vX.Y.Z TestResults~/unity-platform-matrix.json -R fatal10110/turboHTTP`.

## After the tag

9. **Install check.** In a new Unity 2022.3 project, add `https://github.com/fatal10110/turboHTTP.git#vX.Y.Z`
   through **Add package from git URL...**. It should compile with no console errors. Import one sample.
10. **OpenUPM.** OpenUPM builds new tags on its own. Check the build status on
    `https://openupm.com/packages/com.turbohttp.complete/`. A failed build there needs a new version.
11. **Announce.** Link the GitHub Release from the milestone or tracking issue, and close the milestone when
    it is complete.

## Asset Store copy

The store needs another layout than the package: everything under `Assets/TurboHTTP`, and `Samples` and
`Documentation` without the `~` (the uploader does not export such folders). The script reads a tag or commit
from git, never the working tree:

```bash
python3 'Tools~/release/store_package.py' vX.Y.Z --out <directory>
```

The zip holds `Assets/TurboHTTP` with `Runtime/`, `Editor/`, `Plugins/`, `Samples/`, `Documentation/`,
`package.json` (`TurboHttpLinkerProcessor` finds the package root by it), `README.md`, `CHANGELOG.md`,
`LICENSE.md` and `Third-Party Notices.md`. `Tests/`, `Development~/`, `Tools~/`, dot files and folders,
`AGENTS.md`, `CLAUDE.md` and `CONTRIBUTING.md` are left out, and links to them point at GitHub at the tag.
The build fails, and writes nothing, on a dangling link, a path over 150 characters, an asset without a
`.meta`, an internal file, or a new top-level entry that the script neither keeps nor leaves out. Two builds
of one commit by one version of the script are byte-identical, and the generated `.meta` GUIDs depend only on
the path, so they are the same in every release.

If the Release workflow's last step failed, build from a checkout of `main` (or of the fix) and attach it:
`gh release upload vX.Y.Z <directory>/TurboHTTP-vX.Y.Z-asset-store.zip -R fatal10110/turboHTTP`.

Before each upload (owner):

1. Unzip into the root of a new project, so that it gets `Assets/TurboHTTP`.
2. Compile it on Unity 6 for Windows, iOS and Android: **0 errors, 0 warnings** (the store rejects packages
   that show warnings, and nothing automated catches the Unity 6 ones), and build an Android IL2CPP player.
   With `TURBOHTTP_BOUNCYCASTLE` defined, the vendored `Lib/` showed 43 CS3021 warnings on 2026-12-13; what
   the store copy does about them is still open (#101).
3. Upload from Unity 2022.3 or newer (the version you upload from becomes the listing's minimum).
4. The listing is free. Its description carries the AI-use disclosure and the third-party notice line
   ([submission guidelines](https://assetstore.unity.com/publishing/submission-guidelines)).
