# Installer BIMproxy

BIMproxy 0.4.1 s'installe par utilisateur, sans droits administrateur. Il n'utilise pas le réseau à l'exécution, sauf
l'avis de nouvelle version si vous l'activez. Seule l'installation en une commande télécharge quelque chose : les fichiers
de la version. Tous les chemins installent les mêmes fichiers.

Pris en charge : Windows 10/11 et Autodesk Revit 2024 à 2027 (seules les versions présentes sur le PC sont installées).
**Testé sur Revit 2027 ; construit pour 2024–2026, non testé dans Revit.** Le module est installé pour Revit 2024, 2025 et
2026 mais n'a été exécuté que dans Revit 2027. Avec une version plus ancienne, travaillez sur une copie de votre projet et
dites-nous ce que vous observez. Autodesk et Revit sont des marques d'Autodesk, Inc. ; BIMproxy est un projet indépendant,
non affilié à Autodesk (voir [trademarks.md](../trademarks.md), en anglais).

| Choisir | Si vous voulez | Section |
|---|---|---|
| Une commande | le plus rapide, depuis Windows PowerShell | [Une commande](#une-commande) |
| Programme d'installation | un installeur classique avec une fenêtre | [Programme d'installation](#programme-dinstallation) |
| Un agent IA | que Claude Code ou un autre agent installe | [Demander à un agent IA](#demander-à-un-agent-ia) |
| Zip | lire et lancer les scripts vous-même | [Zip](#zip) |

Assistants que l'on peut connecter, et comment le faire à la main : [clients.md](clients.md).

## Télécharger et vérifier

Les versions sont sur la page [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest) :

- `bimproxy-0.4.1-setup.exe` : le programme d'installation.
- `bimproxy-0.4.1-win-x64.zip` : les mêmes fichiers, pour une installation manuelle.
- `get.ps1` : l'installation en une commande.
- `SHA256SUMS.txt` : le SHA-256 attendu de ces fichiers.

Vérifiez le SHA-256 avant de lancer quoi que ce soit, depuis le dossier de téléchargement :

```powershell
Get-FileHash .\bimproxy-0.4.1-setup.exe -Algorithm SHA256
```

Il doit être celui de `SHA256SUMS.txt`. S'il diffère, ne lancez pas le fichier : téléchargez-le de nouveau.

**Cette version n'est pas encore signée.** Windows SmartScreen peut afficher « Windows a protégé votre ordinateur » ou
« éditeur inconnu » : cliquez sur **Informations complémentaires**, puis sur **Exécuter quand même**, une fois le SHA-256
vérifié. Revit demande aussi une fois s'il faut charger le module (voir [Après l'installation](#après-linstallation)).
Ces deux avertissements sont normaux.

## Une commande

Dans une fenêtre Windows PowerShell normale (pas le terminal d'une application isolée comme Claude Desktop), Revit fermé :

```powershell
irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1 | iex
```

1. `get.ps1` est un fichier de la version publiée : ce qui s'exécute est la copie publiée avec la dernière version, jamais
   le fichier actuel du dépôt. Ouvrez l'adresse dans un navigateur pour le lire avant.
2. Il s'arrête avec le code 4 dans une application isolée et 6 quand Smart App Control est activé, comme `install.ps1`,
   avant de rien télécharger.
3. Il télécharge le zip et `SHA256SUMS.txt` avec `Invoke-WebRequest` dans un nouveau dossier temporaire, **vérifie le
   SHA-256** du zip et s'arrête s'il diffère (code 7, rien n'est installé).
4. Il extrait le zip et lance `install.ps1 -Client all` : chaque assistant détecté est connecté. L'avis de nouvelle version
   reste désactivé sauf si vous ajoutez `-UpdateNotice on`
   (`& ([scriptblock]::Create((irm https://github.com/bimproxy/bimproxy-mcp/releases/latest/download/get.ps1))) -UpdateNotice on` ;
   `-Client <ids>` fonctionne de la même façon). Il affiche le résumé et supprime le dossier temporaire. Le code de sortie
   est celui d'`install.ps1`.

Il évite la marque « téléchargé depuis Internet » : `Invoke-WebRequest` n'en pose pas, et `install.ps1` la retire de chaque
fichier installé de toute façon, donc Revit 2024 charge le module et SmartScreen ne signale pas le serveur. Il n'évite pas
la question « Toujours charger » de Revit, qui vient du module non signé. Smart App Control, s'il est activé, bloque
BIMproxy (pas encore signé) même sans la marque Internet : l'installeur s'arrête (code 6) avant de rien modifier.

## Demander à un agent IA

1. Collez ceci dans Claude Code ou tout agent IA doté d'un terminal :
   `Install BIMproxy, the Revit MCP server, from https://github.com/bimproxy/bimproxy-mcp, following its steps for AI agents.`
   Le README en anglais contient les étapes ([For AI agents](../../README.md#for-ai-agents)). Ou collez le fichier
   `install-prompt.md` publié avec la version (en anglais : l'IA vous répond dans votre langue) : les mêmes étapes, avec
   le SHA-256 du zip fixé.
2. L'agent vous explique ce qu'il va faire, télécharge le zip, **vérifie son SHA-256** par rapport à la valeur publiée (il
   s'arrête en cas de différence), l'extrait dans un dossier temporaire, lit `install.ps1`, lance
   `install.ps1 -ListClients`, et vous demande quels assistants détectés connecter et s'il faut activer l'avis de nouvelle
   version. Puis il lance `install.ps1 -Client <ids> -UpdateNotice on|off`, affiche le résumé et supprime le dossier
   temporaire.
3. Il ne demande jamais de mot de passe, de clé ni de jeton.
4. Claude Desktop installé comme application Windows empaquetée (MSIX) exécute les commandes de son onglet Code dans un
   conteneur privé, où les fichiers écrits sous `%LOCALAPPDATA%` ne seraient pas une vraie installation. `install.ps1` le
   détecte, ne change rien et se termine avec le code 4 : lancez `bimproxy-<version>-setup.exe`, ou `install.ps1` depuis
   une fenêtre Windows PowerShell normale. Si une installation précédente a laissé une copie privée dans
   `%LOCALAPPDATA%\Packages\Claude_*\LocalCache`, l'installeur et le désinstalleur la renomment en
   `*.shadowed-<horodatage>` (sans jamais la supprimer) ; sinon Claude Desktop continuerait à démarrer l'ancien serveur.

## Zip

1. Téléchargez `bimproxy-0.4.1-win-x64.zip` et comparez son SHA-256 avec `SHA256SUMS.txt`
   (`Get-FileHash <fichier> -Algorithm SHA256`).
2. Extrayez-le, fermez Revit, quittez Claude Desktop.
3. Listez les assistants détectés, puis connectez ceux que vous choisissez :
   `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -ListClients`, puis
   `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Client <ids>` (`-Client all`, `-Client none` ;
   `-WhatIf` ne change rien). Sans `-Client`, Claude Desktop et Claude Code sont connectés quand ils sont trouvés.
   Détails : [clients.md](clients.md).

## Programme d'installation

`bimproxy-<version>-setup.exe` est un installeur par utilisateur, **pas encore signé** : Windows peut afficher « éditeur
inconnu » (cliquez sur Informations complémentaires, puis Exécuter quand même). Il lance le même `install.ps1`, en arrière-plan,
et installe exactement les mêmes fichiers.

- **Écrans.** Trois écrans calmes : accueil (ce qui sera installé, détecté sur ce PC), installation, terminé (quatre étapes
  suivantes, la dernière étant une première question à poser à Claude). Pas de page de dossier, de composants ni de
  licence : Apache-2.0 n'a pas besoin d'être acceptée, et `LICENSE` et `NOTICE` sont installés à côté du désinstalleur. Il
  suit la langue de Windows (français ou anglais) et le mode clair ou sombre.
- **Où il installe**, volontairement sans page de dossier : `%APPDATA%\Autodesk\Revit\Addins\<année>\` (le seul endroit où
  Revit lit les modules utilisateur), `%LOCALAPPDATA%\BIMproxy\` (serveur et désinstalleur) et les entrées MCP de Claude
  Desktop et Claude Code (les seuls endroits que lisent les clients IA). Pas de droits administrateur.
- **Si Revit est ouvert**, il affiche une ligne et un bouton Réessayer : fermez Revit, cliquez sur Réessayer. Claude
  Desktop peut rester ouvert : le dernier écran propose un bouton de redémarrage des assistants de bureau reliés et ouverts
  (Claude Desktop, Antigravity, VS Code, Cursor ; les éditeurs reçoivent une fermeture normale et ne sont jamais fermés de
  force), et **Plus tard** ferme l'installeur.
- **Si aucun Revit pris en charge n'est trouvé, ou en cas d'échec**, rien n'est installé (voir
  `%LOCALAPPDATA%\BIMproxy\logs\install.log`).
- **Si aucun assistant IA (Claude Desktop, Claude Code) n'est trouvé**, le module est installé et le dernier écran le dit
  calmement, avec le chemin du journal.
- **Désinstallation :** Paramètres Windows > Applications > « BIMproxy » (éditeur « The BIMproxy Authors »). Une fenêtre
  dans le style de l'installeur, avec le choix **Supprimer aussi mon historique et mes réglages BIMproxy** (décoché : ils
  restent dans `%LOCALAPPDATA%\BIMproxy` pour une réinstallation), puis un écran de fin. Elle lance `uninstall.ps1` ; Revit
  doit être fermé (Réessayer). Silencieux : `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES` (ajoutez `/DELETEDATA` pour
  supprimer aussi l'historique et les réglages).
- **Il garde** seulement `uninstall.ps1`, `install-lib.ps1`, `restart-claude.ps1`, `restart-apps.ps1`, les fichiers de
  licence, l'icône et son désinstalleur dans `%LOCALAPPDATA%\BIMproxy\setup\`.
- **Mise à jour :** lancez un installeur plus récent ; il remplace la version précédente sur place (le GUID AppId est
  `11646AB5-67D4-48B7-BC68-729884B6554E`, à ne jamais changer).
- **Installation silencieuse (DSI) :** `bimproxy-<version>-setup.exe /VERYSILENT /SUPPRESSMSGBOXES`. Ajoutez
  `/UPDATENOTICE=on` ou `off` ; sans lui le choix précédent est conservé, et jamais choisi signifie désactivé.
- **Avis de nouvelle version :** l'écran d'accueil propose la case **Me prévenir quand une nouvelle version sort** (décochée
  par défaut ; aussi dans les réglages BIMproxy de Revit, section Mises à jour). Activé, le module demande à GitHub une fois
  par jour le numéro de la dernière version et le menu BIMproxy affiche **BIMproxy X est disponible**. Rien d'autre n'est
  envoyé et rien n'est téléchargé. La DSI peut le désactiver pour tous : `HKLM\SOFTWARE\Policies\BIMproxy`, `UpdateNotice`
  (DWORD) = `0`. Voir [adr/0029-update-notice.md](../adr/0029-update-notice.md) (en anglais).

## Après l'installation

1. Redémarrez les assistants connectés (pour Claude Desktop, quittez-le complètement puis rouvrez-le).
2. Démarrez Revit. Il demande s'il faut charger le module BIMproxy, car cette version n'est pas encore signée : cliquez sur
   **Toujours charger**. Cette question n'est posée qu'une fois.
3. Ouvrez une maquette et demandez à votre assistant d'appeler `get_model_overview`. Travaillez sur une copie.
4. Un premier test : demandez « Liste les niveaux de ma maquette ».
5. Une carte dans Revit attend votre clic avant que l'IA supprime des éléments existants ou lance un script (« Approuver
   dans Revit », dans Réglages, « Votre autorisation » ; activé sur les nouvelles installations). Une mise à jour garde vos
   réglages. Voir
   [Limites](limits.md#autorisation-dans-revit).

## Dépannage

- **« Smart App Control est activé » (code 6).** Smart App Control bloque tout programme non signé, et cette version n'est
  pas encore signée : elle s'installerait mais ne démarrerait jamais, donc l'installeur ne change rien et s'arrête.
  Attendez une version signée, ou désactivez Smart App Control dans Sécurité Windows (Contrôle des applications et du
  navigateur > Paramètres de Smart App Control). Cela abaisse une protection de Windows : c'est votre choix. En mode
  évaluation, l'installation continue, mais BIMproxy sera bloqué si Windows active Smart App Control.
- **SmartScreen bloque l'installeur.** Il n'est pas encore signé. Vérifiez son SHA-256 avec `SHA256SUMS.txt`, puis cliquez
  sur **Informations complémentaires** et **Exécuter quand même**.
- **Le SHA-256 diffère de `SHA256SUMS.txt`.** Ne lancez pas le fichier. Téléchargez-le de nouveau ; s'il diffère toujours,
  ouvrez une issue.
- **Rien ne se passe quand vous interrogez Claude.** Revit doit être ouvert avec une maquette, et Claude Desktop doit avoir
  été quitté complètement puis rouvert après l'installation. Vérifiez que Claude liste un serveur `bimproxy` dans ses outils.
- **Revit affiche une question de sécurité au démarrage.** Normal : cliquez sur **Toujours charger** (une seule fois).
- **Code 5, ou « aucun assistant IA trouvé ».** BIMproxy est installé dans Revit et fonctionne, mais ni Claude Desktop ni
  Claude Code n'a été trouvé pour le relier. Installez l'un des deux, puis relancez l'installeur.
- **La fenêtre se ferme avant que vous puissiez lire.** Avec clic droit > Exécuter avec PowerShell, la fenêtre attend la
  touche Entrée à la fin ; depuis un terminal, lisez `%LOCALAPPDATA%\BIMproxy\logs\install.log`.
- **Revit est ouvert, ou un client IA utilise BIMproxy (code 2).** Fermez Revit, puis relancez l'installeur.
- **Revit 2024, 2025 ou 2026 affiche une erreur, ou le menu BIMproxy manque.** Ces versions sont compilées mais pas encore
  testées : ouvrez une issue avec votre version de Revit et les journaux de `%LOCALAPPDATA%\BIMproxy\logs`.
- **Toujours bloqué ?** Ouvrez une issue sur [GitHub](https://github.com/bimproxy/bimproxy-mcp/issues) avec les versions de
  BIMproxy, de Revit et de Windows. Ne joignez jamais une maquette de client.

## Ce que l'installation modifie

| Quoi | Où |
|---|---|
| Module Revit (par année trouvée) | `%APPDATA%\Autodesk\Revit\Addins\<année>\BIMproxy\` et `BIMproxy.addin` |
| Serveur MCP | `%LOCALAPPDATA%\BIMproxy\server\` |
| Claude Desktop | uniquement l'entrée `mcpServers.bimproxy` de `claude_desktop_config.json` (classique `%APPDATA%\Claude\` et application empaquetée `%LOCALAPPDATA%\Claude-Data\<id>\`) ; une sauvegarde `.bak-<date>` est écrite avant |
| Claude Code | serveur MCP `bimproxy` (portée utilisateur), si la commande `claude` est disponible |
| Autres assistants (seulement avec `-Client`) | l'entrée `bimproxy` du fichier de configuration de Codex, Antigravity, VS Code, Cursor ou Gemini CLI, listés dans [clients.md](clients.md) ; sauvegarde `<fichier>.bimproxy-<horodatage>.bak` avant |
| Journal d'installation | `%LOCALAPPDATA%\BIMproxy\logs\install.log` |

Les années Revit sont détectées via `C:\Program Files\Autodesk\Revit <année>\Revit.exe` ou un dossier add-ins existant.
Avant de modifier `claude_desktop_config.json`, une copie `.bak-<date>` est écrite à côté (les 3 plus récentes sont
gardées) ; un fichier invalide, ou un `mcpServers` qui n'est pas un objet, reste intact. Options : `-NoClaudeDesktop`,
`-NoClaudeCode` ; `-NoPause` n'attend jamais une touche. Relancez le script pour mettre à jour.

Codes de sortie : 0 terminé, 1 autre erreur, 2 Revit est ouvert, 3 aucun Revit pris en charge, 4 refusé dans une
application empaquetée, 5 installé dans Revit mais aucun client IA (Claude Desktop, Claude Code) trouvé pour le relier,
6 Smart App Control est activé et bloque cette version non signée (rien n'est modifié).

## Où sont vos données

Réglages, alias, dictionnaire de confidentialité et journal d'audit sont à côté du serveur, dans
`%LOCALAPPDATA%\BIMproxy\`. L'installation et la mise à jour n'y touchent jamais.

## Désinstallation

Depuis l'installeur : Paramètres Windows > Applications > « BIMproxy » > Désinstaller (voir
[Programme d'installation](#programme-dinstallation)). Sinon, ou depuis le zip :
`powershell -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1` (depuis le zip, ou une copie). Il supprime les dossiers
et manifestes du module, le dossier du serveur et l'entrée MCP `bimproxy` de chaque assistant (avec sauvegarde).

Vos données sont conservées. Ajoutez `-RemoveUserData` pour les supprimer aussi : le dossier de données, les copies privées
et dossiers `*.shadowed-*` d'un Claude Desktop empaqueté, les données de l'ancien nom du produit et les sauvegardes
`claude_desktop_config.json.bak-*`, ainsi que les sauvegardes `<fichier>.bimproxy-*.bak` écrites par l'installation à côté
de la configuration de chaque assistant, et rien d'autre. Si `mcpServers` est vide après le retrait de l'entrée, il est
retiré lui aussi, et un fichier de configuration de Claude qui ne contenait que BIMproxy est supprimé (une sauvegarde est
écrite avant).
