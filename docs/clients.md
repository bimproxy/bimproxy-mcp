# Connecting AI assistants

BIMproxy is a local MCP server that an assistant starts over stdio. `install.ps1` registers it in the assistants you
choose; this page shows what it writes, so you can do the same by hand.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -ListClients
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Client claude-desktop,codex
```

- `-ListClients` prints the assistants found on the PC (`id`, `detected`, name) and changes nothing.
- `-Client` takes a list of ids: `claude-desktop`, `claude-code`, `codex`, `antigravity`, `vscode`, `cursor`, `gemini`,
  or `all` or `none`. Without `-Client`, Claude Desktop and Claude Code are connected when found.
- `-WhatIf` shows what would be done and changes nothing.
- Before editing a config file, the script copies it to `<file>.bimproxy-<timestamp>.bak`. It keeps every other entry
  and can be run again without duplicating anything.
- `uninstall.ps1` removes the BIMproxy entry from every assistant.

The server is installed at `%LOCALAPPDATA%\BIMproxy\server\BIMproxy.Server.exe`. In the snippets below, replace
`<you>` with your Windows user name. Quit and reopen the assistant after any change.

Status: Claude Desktop and Claude Code are tested. The other assistants are **not tested yet**: the server start and
the MCP handshake are checked by automated tests with the exact command the installer writes, and tests in the real
clients come after the release. If one does not work, please open an issue.

## Claude Desktop (tested)

File: `%APPDATA%\Claude\claude_desktop_config.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source: [Connect to local MCP servers](https://modelcontextprotocol.io/docs/develop/connect-local-servers).

## Claude Code (tested)

```powershell
claude mcp add --scope user bimproxy "$env:LOCALAPPDATA\BIMproxy\server\BIMproxy.Server.exe"
```

Source: [Claude Code MCP](https://docs.anthropic.com/en/docs/claude-code/mcp).

## Codex (not tested yet)

File: `%USERPROFILE%\.codex\config.toml`

```toml
[mcp_servers.bimproxy]
command = 'C:\Users\<you>\AppData\Local\BIMproxy\server\BIMproxy.Server.exe'
args = []
tool_timeout_sec = 300
startup_timeout_sec = 30
```

`tool_timeout_sec = 300` because a write in Revit can take longer than Codex's default of 60 seconds.

Source: [Codex MCP](https://developers.openai.com/codex/mcp).

## Antigravity (not tested yet)

File: `%USERPROFILE%\.gemini\config\mcp_config.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source: [Antigravity MCP](https://antigravity.google/docs/mcp/).

## VS Code (not tested yet)

File: the user `mcp.json`, usually `%APPDATA%\Code\User\mcp.json` (or run "MCP: Open User Configuration"). The key is
`servers`, not `mcpServers`.

```json
{
  "servers": {
    "bimproxy": {
      "type": "stdio",
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source: [MCP servers in VS Code](https://code.visualstudio.com/docs/copilot/customization/mcp-servers).

## Cursor (not tested yet)

File: `%USERPROFILE%\.cursor\mcp.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source: [Cursor MCP](https://cursor.com/docs/context/mcp).

## Gemini CLI (not tested yet)

File: `%USERPROFILE%\.gemini\settings.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source: [Gemini CLI MCP servers](https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md).

See also the [install guide](install.md).
