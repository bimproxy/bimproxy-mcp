BIMproxy 0.4.0 - free, NOT code-signed yet
=========================================

BIMproxy lets an AI assistant (Claude Desktop, Claude Code) work with the Autodesk Revit model you have open.

TESTED ON: Revit 2027. Built for Revit 2024, 2025 and 2026 as well, but NOT tested in Revit on those versions.

EASIEST: run bimproxy-0.4.0-setup.exe (same files, same result). The steps below are the manual way.
Download: https://github.com/bimproxy/bimproxy-mcp/releases/latest (bimproxy-0.4.0-setup.exe, bimproxy-0.4.0-win-x64.zip, SHA256SUMS.txt).
Check the SHA-256 first: Get-FileHash <file> -Algorithm SHA256, and compare it with SHA256SUMS.txt.
Windows SmartScreen may warn about an unknown publisher (the setup is not code-signed yet): More info > Run anyway.

INSTALL (per user, no administrator rights, no network access)
  1. Close Revit and quit Claude Desktop.
  2. Right-click install.ps1 > "Run with PowerShell", or run:
       powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1
     Add -UpdateNotice on to be told when a new version is out (once a day the add-in asks GitHub for the latest
     version number; nothing else is sent, nothing is downloaded). Off by default.
     (when you right-click, the window waits for Enter at the end so you can read the messages)
  3. Restart Claude Desktop. Start Revit and click "Always load" once for BIMproxy
     (this is expected: this version is not code-signed yet).
  4. In Claude, ask: "List the levels of my model".
     Nothing happens? Check that Revit is open with a model and that Claude was restarted.
     The log is %LOCALAPPDATA%\BIMproxy\logs\install.log

WHAT IT CHANGES (nothing else)
  - %APPDATA%\Autodesk\Revit\Addins\<year>\BIMproxy\ and BIMproxy.addin (Revit 2024-2027, those found)
  - %LOCALAPPDATA%\BIMproxy\server\ (the MCP server)
  - the "bimproxy" entry of Claude Desktop's claude_desktop_config.json (a .bak-<date> backup is written)
  - the Claude Code user-scope "bimproxy" MCP server, if the claude command is available
  Log: %LOCALAPPDATA%\BIMproxy\logs\install.log

UNINSTALL
  powershell -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1
  Your settings, aliases and audit journal are kept unless you add -RemoveUserData
  (this also removes the private copies of a packaged Claude Desktop and the .bak-<date> backups).

Exit codes: 0 done, 2 Revit or an AI client is running, 3 no supported Revit found, 4 refused inside a packaged app,
5 installed in Revit but no AI client (Claude Desktop, Claude Code) was found to connect (install one, then run it again),
6 Windows Smart App Control is on and blocks this unsigned version (nothing was changed),
1 other error.

LICENCE: Apache License 2.0 (files LICENSE and NOTICE in this folder). Copyright 2026 The BIMproxy Authors.
The name "BIMproxy" is not covered by the licence: see docs/trademarks.md at https://github.com/bimproxy/bimproxy-mcp
Autodesk and Revit are trademarks of Autodesk, Inc. BIMproxy is an independent project, not affiliated with or endorsed by Autodesk.

---------------------------------------------------------------------------------------------------

BIMproxy 0.4.0 - gratuit, PAS ENCORE signé
=========================================

BIMproxy permet à un assistant IA (Claude Desktop, Claude Code) de travailler avec la maquette Revit ouverte.

TESTÉ SUR : Revit 2027. Construit aussi pour Revit 2024, 2025 et 2026, mais NON testé dans Revit sur ces versions.

LE PLUS SIMPLE : lancez bimproxy-0.4.0-setup.exe (mêmes fichiers, même résultat). Les étapes ci-dessous sont la méthode manuelle.
Téléchargement : https://github.com/bimproxy/bimproxy-mcp/releases/latest (bimproxy-0.4.0-setup.exe, bimproxy-0.4.0-win-x64.zip, SHA256SUMS.txt).
Vérifiez d'abord le SHA-256 : Get-FileHash <fichier> -Algorithm SHA256, et comparez-le avec SHA256SUMS.txt.
Windows SmartScreen peut avertir d'un éditeur inconnu (l'installeur n'est pas encore signé) : Informations complémentaires > Exécuter quand même.

INSTALLATION (par utilisateur, sans droits administrateur, sans accès réseau)
  1. Fermez Revit et quittez Claude Desktop.
  2. Clic droit sur install.ps1 > « Exécuter avec PowerShell », ou lancez :
       powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1
     Ajoutez -UpdateNotice on pour être prévenu des nouvelles versions (une fois par jour, le module demande à GitHub
     le numéro de la dernière version ; rien d'autre n'est envoyé, rien n'est téléchargé). Désactivé par défaut.
     (avec le clic droit, la fenêtre attend la touche Entrée à la fin pour que vous puissiez lire les messages)
  3. Redémarrez Claude Desktop. Démarrez Revit et cliquez une fois sur « Toujours charger » pour BIMproxy
     (normal : cette version n'est pas encore signée).
  4. Dans Claude, demandez : « Liste les niveaux de ma maquette ».
     Rien ne se passe ? Vérifiez que Revit est ouvert avec une maquette et que Claude a été redémarré.
     Le journal est %LOCALAPPDATA%\BIMproxy\logs\install.log

CE QUI CHANGE (rien d'autre)
  - %APPDATA%\Autodesk\Revit\Addins\<année>\BIMproxy\ et BIMproxy.addin (Revit 2024-2027, ceux trouvés)
  - %LOCALAPPDATA%\BIMproxy\server\ (le serveur MCP)
  - l'entrée "bimproxy" de claude_desktop_config.json de Claude Desktop (sauvegarde .bak-<date> écrite)
  - le serveur MCP "bimproxy" de Claude Code (portée utilisateur), si la commande claude existe
  Journal : %LOCALAPPDATA%\BIMproxy\logs\install.log

DÉSINSTALLATION
  powershell -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1
  Vos réglages, alias et journal d'audit sont conservés, sauf avec -RemoveUserData
  (cela supprime aussi les copies privées d'un Claude Desktop empaqueté et les sauvegardes .bak-<date>).

Codes de sortie : 0 terminé, 2 Revit ou un client IA est ouvert, 3 aucun Revit pris en charge, 4 refusé dans une application empaquetée,
5 installé dans Revit mais aucun client IA (Claude Desktop, Claude Code) trouvé pour le relier (installez-en un, puis relancez),
6 Smart App Control de Windows est activé et bloque cette version non signée (rien n'a été modifié),
1 autre erreur.

LICENCE : Apache License 2.0 (fichiers LICENSE et NOTICE dans ce dossier). Copyright 2026 The BIMproxy Authors.
Le nom "BIMproxy" n'est pas couvert par la licence : voir docs/trademarks.md sur https://github.com/bimproxy/bimproxy-mcp
Autodesk et Revit sont des marques d'Autodesk, Inc. BIMproxy est un projet indépendant, non affilié à Autodesk et non approuvé par Autodesk.
