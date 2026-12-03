<!-- Install prompt, in English (any AI assistant understands it and answers in the user's language). package.ps1 fills {{ZIP_URL}} and {{SHA256}}. -->
Install BIMproxy (MCP server for Autodesk Revit, https://github.com/bimproxy/bimproxy-mcp) on this Windows PC. Answer in my language and tell me what you will do before you start.

1. Download {{ZIP_URL}} into a new empty temporary folder.
2. Verify its SHA-256 is exactly {{SHA256}}. If not, stop, delete the folder and tell me.
3. Extract it, read install.ps1 and summarize what it changes.
4. Make sure Revit and Claude Desktop are closed, then run: powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1
5. Show me its summary and delete the temporary folder.

Download nothing else, change nothing outside install.ps1, and never ask me for a password or token. If install.ps1 exits with code 4 (it cannot install from inside a packaged app), tell me to run it from a normal Windows PowerShell window.
