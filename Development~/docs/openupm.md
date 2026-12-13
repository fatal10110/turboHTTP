# OpenUPM submission

`com.turbohttp.complete` is listed on [OpenUPM](https://openupm.com) (#101, submitted 2026-12-13 in
[openupm/openupm#7399](https://github.com/openupm/openupm/pull/7399)). OpenUPM builds every new semver tag on
its own, so a release needs no submission step.

## Listing

The entry is `data/packages/com.turbohttp.complete.yml` in
[`openupm/openupm`](https://github.com/openupm/openupm); change it by pull request there. It tracks git tags
with `minVersion: '1.0.0'`, so the `1.0.0-pre.2` pre-release is not published.

What keeps a release publishable:

- `package.json` at the repository root, with a matching version at each tag. The Release workflow enforces this.
- Semver tags, `vX.Y.Z[-pre.N]` ([`release-checklist.md`](release-checklist.md)).
- Package contents filtered by `.npmignore`. Preview them with `npm pack --dry-run` from the repository root.

Check a release's build at `https://openupm.com/packages/com.turbohttp.complete/`.

## Install (for users)

```text
openupm add com.turbohttp.complete
```

Or add the scoped registry to `Packages/manifest.json` by hand. The README shows the snippet.

## Pre-releases

OpenUPM lists `-pre.N` versions as pre-releases. Unity's Package Manager shows them when
**Enable Pre-release Packages** is on (Project Settings > Package Manager). Pinning one in `manifest.json`
always works.
