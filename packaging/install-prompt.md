<!-- Install prompt, in English (any AI assistant understands it and answers in the user's language). package.ps1 fills {{ZIP_URL}} and {{SHA256}}. -->
Install BIMproxy, the MCP server for Autodesk Revit (https://github.com/bimproxy/bimproxy-mcp), on this Windows PC. Answer in my language and tell me your plan before you start.

1. Download {{ZIP_URL}} into a new, empty temporary folder.
2. Check that its SHA-256 is exactly {{SHA256}}. If it differs, stop, delete the folder and tell me.
3. Extract it, read install.ps1 and sum up what it changes.
4. Ask me to close Revit and my AI assistants. Run `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -ListClients` (read-only; each line is id, detected, name). Ask me which detected assistants to connect, and whether to turn on the update notice (once a day the Revit add-in asks GitHub for the latest version number; nothing else is sent; off by default).
5. Run `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Client <chosen ids, comma separated> -UpdateNotice <on|off>`.
6. Show me its summary, delete the temporary folder, and tell me to restart Revit and my assistants.

Rules: download nothing else, change nothing outside install.ps1, never edit a configuration file by hand, never ask for a password or token. If install.ps1 exits with code 4 (sandboxed app such as Claude Desktop), tell me to run it from a normal terminal or to use the setup program. If it exits with code 6 (Windows Smart App Control is on), stop: it changed nothing; tell me to turn Smart App Control off in Windows Security, then try again.
