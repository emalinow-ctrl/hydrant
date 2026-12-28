# WinGet

These files let people install Hydrant with:

```powershell
winget install emalinow-ctrl.Hydrant
```

once the manifest is accepted into the public [winget-pkgs](https://github.com/microsoft/winget-pkgs) repository. Hydrant installs as a portable app, so `hydrant` works from any terminal afterwards.

## What's here

- `generate.sh <version> <SHA256SUMS.txt> <out-dir>` writes the three manifest files for one release, taking the hashes from that release's own `SHA256SUMS.txt`.
- `manifests/e/emalinow-ctrl/Hydrant/<version>/` is the output for the current release, laid out the way winget-pkgs expects.
- The release workflow runs the generator for every tag and attaches the result as a workflow artifact named `winget-manifests`.

## Submitting a new version (maintainer)

Submitting is a public pull request to Microsoft's repository, so a maintainer does it:

1. Check the manifests locally: `winget validate --manifest packaging\winget\manifests\e\emalinow-ctrl\Hydrant\<version>`
2. Try the install: `winget install --manifest packaging\winget\manifests\e\emalinow-ctrl\Hydrant\<version>`
3. Submit with [wingetcreate](https://github.com/microsoft/winget-create): `wingetcreate submit packaging\winget\manifests\e\emalinow-ctrl\Hydrant\<version>`, or copy the folder into a fork of winget-pkgs and open a pull request.

The first submission gets a manual review from the winget-pkgs maintainers; later versions are usually automatic.
