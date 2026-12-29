# Working on Audio and Video Controls

Read [DEVELOPERS.md](DEVELOPERS.md) and [CONTRIBUTING.md](CONTRIBUTING.md) before changing the extension.
Use the project skills in `CmdPalAvControls/.github/skills/` for Command Palette work.

## Agent skills

- Track work in [GitHub Issues](docs/agents/issue-tracker.md).
- Use the [triage labels](docs/agents/triage-labels.md) when available.
- Check the [device roles and release boundaries](docs/agents/domain.md) before changing behaviour.

## Delivery

Reproduce bugs and agree on observable acceptance checks. From the repository root, run
`python -B -m unittest discover -s scripts -p "test_store*.py"` for Store tooling.
For extension changes, run the locked restores and AV checks from
[the build workflow](.github/workflows/build.yml) on Windows and report hardware checks separately.

Keep Contractor-managed files in sync through their upstream source. Review changes against
the [handoff checklist](docs/agents/issue-tracker.md#finish-a-handoff).
Release, Store submission and publication require explicit approval.
