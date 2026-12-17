# Changelog

## Unreleased

- **Lean preset.** `HELMSMAN_TOOLSETS=lean` serves 16 tools, the observe-act loop and the server tools, in about 19,400 tokens of tools/list instead of the default's 57,200. It is a base like `default`: `lean,+browser` adds a whole toolset, and `HELMSMAN_EXCLUDE_TOOLS` and `HELMSMAN_READ_ONLY` apply afterwards. `-lean` and a misspelt preset alone fail closed. get_server_info reports `toolsets.presets` and `toolsets.leftOutByPreset`, and embedders choose it with `ToolsetSelection.For([Toolsets.LeanPreset])`. See [The lean preset](docs/TOOLS.md#the-lean-preset).
