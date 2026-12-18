# Connecter des assistants IA

BIMproxy est un serveur MCP local qu'un assistant lance en stdio. `install.ps1` l'enregistre dans les assistants que
vous choisissez ; cette page montre ce qu'il écrit, pour que vous puissiez le faire à la main.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -ListClients
powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Client claude-desktop,codex
```

- `-ListClients` affiche les assistants trouvés sur le PC (`id`, `detected`, nom) et ne change rien.
- `-Client` prend une liste d'identifiants : `claude-desktop`, `claude-code`, `codex`, `antigravity`, `vscode`,
  `cursor`, `gemini`, ou `all` ou `none`. Sans `-Client`, Claude Desktop et Claude Code sont connectés quand ils sont
  trouvés.
- `-WhatIf` montre ce qui serait fait et ne change rien.
- Avant de modifier un fichier de configuration, le script le copie en `<fichier>.bimproxy-<horodatage>.bak`. Il garde
  toutes les autres entrées et peut être relancé sans rien dupliquer.
- `uninstall.ps1` retire l'entrée BIMproxy de chaque assistant.

Le serveur est installé dans `%LOCALAPPDATA%\BIMproxy\server\BIMproxy.Server.exe`. Dans les extraits ci-dessous,
remplacez `<you>` par votre nom d'utilisateur Windows. Quittez et rouvrez l'assistant après toute modification.

État : Claude Desktop et Claude Code sont testés. Les autres assistants ne sont **pas encore testés** : le démarrage du
serveur et la poignée de main MCP sont vérifiés par des tests automatiques avec la commande exacte que l'installeur
écrit, et les tests dans les vrais clients viendront après la publication. Si l'un ne fonctionne pas, ouvrez une issue.

## Claude Desktop (testé)

Fichier : `%APPDATA%\Claude\claude_desktop_config.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source : [Connect to local MCP servers](https://modelcontextprotocol.io/docs/develop/connect-local-servers) (en anglais).

## Claude Code (testé)

```powershell
claude mcp add --scope user bimproxy "$env:LOCALAPPDATA\BIMproxy\server\BIMproxy.Server.exe"
```

Source : [Claude Code MCP](https://docs.anthropic.com/en/docs/claude-code/mcp) (en anglais).

## Codex (pas encore testé)

Fichier : `%USERPROFILE%\.codex\config.toml`

```toml
[mcp_servers.bimproxy]
command = 'C:\Users\<you>\AppData\Local\BIMproxy\server\BIMproxy.Server.exe'
args = []
tool_timeout_sec = 300
startup_timeout_sec = 30
```

`tool_timeout_sec = 300` car une écriture dans Revit peut dépasser les 60 secondes par défaut de Codex.

Source : [Codex MCP](https://developers.openai.com/codex/mcp) (en anglais).

## Antigravity (pas encore testé)

Fichier : `%USERPROFILE%\.gemini\config\mcp_config.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source : [Antigravity MCP](https://antigravity.google/docs/mcp/) (en anglais).

## VS Code (pas encore testé)

Fichier : le `mcp.json` utilisateur, en général `%APPDATA%\Code\User\mcp.json` (ou lancez « MCP: Open User
Configuration »). La clé est `servers`, pas `mcpServers`.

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

Source : [MCP servers in VS Code](https://code.visualstudio.com/docs/copilot/customization/mcp-servers) (en anglais).

## Cursor (pas encore testé)

Fichier : `%USERPROFILE%\.cursor\mcp.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source : [Cursor MCP](https://cursor.com/docs/context/mcp) (en anglais).

## Gemini CLI (pas encore testé)

Fichier : `%USERPROFILE%\.gemini\settings.json`

```json
{
  "mcpServers": {
    "bimproxy": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\BIMproxy\\server\\BIMproxy.Server.exe"
    }
  }
}
```

Source : [Gemini CLI MCP servers](https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md)
(en anglais).

Voir aussi le [guide d'installation](install.md).
