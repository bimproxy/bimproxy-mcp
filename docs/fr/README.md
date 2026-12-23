# BIMproxy – serveur MCP pour Autodesk Revit

<a href="https://bimproxy.com/fr">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="../assets/banner.png">
    <img src="../assets/banner.webp" width="100%" alt="BIMproxy, le serveur MCP pour Autodesk Revit : une maquette construite étape par étape par des appels d'outils MCP">
  </picture>
</a>

<p align="center">
  <a href="https://bimproxy.com/fr"><b>Site web</b></a> ·
  <a href="https://github.com/bimproxy/bimproxy-mcp/releases/latest"><b>Télécharger</b></a> ·
  <a href="install.md"><b>Guide d'installation</b></a> ·
  <a href="../README.md"><b>Documentation</b></a> (en anglais) ·
  <a href="../../README.md"><b>English</b></a>
</p>

Un serveur MCP et un module Revit qui donnent aux assistants IA comme Claude un accès sûr et anonymisé à la maquette Revit
que vous avez ouverte. Gratuit et open source, Windows uniquement.

Version 0.4.1. Revit 2027 est testé ; Revit 2024, 2025 et 2026 sont compilés mais non testés dans Revit.

## Installer

**Windows 11 : désactivez d'abord le Contrôle intelligent des applications** (Smart App Control ; Sécurité Windows >
Contrôle des applications et du navigateur > Paramètres du Contrôle intelligent des applications). Il bloque tout
programme non signé, et BIMproxy ne l'est pas encore. Ce n'est pas votre antivirus : Microsoft Defender reste actif.

Dans Windows PowerShell, Revit fermé :

```powershell
irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1 | iex
```

Ou téléchargez `bimproxy-0.4.1-setup.exe` ou `bimproxy-0.4.1-win-x64.zip` depuis les [versions](https://github.com/bimproxy/bimproxy-mcp/releases/latest).
Détails, SmartScreen, Smart App Control et désinstallation : [docs/fr/install.md](install.md).
Les versions ne sont pas encore signées : [politique de signature](../security/code-signing.md) (en anglais).

Pour faire installer par un agent IA (Claude Code, par exemple), voir [For AI agents](../../README.md#for-ai-agents) dans le README en anglais.

## Démarrage rapide

1. Installez BIMproxy, redémarrez votre assistant, démarrez Revit et ouvrez une maquette.
2. Demandez : **« Liste les niveaux de ma maquette. »** La fenêtre BIMproxy dans Revit montre la demande.
3. Essayez ensuite « Donne-moi une vue d'ensemble de cette maquette » ou « Vérifie qu'aucune de mes feuilles n'a de titre manquant ».

## L'essentiel

- **Anonymisé par défaut.** Les noms de personnes, de projets, de clients et de fichiers sont remplacés par des alias avant de quitter Revit.
- **Vous validez les écritures.** Les changements importants demandent votre accord ; chaque écriture est annulable et journalisée.
- **100 % local.** Pas de télémétrie ni de réseau à l'exécution, sauf un avis de nouvelle version que vous activez.
- **190 outils**, dont 27 toujours listés ; les autres sont trouvés à la demande.
- **Annulation.** La fenêtre Revit affiche « N modif. » avec **Garder** et **Tout annuler**.

## Versions prises en charge

| | État |
|---|---|
| Revit 2027 | Compilé et testé |
| Revit 2024, 2025, 2026 | Compilé, non testé dans Revit |
| Windows | 10 et 11, par utilisateur, sans droits administrateur |
| Clients IA | Claude Desktop et Claude Code (testés) ; Codex, Antigravity, VS Code, Cursor, Gemini CLI (pas encore testés) : [docs/fr/clients.md](clients.md) |

## Architecture, contribuer, sécurité

Principe : [docs/contributing/architecture.md](../contributing/architecture.md) (en anglais). Contribuer : [.github/CONTRIBUTING.md](../../.github/CONTRIBUTING.md) (en anglais).
Signalements de sécurité : [.github/SECURITY.md](../../.github/SECURITY.md).

## Licence

[Apache-2.0](../../LICENSE), voir [NOTICE](../../NOTICE). Le nom « BIMproxy » : [docs/trademarks.md](../trademarks.md) (en anglais).
Autodesk et Revit sont des marques déposées ou des marques de commerce d'Autodesk, Inc. et/ou de ses filiales.
BIMproxy est un projet indépendant, non affilié à Autodesk, ni approuvé ou parrainé par Autodesk.
