# Device roles and release boundaries

The speaker pin follows the default output. The microphone pin follows the communications
input. Setting the default device assigns both roles. Setting the communications device
alone can split them, with independent volume and mute controls in the flyout.

The [developer guide](../../DEVELOPERS.md) documents separate GitHub source releases
and Microsoft Store delivery. Review the [changelog](../../CHANGELOG.md) for prior behaviour.

Check `GLOSSARY.md` and relevant decisions in `docs/adr/` when present. Flag conflicting
terms before changing device behaviour. Record durable decisions with their alternatives,
consequences and superseded decisions.
