# Installer BIMproxy

BIMproxy 0.3.1 s'installe par utilisateur, sans droits administrateur et sans accès réseau (installation et usage),
sauf l'avis de nouvelle version si vous l'activez (voir plus bas).
Tous les chemins ci-dessous installent exactement les mêmes fichiers.

Pris en charge : Windows 10/11, Autodesk Revit 2024 à 2027 (seules les versions présentes sur le PC sont installées).
**Testé sur Revit 2027 ; construit pour 2024–2026, non testé dans Revit.** Le module est compilé pour Revit 2024, 2025
et 2026 et installé pour elles, mais il n'a été exécuté que dans Revit 2027. Si vous utilisez une version plus ancienne,
travaillez sur une copie de votre projet et dites-nous ce que vous observez. Autodesk et Revit sont des marques
d'Autodesk, Inc. ; BIMproxy est un projet indépendant, non affilié à Autodesk (voir [TRADEMARKS.md](../TRADEMARKS.md),
en anglais).

## Télécharger et vérifier

Téléchargez depuis la page [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest) :

- `bimproxy-0.3.1-setup.exe` : l'installeur (recommandé, chemin 3 ci-dessous).
- `bimproxy-0.3.1-win-x64.zip` : les mêmes fichiers pour une installation manuelle (chemin 2).
- `SHA256SUMS.txt` : le SHA-256 attendu des deux fichiers.

Vérifiez le SHA-256 avant de lancer quoi que ce soit. Dans PowerShell, depuis le dossier de téléchargement :

```powershell
Get-FileHash .\bimproxy-0.3.1-setup.exe -Algorithm SHA256
```

La valeur doit être celle de `SHA256SUMS.txt`. Si elle diffère, ne lancez pas le fichier : téléchargez-le de nouveau.

**Cette version n'est pas encore signée.** Windows SmartScreen peut afficher « Windows a protégé votre ordinateur » ou
« éditeur inconnu » : cliquez sur **Informations complémentaires**, puis sur **Exécuter quand même**, après avoir vérifié
le SHA-256. Revit demande aussi une fois s'il faut charger le module (voir [Après l'installation](#après-linstallation)).
Ces deux avertissements sont normaux.

## Chemin 1 : installation par prompt (Claude Code)

1. Ouvrez le prompt d'installation publié sur bimproxy.com (en anglais : l'IA vous répond dans votre langue) et collez-le dans Claude Code.
   Ou donnez simplement à Claude Code le lien `https://github.com/bimproxy/bimproxy-mcp` en lui demandant d'installer
   BIMproxy : le README contient les mêmes étapes pour lui.
2. Claude Code vous explique ce qu'il va faire, télécharge le zip, **vérifie son SHA-256** par rapport à la valeur
   publiée (il s'arrête en cas de différence), l'extrait dans un dossier temporaire, lance `install.ps1`, affiche
   le résumé et supprime le dossier temporaire.
3. Il ne demande jamais de mot de passe, de clé ni de jeton.
4. Claude Desktop installé comme application Windows empaquetée (MSIX) exécute les commandes de son onglet Code dans un
   conteneur privé, où les fichiers écrits sous `%LOCALAPPDATA%` ne seraient pas une vraie installation : `install.ps1`
   le détecte, ne change rien et se termine avec le code 4. Lancez `bimproxy-<version>-setup.exe`, ou `install.ps1`
   depuis une fenêtre Windows PowerShell normale. Si une installation précédente a laissé une copie privée dans
   `%LOCALAPPDATA%\Packages\Claude_*\LocalCache`, l'installeur et le désinstalleur la renomment en
   `*.shadowed-<horodatage>` (sans jamais la supprimer), sinon Claude Desktop continuerait à démarrer l'ancien serveur.

## Chemin 2 : manuel (zip)

1. Téléchargez `bimproxy-<version>-win-x64.zip` et comparez son SHA-256 avec `SHA256SUMS.txt`
   (`Get-FileHash <fichier> -Algorithm SHA256`).
2. Extrayez-le, fermez Revit, quittez Claude Desktop.
3. Lancez `powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1`.

## Chemin 3 : installeur classique (`bimproxy-<version>-setup.exe`)

Un installeur par utilisateur, **pas encore signé** : Windows peut afficher « éditeur inconnu » (cliquez sur Informations
complémentaires, puis Exécuter quand même). Trois écrans calmes : accueil (ce qui sera installé, détecté sur ce PC), installation, terminé (quatre étapes suivantes, la dernière étant une première question à poser à Claude). Pas de page de dossier, de composants ni de licence : Apache-2.0 n'a pas besoin d'être acceptée, et `LICENSE` et `NOTICE` sont installés à côté du désinstalleur. Il suit la langue de Windows (français ou anglais) et le mode clair ou sombre. Il installe
exactement les mêmes fichiers en lançant le même `install.ps1` en arrière-plan ; si Revit est ouvert il affiche une ligne calme et un bouton Réessayer (fermez Revit, cliquez sur Réessayer ; Claude Desktop peut rester ouvert : le dernier écran propose **Redémarrer Claude**, et **Plus tard** ferme l'installeur), si aucun Revit pris en charge n'est trouvé ou en cas d'échec (voir `%LOCALAPPDATA%\BIMproxy\logs\install.log`), rien n'est installé. Si Revit est installé mais qu'aucun assistant IA (Claude Desktop, Claude Code) n'est trouvé, le module est installé et le dernier écran le dit calmement, avec le chemin du journal. Où il installe, volontairement sans page de dossier : `%APPDATA%\Autodesk\Revit\Addins\<année>\` (le seul endroit où Revit lit les modules utilisateur), `%LOCALAPPDATA%\BIMproxy\` (serveur et désinstalleur) et les entrées MCP de Claude Desktop et Claude Code (les seuls endroits que lisent les clients IA). Pas de droits administrateur.

- Désinstallation : Paramètres Windows > Applications > « BIMproxy » (éditeur « The BIMproxy Authors »). Elle lance
  `uninstall.ps1`. Une fenêtre dans le style de l'installeur, avec le choix **Supprimer aussi mon historique et mes réglages BIMproxy** (décoché : ils restent dans `%LOCALAPPDATA%\BIMproxy` pour une réinstallation), puis un écran de fin. Revit doit être fermé (Réessayer). Silencieux : `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES` (ajoutez `/DELETEDATA` pour supprimer aussi l'historique et les réglages).
- Il ne garde que `uninstall.ps1`, `install-lib.ps1`, `restart-claude.ps1`, les fichiers de licence, l'icône et son désinstalleur dans `%LOCALAPPDATA%\BIMproxy\setup\`.
- Mise à jour : lancez un setup plus récent ; il remplace la version précédente sur place (GUID AppId du setup :
  `11646AB5-67D4-48B7-BC68-729884B6554E`, à ne jamais changer).
- Installation silencieuse (DSI) : `bimproxy-<version>-setup.exe /VERYSILENT /SUPPRESSMSGBOXES` (ajoutez
  `/UPDATENOTICE=on` ou `off` ; sans lui le choix précédent est conservé, jamais choisi signifie désactivé).
- Avis de nouvelle version : l'écran d'accueil propose la case **Me prévenir quand une nouvelle version sort** (décochée
  par défaut ; aussi dans les réglages BIMproxy de Revit, section Mises à jour). Activé, le module demande à GitHub une
  fois par jour le numéro de la dernière version et le menu BIMproxy affiche **BIMproxy X est disponible**. Rien d'autre
  n'est envoyé et rien n'est téléchargé. La DSI peut le désactiver pour tous : `HKLM\SOFTWARE\Policies\BIMproxy`,
  `UpdateNotice` (DWORD) = `0`.

## Après l'installation

1. Redémarrez Claude Desktop (quittez-le complètement puis rouvrez-le).
2. Démarrez Revit. Il demande s'il faut charger le module BIMproxy, car cette version n'est pas encore signée :
   cliquez sur **Toujours charger**. Cette question n'est posée qu'une fois.
3. Ouvrez une maquette et demandez à votre assistant d'appeler `get_model_overview`. Travaillez sur une copie.
4. Un premier test : dans Claude, demandez « Liste les niveaux de ma maquette ».

## Dépannage

- **L'installeur s'arrête avec « Smart App Control est activé » (code 6).** Smart App Control bloque tout programme non
  signé, et cette version de BIMproxy n'est pas encore signée : elle s'installerait mais ne démarrerait jamais, donc
  l'installeur ne change rien et s'arrête. Options : attendre une version signée, ou désactiver Smart App Control dans
  Sécurité Windows (Contrôle des applications et du navigateur > Paramètres de Smart App Control). Le désactiver abaisse une protection de Windows : c'est votre choix. En mode évaluation,
  l'installation continue, mais BIMproxy sera bloqué si Windows l'active.
- **Windows SmartScreen bloque l'installeur.** L'installeur n'est pas encore signé. Vérifiez son SHA-256 avec
  `SHA256SUMS.txt`, puis cliquez sur **Informations complémentaires** et **Exécuter quand même**.
- **Le SHA-256 diffère de `SHA256SUMS.txt`.** Ne lancez pas le fichier. Téléchargez-le de nouveau depuis la page des
  versions ; s'il diffère toujours, ouvrez une issue.
- **Rien ne se passe quand vous interrogez Claude.** Revit doit être ouvert avec une maquette, et Claude Desktop doit avoir
  été quitté complètement puis rouvert après l'installation. Vérifiez que Claude liste un serveur `bimproxy` dans ses outils.
- **Revit affiche une question de sécurité au démarrage.** Normal : cliquez sur **Toujours charger** (une seule fois).
- **L'installeur se termine avec le code 5, ou dit qu'aucun assistant IA n'a été trouvé.** BIMproxy est installé dans Revit
  et fonctionne, mais ni Claude Desktop ni Claude Code n'a été trouvé pour le relier. Installez l'un des deux, puis
  relancez l'installeur.
- **La fenêtre se ferme avant que vous puissiez lire.** Avec clic droit > Exécuter avec PowerShell, la fenêtre attend la
  touche Entrée à la fin ; depuis un terminal, lisez le journal `%LOCALAPPDATA%\BIMproxy\logs\install.log`.
- **Revit est ouvert, ou un client IA utilise BIMproxy.** Fermez Revit, puis relancez l'installeur (code 2).
- **Revit 2024, 2025 ou 2026 affiche une erreur, ou le menu BIMproxy manque.** Ces versions sont compilées mais pas encore
  testées : ouvrez une issue avec votre version de Revit et le journal `%LOCALAPPDATA%\BIMproxy\logs`.
- **Toujours bloqué ?** Ouvrez une issue sur [GitHub](https://github.com/bimproxy/bimproxy-mcp/issues) avec les versions
  de BIMproxy, de Revit et de Windows. Ne joignez jamais une maquette de client.

## Ce que l'installation modifie

| Quoi | Où |
|---|---|
| Module Revit (par année trouvée) | `%APPDATA%\Autodesk\Revit\Addins\<année>\BIMproxy\` et `BIMproxy.addin` |
| Serveur MCP | `%LOCALAPPDATA%\BIMproxy\server\` |
| Claude Desktop | uniquement l'entrée `mcpServers.bimproxy` de `claude_desktop_config.json` (classique `%APPDATA%\Claude\` et application empaquetée `%LOCALAPPDATA%\Claude-Data\<id>\`) ; une sauvegarde `.bak-<date>` est écrite avant |
| Claude Code | serveur MCP `bimproxy` (portée utilisateur), si la commande `claude` est disponible |
| Journal d'installation | `%LOCALAPPDATA%\BIMproxy\logs\install.log` |

Les années Revit sont détectées via `C:\Program Files\Autodesk\Revit <année>\Revit.exe` ou un dossier add-ins
existant. Avant de modifier `claude_desktop_config.json`, une copie `.bak-<date>` est écrite à côté (les 3 plus récentes sont gardées) ; un fichier invalide ou un `mcpServers` qui n'est pas un objet reste intact. Options : `-NoClaudeDesktop`, `-NoClaudeCode`, `-NoPause` (n'attend jamais une touche). Codes de sortie : 0 terminé, 2 Revit est
ouvert, 3 aucun Revit pris en charge, 4 refusé dans une application empaquetée, 5 installé dans Revit mais aucun client IA (Claude Desktop, Claude Code) trouvé pour le relier, 6 Smart App Control est activé et bloque cette version non signée (rien n'est modifié), 1 autre erreur. Relancez le script pour mettre à jour.

## Où sont vos données

Réglages, alias, dictionnaire de confidentialité et journal d'audit sont à côté du serveur, dans
`%LOCALAPPDATA%\BIMproxy\`, et ne sont jamais touchés par l'installation ou la mise à jour.

## Désinstallation

Si vous avez utilisé l'installeur : Paramètres Windows > Applications > « BIMproxy » > Désinstaller (voir le chemin 3).
Sinon, ou depuis le zip : `powershell -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1` (depuis le zip ou une copie) supprime les
dossiers et manifestes du module, le dossier du serveur et les entrées MCP `bimproxy` (avec sauvegarde). Vos
données sont conservées ; ajoutez `-RemoveUserData` pour les supprimer aussi : le dossier de données, les copies
privées et dossiers `*.shadowed-*` d'un Claude Desktop empaqueté, les données de l'ancien nom du produit et les
sauvegardes `claude_desktop_config.json.bak-*`. Si `mcpServers` est vide après le retrait de l'entrée, il est retiré lui
aussi, et un fichier de configuration de Claude qui ne contenait que BIMproxy est supprimé (une sauvegarde est écrite avant).
