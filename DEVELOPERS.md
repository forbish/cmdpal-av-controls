# Developer guide

## Prerequisites

Use Windows 11, PowerShell 7, the SDK version pinned in `global.json`, and a PowerToys Command Palette version with Dock support. The x64 build has been hardware-tested. ARM64 packaging has been verified through a cross-build.

## Build and register locally

From the repository root in PowerShell, build and verify the unsigned Debug MSIX.

```powershell
Set-Location CmdPalAvControls
dotnet run --project AvControlsChecks
dotnet build CmdPalAvControls.sln -p:Platform=x64 -p:AppxPackageSigningEnabled=false -p:GenerateAppxPackageOnBuild=true
./Check-Package.ps1 -Configuration Debug
```

The package and its SHA-256 checksum are written under `CmdPalAvControls/AppPackages` relative to the solution directory. The verification script compares the packaged binaries and artwork with the build outputs and source assets, checks the manifest and required files, and writes the checksum.

With Windows Developer Mode enabled, register the loose build from the same directory.

```powershell
$manifest = Resolve-Path 'CmdPalAvControls/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/AppxManifest.xml'
Add-AppxPackage -Register $manifest.Path
```

For a code-only rebuild of the same loose registration, close Command Palette and the extension before building, then reopen Command Palette. Reuse the registered build directory. Register again when the package manifest or identity changes.

Reload Command Palette extensions, then pin **Speaker**, **Microphone**, or **Camera** in Dock edit mode. If Windows rejects re-registration after a manifest change, raise the four-part package version and rebuild. Keep the development publisher and Dock IDs stable to preserve existing pins.

## Refresh artwork

Run `./assets/Export-Artwork.ps1` on Windows with ImageMagick and librsvg. A second run with the same renderer should produce identical files. The package includes only runtime assets. Command Palette uses the 100 px `Assets/StoreLogo.scale-200.png`.

| Source | Used for |
| --- | --- |
| [Icon](assets/masters/icon.png) | All package logos, splash screen, [Gallery icon](assets/ExtensionIcon.png), Store box art and optional tiles. |
| [Preview](assets/masters/preview.png) | [GitHub social preview](assets/social-preview.png) and [first Store screenshot](assets/store-preview.png). Use `-StorePreviewOnly` to export just the latter. |
| [Hero](assets/masters/hero.png) and [poster](assets/masters/poster.png) | [Windows and Xbox banner](assets/store-hero.png) and [portrait poster](assets/store-poster.png). |
| [Speaker](assets/speaker-flyout.png), [microphone](assets/microphone-flyout.png), [device selection](assets/microphone-roles.png) and [camera](assets/camera-flyout.png) | Finished 1920 × 1080 promotional panels with generic device names and replacement backgrounds. Replace directly when the UI changes. |
| `CmdPalAvControls/CmdPalAvControls/Assets/Controls/` | Runtime artwork. The Dock uses paired light and dark SVGs. Camera and mute flyout glyphs reuse these sources. Keep the Fluent licence with them. |
| `assets/flyout/` | Fluent glyphs unique to the flyouts and the custom pressed background. The exporter derives both themes and renders at twice the display size. |

Run `./assets/Export-Flyouts.ps1` for the flyouts alone. The full artwork export also runs this step. Add new icons to the appropriate source map in that script and to the required assets in `CmdPalAvControls/Check-Package.ps1`. Review the generated PNGs alongside their sources.

The generated preview and poster embed the icon. Refresh these masters separately when the design changes. Keep the screenshot order in [the listing](store/listing.json). The [Dock capture](assets/dock-controls.png) is a reference for the preview, too small for a Store screenshot.

Windows selects package logo variants by scale or target size. The Gallery PNG and the 150 px and 300 px Store tiles are copies of matching package images. The root copies keep upload files together and stay outside the MSIX.

## Build a Store candidate

Set `STORE_PACKAGE_NAME`, `STORE_PUBLISHER` and `STORE_PUBLISHER_DISPLAY_NAME` from Partner Center. Dispatch **Store candidate build** from `main` or run `CmdPalAvControls/Build-StorePackage.ps1` on Windows from a clean reviewed checkout with PowerShell 7 and Python 3. The default submission candidate requires a matching changelog version, such as `0.0.4` for MSIX package `0.0.4.0`. Both entry points build and verify an unsigned x64 and ARM64 bundle and record the source commit, package version and SHA-256 before manual submission. A trial dispatch or local `-Trial` builds a distinctly named bundle and records `trial: true`. Both use the rotating `Store/Candidate` directory. Previously released files directly under `Store` are preserved.

Both build workflows restore from the checked-in NuGet lockfiles using nuget.org. Restore audits direct and transitive dependencies. Store builds fail on high or critical findings, or if NuGet cannot fetch advisory data. For dependency or SDK changes, regenerate the affected lockfiles with `dotnet restore --force-evaluate` from the solution directory before committing.

For normal updates, follow [automatic releases](#automatic-releases). For recovery, verify the candidate commit and SHA-256 against the original tag before taking any action.

### Listing and release notes

Edit [the Store listing](store/listing.json) for US English copy, artwork order and reference settings. The website, support and privacy URLs are intended destinations. Confirm the saved links in Partner Center before changing them. Keep private certification notes and account data out of Git.

The Gallery shares the Store title, summary, description, publisher, website and product ID. Keep Gallery-specific fields in the same file under `gallery`. Run `python scripts/store-listing.py --gallery ../CmdPal-Extensions/extensions/forbish/audio-and-video-controls/extension.json` with the Gallery checkout alongside this repository. The command replaces only that manifest. Review the diff, icon and screenshots, then run the [Gallery validator](https://github.com/microsoft/CmdPal-Extensions/blob/main/docs/CONTRIBUTING.md) before submitting changes upstream.

Write customer-facing changes once in the matching [changelog](CHANGELOG.md) section as plain text bullets, one change per line. Put contributor credits after the customer changes under a separate heading. Run `python scripts/store-listing.py` from the repository root to preview the listing with **What's new in this version** populated from that section. Non-trial Store builds include the preview as `CmdPalAvControls-store.msixbundle.listing.json` alongside the verified bundle. Only the bundle goes in the Packages field.

The JSON contains selected [submission API fields](https://learn.microsoft.com/en-us/windows/uwp/monetize/manage-app-submissions). Select `include_listing` to ship the reviewed listing with the bundle. Keep API-created submissions in the API throughout editing. Website, support and privacy links are managed in Partner Center.

In Partner Center, verify that the listing states the Windows 11 and PowerToys Command Palette Dock requirements, and includes the [privacy policy](PRIVACY.md). Use a manual publishing hold when submission and publication need separate approval. After publication, smoke-test the Store install before adding its product ID to the Command Palette Gallery.

If a local build is interrupted while moving the candidate, inspect `Store/.staging` and `Store/.previous-candidate` before retrying. If `Store/Candidate` is missing, restore the verified prior candidate by renaming `Store/.previous-candidate` to `Candidate`.

## Automatic releases

For a product change, put exactly one of `Release: patch`, `Release: minor` or `Release: major` on the first nonblank line under `## [Unreleased]` in CHANGELOG.md. Use patch for fixes and artwork, minor for compatible features and major for breaking changes. For example:

```markdown
## [Unreleased]

Release: patch

- Refresh the Windows app icon.
```

Leave the manifest version and numbered history alone. The required Windows check previews the decision. After a protected squash, the [release workflow](.github/workflows/dependency-release.yml) verifies the tested tree, consumes the marker and prepares a two-file PR with the MSIX version and numbered notes. The marker never reaches the Store. Include plain customer-facing bullets or the writer supplies a short fallback. Keep release tooling, product changes and dependency updates in separate PRs.

Verified shipping NuGet and SDK updates default to patch without a marker. The workflow generates notes from the resolved versions. CI-only changes do not ship an app. Major dependency changes need compatibility review by the Scheduled PR Engineer before merge.

Enable only after the previous release has shipped. Use two private Apps installed on this repository alone. In each main-only environment disable administrator bypass, set the variable `RELEASE_CLIENT_ID` and supply the environment secret `RELEASE_PRIVATE_KEY`.

- `release-pr` uses Contents and Pull requests write with no ruleset exemptions.
- `release-tag` uses Contents write only. Make its App the sole actor allowed to create protected release tags. Keep updates and deletion blocked. Never exempt either App from main protection.

The read-only [dependency verifier](.github/scripts/dependency-evidence.py) is managed by the [Contractor release contract](.github/contractor.json5). Set `DEPENDENCY_REPAIR_AUTHORS` to space-separated numeric GitHub IDs of trusted repair authors. With no IDs, only original Renovate PRs qualify. A replacement must use `pr-repair/<original-number>` and match the original dependency changes for every target. Repairs to linked AV sources must also pass the AV checks step. Unexpected changes since the last release require reconciliation.

Documentation, Store and AV test sources, `.gitignore` and Renovate configuration can land between releases without a version bump. Keep `CHANGELOG.md` for release intent. Changes to `LICENSE` and `THIRD-PARTY-NOTICES.md` need a release choice because the package includes both files.

The planner checks each intervening main commit in order on preparation and again before tagging. Each must be a signed same-repository squash matching the tested tree with all six main checks. Contractor action updates also require Renovate provenance and a signed revision matching an immutable upstream release. The first interval after v1.1.1 includes the reviewed release tooling rollout and handbook migration. Unknown changes, including other workflow edits, still require reconciliation.

The release branch suffix binds the signed source, original PR head, workflow evidence and dependency changes. The tag job repeats verification on the metadata parent and stops on drift.

Set repository variable `DEPENDENCY_RELEASE_BOT` to the release PR App login including `[bot]` last. The merged PR must match freshly generated files. All six checks and the Store candidate must pass on its exact commit before the Publisher creates the tag. The tag starts source publication and [Store delivery](#deliver-a-store-update).

If main advances, an earlier version remains pending, or a generated branch already exists, reconcile the existing PR and release evidence before continuing. Leave ambiguous merges, missing checks and failed automation for the Scheduled PR Engineer. Never move a tag or automatically retry Store writes.

## Deliver a Store update

[Store delivery](.github/workflows/store-delivery.yml) defaults to read-only preview. With `include_listing` enabled it replaces the en-US listing fields, release notes, five desktop screenshots in manifest order, square logo, poster, 300 px icon and widescreen promotional artwork. Other locales, image types, pricing and unrelated packages stay unchanged. Keep concurrent edits out of Partner Center.

### One-time setup

- Protect the `store-submission` GitHub environment before adding credentials. Restrict deployments to the protected `main` branch and disable admin bypass. The protected stable release tag authorizes publication without a second reviewer. Restrict tag creation to the Publisher App once enabled.
- Link a dedicated Entra application to Partner Center. Confirm the narrowest working product permissions before considering [account-wide roles](https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/overview-of-roles-and-permissions-for-account-users).
- Set environment variables `STORE_TENANT_ID` and `STORE_CLIENT_ID`, and secrets `STORE_CLIENT_SECRET` and `STORE_RECEIPT_KEY`. Generate the latter as 32 random bytes encoded as 64 hex digits. Retain it privately to decrypt receipts. Leave `STORE_ALLOWED_OPERATION` unset for preview only.
- Run `python -B -m unittest discover -s scripts -p "test_store*.py"` offline. GnuPG enables the receipt round-trip test. Tests use synthetic data.

### Automatic delivery

A manifest change on main builds a candidate. The Publisher waits for that build and all required checks before creating the protected stable tag. With `STORE_ALLOWED_OPERATION=tag-release`, a successful first tag push run of the source workflow **and** the matching published stable GitHub release authorize Store delivery. This includes en-US copy and artwork, submits for certification and requests automatic publication. Ordinary merges, draft releases, manual source runs and reruns cannot initiate this path. An unset operation runs a read-only preview.

Delivery uses the current main workflow and requires the tagged commit in its history, exactly one unexpired matching candidate, unchanged listing and image sources, one published Store package and no pending draft. Review the encrypted receipt on failure. Never push a replacement tag to retry. Confirm publication in Partner Center and verify the installed update separately.

### Manual operator sequence

1. Dispatch **preview** from current main with the reviewed full source SHA, Store build run ID and artifact ID. Check the verified bundle digest against the build checksum. Download the encrypted `store-receipt` artifact and run `gpg --decrypt receipt.gpg` privately. Confirm the published filename and pending state. Preview reads Partner Center without changing it.
2. For listing updates, use the same `include_listing` choice throughout. Check the preview's encrypted receipt and approve the printed fingerprint as `plan_sha256` for every listing write and every **release**. Stop on an unexpected pending submission. If main has advanced beyond the build, review the changes and supply the current full main SHA as `reapproved_sha` when creating a draft. The original tag must still match the build SHA.
3. **Automatic publication** requires a separate decision. For **release**, enter the approved digest and exact published filename, enable only `release` in `STORE_ALLOWED_OPERATION` and approve the protected dispatch. This creates, uploads, verifies and commits once with Immediate publication after certification. Clear the variable after use. A successful commit does not confirm publication. Inspect the same run via preview with its ID in `stage_run_id`, then verify a clean Store install. Never retry a write on an ambiguous outcome.
4. For **stage**, verify the matching release tag, enter the exact lowercase SHA-256 and published bundle filename, and enable only `stage` in `STORE_ALLOWED_OPERATION`. Approve one dispatch. Inspect the receipt for `UploadVerified` and the exact draft ID. Clear the variable after use.
5. For **certify**, repeat those inputs with the successful stage run ID and enable only `certify` for that dispatch. The workflow checks the receipt, draft contents, upload bytes and manual hold again before [requesting certification](https://learn.microsoft.com/en-us/windows/uwp/monetize/commit-an-app-submission). Clear the variable. Check the result in Partner Center. Only the owner publishes.

Complete the sequence within the candidate's 14-day lifetime. If main advances, preview the original candidate and stage run again from the new tip. Review the intervening changes and verify the draft ID before entering the new full main SHA in `reapproved_sha` for certification. Keep all candidate inputs and the stage run ID unchanged. The staging revision must contain the candidate commit and remain in main's history. Actions artifacts are accessible on a public repository, so receipts are encrypted. Keep a private copy before the 90-day retention expires. Delivery stops if Partner Center cannot return the uploaded bytes for verification or changes inherited fields unexpectedly.

### Recovery

A preview with the original delivery run ID checks the [submission status](https://learn.microsoft.com/en-us/windows/uwp/monetize/get-status-for-an-app-submission), submission and product. Only a matching published ID, bundle filename and version count as channel publication. Recheck pending or changing states. Inspect the encrypted evidence and route failed, cancelled or mismatched results to repair. Verify the intended audience can install the update before closing a security fix.

Inspect the latest receipt and run preview with the same inputs and stage run ID to read that submission, even after an interrupted stage. If the runner died before saving the ID, preview without a stage ID and reconcile the pending submission in Partner Center. If ancestry verification fails, artifacts expired or a commit response was lost, check the exact submission and publishing hold in Partner Center before any further action. Resolve conflicting drafts manually. The workflow never deletes one.

## Publish a GitHub source release

After the metadata commit passes all checks, the Publisher creates the protected
stable tag for the checked manifest and changelog version. A new tag push
automatically publishes an immutable GitHub release with source archives and
notes. The publisher reuses existing checks on the tagged commit.

For a tag created before this workflow was installed or to recover an
interrupted publication, run **Publish GitHub source release** from protected
`main`. Use **Preview**, then **Draft** and **Publish** after reviewing the
notes. The notes link to the Microsoft Store listing. Store packaging and
submission have their own process.

## Diagnose devices

Run these commands from the same `CmdPalAvControls` solution directory.

| Command                                                      | What it checks                                                                            |
| ------------------------------------------------------------ | ----------------------------------------------------------------------------------------- |
| `dotnet run --project AvControlsChecks`                      | State mapping and Dock behaviour with fixtures.                                           |
| `dotnet run --project AvControlsChecks -- --once`            | One live reading of the monitored devices.                                                |
| `dotnet run --project AvControlsChecks -- --probe`           | Live updates when the monitored readings change.                                          |
| `dotnet run --project AvControlsChecks -- --devices`         | Individual input readings and per-camera driver errors.                                   |
| `dotnet run --project AvControlsChecks -- --devices --probe` | Changes to those detailed readings.                                                       |
| `dotnet run --project AvControlsChecks -- --watch-dock`      | Published Dock icon and label changes through the production event loop over two minutes. |

To test live input switching, run `dotnet run --project AvControlsChecks -- --verify-mic-switch "alternate device name"`. Start with both input roles on the same device. Supply a name fragment that matches one other enabled input. The check changes both input defaults and restores them in its cleanup.

Windows device notifications refresh inventories and defaults. Core Audio callbacks update volume and mute, with fresh reads when a flyout opens or an action completes and a ten-second check for missed notifications. The extension refreshes inventories and rebinds callbacks after resume.

Camera status comes from passive Media Foundation activity reports and read-only driver queries. The activity monitor restarts after resume and retries failed starts. If Windows re-enables a camera before its capture interface appears, the extension keeps checking for the interface while the device is present.

For the supported colour/IR USB module (`VID_3277&PID_0059`), the extension subscribes on the colour interface and pairs it with IR only when both interfaces share a USB parent. Shutter signals within 100 ms of a read share one deferred confirmation. Echoes from that confirmation cannot schedule another. A two-second health check covers missed events. The extension also checks the colour interface every 500 ms while the shutter state is settling or the subscription is unavailable. With no matching colour interface, the health check runs every second. The extension queries status without opening a capture stream.

- **Camera.** The flyout shows each webcam's state. The supported colour/IR module combines both privacy flags in its colour camera row. The Dock chooses the highest state across the rows in this order.
  - **Active** means Windows reports a stream and the camera has no known hardware block.
  - **Inactive** means there is no reported stream or known block, and either the shutter reports clear or Windows reports the camera is idle.
  - **Unknown** means available readings cannot establish a state.
  - **Off** means the hardware privacy control is blocking video.
  - **Disabled** means Windows has disabled the device. **Open Camera Settings** opens the page where it can be re-enabled.

  The **Properties** cog opens the device's Windows settings, which may show a preview. Keep in mind that a second camera can take priority in the Dock while the flyout still shows the first camera's individual state.

- **Microphone.** The pin follows the communications input for both percentage and mute, so keyboards that mute this role update the slash. When Windows reports no separate communications input, it follows the default input. If a lookup fails, two retries follow after 250 ms and a further second. During recovery, fresh volume and mute readings still apply to known endpoints. The diagnostic probe reports separate communications readings for either direction when the defaults differ.
- **Speaker.** The pin follows the ordinary default output even when calls use a different device. The icon preserves the volume's wave count when muted. It shows zero waves at 0%, one wave at 1–49%, and two waves at 50–100%.
- **Audio controls.** Select a row to open its role menu. **Set as default device** assigns both Windows audio roles for that direction. **Set as default communications device** changes only the communications role. When the roles differ, each has its own volume and mute controls. Each row's **Properties** cog opens that device's properties. **Open Sound Settings** opens the main Sound page. Ctrl+Enter opens Volume Mixer from the device list. Enter opens device properties from the role menu. The + and − buttons adjust the selected endpoint in two-percentage-point steps. The mute button keeps its volume-appropriate slashed icon and stays highlighted while muted. The monochrome flyout icons follow the Dock’s light or dark override, with the Windows theme as the fallback. Windows media keys still send ordinary system volume commands.

## CI and releases

GitHub Actions runs checks and builds and verifies an unsigned x64 MSIX on pull requests, pushes to `main`, and manual dispatch. Runs on `main` also upload the MSIX and SHA-256 checksum for 14 days, download them from the same run, and verify the checksum again. The development manifest uses the scaffold identity for local registration. Store candidates use the Partner Center identity.

Renovate merges minor and patch updates for NuGet, the .NET 10 SDK and actions in the build and Contractor checks after CI passes. Major updates, runner images and Store or release workflow changes require review. Contractor owns the shared release workflows. Keep Dependabot security updates enabled until Renovate advisory coverage has been verified. The required PR build skips artifact transfer and cannot exercise the manually dispatched Store workflow.

On Windows, run the pull-request job locally with [act in host runner mode](https://nektosact.com/usage/runners.html). Run this from the repository root. For the SDK setup step, set `DOTNET_INSTALL_DIR` to a writable location you intend to use.

```powershell
act pull_request -W .github/workflows/build.yml -j build -P windows-2025=-self-hosted
```

Host mode uses the local Windows environment and checks out the project into a temporary workspace. Local `act` runs skip the artifact transfer steps. Use a GitHub-hosted run to verify the upload and download.

Require **Test and package (x64)** and **contractor** from GitHub Actions on `main`. The published artifact check runs only after merge and is part of the release gate.

See [Contributing](CONTRIBUTING.md) for the hardware smoke test.
