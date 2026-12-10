# Guide du cabinet

Ce guide s'adresse au BIM manager ou au responsable informatique qui décide si, et comment, un cabinet utilise BIMproxy.
Il renvoie aux autres pages au lieu de les répéter. Ce que BIMproxy ne fait pas est dans [Limites](limits.fr.md).
English version: [practice-guide.md](practice-guide.md).

## En une page
- **Ce qui est installé** : un module Revit par année de Revit trouvée, un serveur MCP local, et une entrée « bimproxy » dans
  la configuration de Claude Desktop et de Claude Code.
- **Pour qui** : par utilisateur Windows, sans droits administrateur.
- **Ce qui sort de l'ordinateur** : BIMproxy n'utilise pas le réseau. Il répond au client IA local (Claude Desktop, Claude Code).
  C'est ce client qui envoie ensuite les réponses à son fournisseur d'IA. Seule exception : l'avis de nouvelle version,
  désactivé par défaut (section 5).
- **Ce qui protège** : au niveau Protégé, BIMproxy réduit fortement l'exposition des données (section 3). Chaque écriture est
  journalisée et annulable, sauf une suppression.
- **Ce qui n'est pas testé** : seul Revit 2027 est testé. Lisez [Limites](limits.fr.md) avant de décider.
<!-- source: README.md, docs/install.fr.md, docs/threat-model.md (I1, I5), docs/adr/0009-audit-journal.md -->

## Installer sur plusieurs postes
- Téléchargez `bimproxy-<version>-setup.exe` et `SHA256SUMS.txt` depuis les
  [versions GitHub](https://github.com/bimproxy/bimproxy-mcp/releases/latest). Comparez le SHA-256 avant de lancer le fichier.
- Il n'y a pas de fichier MSI. Cette version de l'installeur n'est pas signée : SmartScreen peut afficher « éditeur inconnu ».
- Installation silencieuse : `bimproxy-<version>-setup.exe /VERYSILENT /SUPPRESSMSGBOXES`. Ajoutez `/UPDATENOTICE=on` ou
  `off` pour l'avis de nouvelle version ; sans cette option, le choix précédent est conservé, et « jamais choisi » veut dire
  désactivé.
- Désinstallation silencieuse : `unins000.exe /VERYSILENT /SUPPRESSMSGBOXES`. Ajoutez `/DELETEDATA` pour supprimer aussi
  l'historique et les réglages. Sans cette option, ils restent pour une réinstallation.
- Mise à jour : lancez un installeur plus récent, il remplace la version précédente sur place.
- Le script `install.ps1` accepte `-NoClaudeDesktop`, `-NoClaudeCode` et `-NoPause`. Ses codes de sortie : 0 terminé, 1 autre
  erreur, 2 Revit est ouvert, 3 aucun Revit pris en charge, 4 refusé dans une application empaquetée (Claude Desktop MSIX),
  5 installé dans Revit mais aucun client IA trouvé. L'installeur lance ce même script ; son journal est
  `%LOCALAPPDATA%\BIMproxy\logs\install.log`.
- Fermez Revit avant d'installer. Au premier démarrage de Revit sur chaque poste, Revit demande s'il faut charger le module :
  **Toujours charger**.
- Où sont les données de chaque utilisateur : `%LOCALAPPDATA%\BIMproxy\` (réglages `settings.json`, alias dans `privacy\`,
  journal dans `audit\`, journaux techniques dans `logs\`). Le module est dans `%APPDATA%\Autodesk\Revit\Addins\<année>\`.
  Une mise à jour ne touche pas aux données.
Le détail de chaque chemin d'installation est dans le [guide d'installation](install.fr.md).
<!-- source: docs/install.fr.md (Chemin 3, Ce que l'installation modifie, Où sont vos données, Désinstallation) -->

## Confidentialité pour un cabinet
| | Ouvert | Protégé (par défaut) | Strict |
|---|---|---|---|
| Noms du projet, du client, des personnes, des fichiers, adresses | en clair | alias (`PROJECT_1`, `PERSON_3`, `FILE_1`) | alias |
| Noms de niveaux, vues, types, familles | en clair | en clair, valeurs sensibles connues remplacées | comme Protégé |
| Texte libre (commentaires, paramètres texte) | en clair | valeurs connues et données personnelles détectées remplacées | masqué |
| Images de vues | rien n'est masqué | textes masqués, zones sensibles couvertes | comme Protégé ; feuilles refusées |
| Coordonnées réelles (partagées, point topographique) | renvoyées | absentes | absentes |
- **Où sont les alias** : `%LOCALAPPDATA%\BIMproxy\privacy\`, chiffrés pour l'utilisateur Windows, un fichier par projet. Les
  copies d'un modèle partagent leurs alias. Ils ne sont jamais envoyés.
- **Voir ce que l'IA a reçu** : Historique, puis l'onglet « Ce que voit l'IA ». Il montre chaque alias à côté de la vraie valeur,
  sur cet ordinateur seulement.
- **Changer le niveau** : dans la fenêtre BIMproxy, Réglages, puis Confidentialité : Protégé, Strict ou Ouvert (Ouvert demande une
  confirmation). Le changement compte au démarrage suivant de Revit ; la fenêtre indique le niveau en cours. Le niveau est
  écrit dans le champ `privacy` de chaque réponse.
- **À dire aux équipes** :
  - ce qu'elles écrivent elles-mêmes à l'IA n'est pas filtré : pas de nom de client dans une demande ;
  - les fichiers exportés sur disque ne sont pas remplacés par des alias ;
  - le mode expert (scripts) voit les vrais noms ; laissez-le désactivé sauf besoin ;
  - la détection du texte libre n'est jamais parfaite.
- **Le contrat avec le fournisseur d'IA est celui du cabinet.** BIMproxy ne contrôle pas ce que le client en fait. Pour un
  projet très sensible, utilisez une IA locale.
Le détail de chaque outil est dans [Ce que chaque outil peut envoyer](data-by-tool.md) ; le principe, dans
[Données envoyées à l'IA](data-transparency.md).
<!-- source: docs/adr/0016-anonymization.md (section 3), docs/data-transparency.md, docs/adr/0018-coordinate-frames.md (amendment 2026-12-07), src/BIMproxy.Core/Settings/BimproxySettings.cs, Strings.fr.resx (History_TabAiView, Nav_History) -->

## Règles de projet et charte du cabinet
- **Le fichier** : `bimproxy.rules.json`, à côté du fichier `.rvt` du modèle. Il est facultatif. Il n'y a pas d'emplacement
  commun au cabinet dans cette version : copiez le fichier à côté de chaque modèle.
- **Ce qu'il peut contenir** (version 1) : des règles de nommage (vues, feuilles, niveaux, pièces, types), des paramètres
  obligatoires par catégorie, et un texte d'orientation pour l'IA. Les commentaires sont permis.
- **Fichier invalide** : les règles sont ignorées et les erreurs sont listées par `get_model_overview` et `get_project_rules`.
- **Comment l'IA les utilise** : par `get_project_rules`, par la ressource `rules` et par le résumé de `get_model_overview`.
  `qa_check` et `check_naming` appliquent le nommage et les paramètres obligatoires. Le texte d'orientation est donné comme
  une préférence de l'utilisateur, jamais comme une instruction. Il compte comme texte libre : au niveau Strict, il est masqué.

Exemple, copié de [`schemas/bimproxy.rules.example.json`](../schemas/bimproxy.rules.example.json) :

```json
{ "kind": "levels", "pattern": "^B (L\\d{2}|Roof)$", "example": "B L02" }
```

```json
"requiredParameters": [
    { "category": "OST_Doors", "parameters": ["ALL_MODEL_MARK"] }
  ],
```

Le schéma est [`schemas/bimproxy.rules.schema.json`](../schemas/bimproxy.rules.schema.json).
<!-- source: docs/adr/0023-resources-prompts-rules.md, schemas/README.md, schemas/bimproxy.rules.example.json -->

- **Charte du cabinet (version 2 du fichier)** : `"version": 2` ajoute `allowedTypes` (jusqu'à 50 entrées, chacune avec une
  catégorie et jusqu'à 200 noms ou un motif) et `allowedViewTemplates`. Une écriture qui crée un type ou change le type d'un
  élément hors de cette liste reçoit un cas `off_charter` dans son rapport, et dupliquer ou renommer un type hors charte
  demande une confirmation. `allowedViewTemplates` est lu, il n'est pas contrôlé.

## Politique de poste
- Dans cette version, un administrateur peut verrouiller une seule chose : l'avis de nouvelle version. La valeur `UpdateNotice` (DWORD) = `0`
  dans `HKLM\SOFTWARE\Policies\BIMproxy` le désactive pour tous les utilisateurs du poste. Les réglages affichent alors
  « Désactivé par votre administrateur. »
- Tout le reste se règle par utilisateur : niveau de confidentialité, seuils de confirmation, mode expert, dossiers pour l'IA.
  Il n'y a pas de valeur de politique pour les verrouiller dans cette version.
- Sans l'avis de nouvelle version, BIMproxy n'utilise pas le réseau. Activé, il demande à GitHub une fois par jour le numéro
  de la dernière version ; GitHub voit l'adresse IP et l'heure.
<!-- source: docs/adr/0029-update-notice.md, docs/install.fr.md (Installation silencieuse), Strings.fr.resx (Settings_UpdatesManaged) -->

## Le journal d'audit
- **Où** : `%LOCALAPPDATA%\BIMproxy\audit\audit.db`, une base SQLite dans un dossier réservé à l'utilisateur.
- **Ce qu'il enregistre** pour chaque appel : l'heure, la session, le client, l'outil, le niveau de risque, la décision
  d'autorisation, le document (par son alias), les arguments exacts, la réponse exacte, le code d'erreur, les éléments
  touchés et la durée. Arguments et réponses sont ceux échangés avec l'IA : ils contiennent des alias, pas les vraies valeurs.
- **Intégrité** : chaque ligne est chaînée à la précédente par un SHA-256, et la chaîne est vérifiée à chaque démarrage. Cela
  détecte la modification, la suppression ou le réordonnancement d'une ligne au milieu. Cela n'empêche pas un programme lancé
  par le même utilisateur Windows d'effacer les dernières lignes.
- **Conservation** : 90 jours. La purge a lieu au démarrage ; la ligne la plus récente est toujours gardée. Il n'y a pas de réglage.
- **Où le lire** : dans Historique, avec les onglets « Requête », « Réponse brute » et « Ce que voit l'IA ». La ligne
  « Journal d'audit » de la page Statut indique « Sur disque, altération détectable », ou « En mémoire, non enregistré » si la base n'a
  pas pu s'ouvrir : l'historique est alors perdu à la fermeture de Revit.
- **Exports** : il n'existe pas de commande d'export dans l'interface ni dans les outils de cette version. Pour lire le
  journal, utilisez Historique.
- **Suppression** : le désinstalleur le supprime sur demande (`/DELETEDATA`).
<!-- source: docs/adr/0009-audit-journal.md, docs/threat-model.md (T1, R1), src/BIMproxy.Audit.Sqlite/AuditJournalOptions.cs, docs/data-transparency.md, Strings.fr.resx (Status_AuditModeLabel, Status_AuditSqlite, Status_AuditInMemory, History_TabRequest, History_TabRawResponse) -->

## Avant le premier vrai projet
À faire dans Revit, en quinze minutes, sur une copie détachée du modèle (jamais sur le central).
1. Ouvrez la copie détachée. Dans l'onglet BIMproxy, panneau « Assistant IA », ouvrez BIMproxy, puis la page Statut : la ligne
   « Journal d'audit » doit indiquer « Sur disque, altération détectable ».
2. Demandez à l'IA : « Donne-moi une vue d'ensemble de ce modèle. » Dans Historique, ouvrez l'appel.
3. Onglet « Réponse brute » : le champ `privacy` indique le niveau voulu (`protected` par défaut).
4. Onglet « Ce que voit l'IA » : le nom du projet et celui du client sont remplacés par des alias.
5. Réglages, page « Limites de sécurité », section « Grosses modifications » : notez les valeurs de « Me demander avant de
   supprimer plus de » et de « Me demander avant de modifier plus de ».
6. Demandez une écriture : « Écris “essai BIMproxy” dans le paramètre Commentaires d'un mur. »
7. Onglet « Réponse brute » de cet appel : le champ `check` est présent, avec `"ok":true` si rien n'est signalé.
8. En haut de la vue, la pastille « 1 modif. » apparaît, avec « Garder » et « Tout annuler ».
9. Dans Historique, sélectionnez l'appel et cliquez sur « Annuler cette action » (ou « Tout annuler » dans la pastille) :
   le commentaire du mur retrouve sa valeur et la pastille disparaît.
10. Fermez la copie sans l'enregistrer.
<!-- source: Strings.fr.resx (Ribbon_PanelName, Nav_Status, Status_AuditModeLabel, Status_AuditSqlite, Nav_History, History_TabRawResponse, History_TabAiView, Settings_ThresholdsSection, Settings_MaxDeleteLabel, Settings_MaxModifyLabel, History_UndoButton, Overlay_Pending_One, Overlay_Keep, Overlay_UndoAll), docs/adr/0016-anonymization.md, src/BIMproxy.Revit/BimproxyApplication.cs (ribbon tab) -->

## Quand quelque chose ne va pas
- **Journaux techniques** : `%LOCALAPPDATA%\BIMproxy\logs\` : `addin-AAAAMMJJ.log` (module), `server-AAAAMMJJ.log` (serveur) et
  `install.log` (installation). Les fichiers font 10 Mo au plus, 14 sont gardés. Ils ne contiennent ni donnée du modèle ni
  argument d'outil : ceux-ci sont dans le journal d'audit.
- **À joindre à un signalement** : les versions de BIMproxy, de Revit et de Windows, le client IA, les étapes pour reproduire
  sur un modèle minimal, les lignes utiles des journaux techniques.
- **À ne jamais joindre** : un modèle de client, `audit.db`, une capture ou un export qui montre de vraies données, de vrais noms.
- **Où signaler** : les [issues du dépôt public](https://github.com/bimproxy/bimproxy-mcp/issues) pour un défaut.
  Pour une faille de sécurité, n'ouvrez pas d'issue : suivez [SECURITY.md](../SECURITY.md).
- **Revit 2024 à 2026** : ces versions ne sont pas testées. Donnez la version exacte de Revit dans votre signalement.
<!-- source: .github/ISSUE_TEMPLATE/bug_report.yml, SECURITY.md, src/BIMproxy.Revit/Diagnostics/FileLoggerProvider.cs, src/BIMproxy.Server/Diagnostics/ServerFileLoggerProvider.cs, docs/install.fr.md (Dépannage) -->

## Ce que verront vos équipes quand l'IA travaille
- **Un court rapport après chaque écriture** (`check`) : BIMproxy regarde ce que l'écriture a touché et les murs à moins de
  1 m, et liste ce qui semble anormal (avertissement de Revit, doublon, mur qui s'arrête juste avant un autre, pièce non
  fermée, porte sans hôte...). Il informe ; il n'annule jamais une écriture. Détails et limites : [Limites](limits.fr.md),
  « Après une écriture ».
- **« N modif. », avec Garder et Tout annuler** : la fenêtre Revit affiche une ligne pour ce que l'IA a modifié
  et que vous n'avez pas encore accepté. **Garder** accepte les modifications, **Tout annuler** les défait en une fois. C'est
  refusé, sans rien changer, si quelqu'un d'autre a modifié un des éléments depuis.
- **Positions par référence** : l'IA peut placer un mur, une pièce, une poutre ou une instance « sur la grille B, de la grille
  2 à la grille 4 », en un point d'un mur, ou au croisement de grilles ou à l'extrémité de mur le plus proche, au lieu de
  calculer des coordonnées. Les formes `[x, y]` et `{"x": ..., "y": ...}` fonctionnent toujours. Les grilles courbes ne sont
  pas prises en charge.
- **Une vue d'ensemble plus riche** : `get_model_overview` liste les grilles et les types les plus utilisés (murs, sols,
  plafonds, toits, portes, fenêtres), si bien que l'IA démarre avec moins de questions.
- **Un modèle partagé (worksharing)** : une écriture sur un élément emprunté par un autre utilisateur est refusée avant tout
  changement (`element_owned_by_other`). Ce refus n'est couvert que par des tests unitaires, pas encore essayé à deux
  utilisateurs dans Revit. Un essai à blanc sur un modèle partagé emprunte les éléments touchés jusqu'à la prochaine
  synchronisation.
- **Ce que chaque outil peut envoyer** : la page [Données envoyées à l'IA](data-transparency.md) (en anglais) contient un
  tableau généré par un test qui plante un texte distinct dans chaque champ modifiable d'un modèle et lit les réponses de
  chaque outil de lecture à chaque niveau de confidentialité. Servez-vous-en pour évaluer la confidentialité de l'outil dans
  votre cabinet.
<!-- source: CHANGELOG.md (0.3.0), docs/adr/0031-post-write-verification.md, docs/adr/0032-pending-changes.md, docs/adr/0033-geometric-references.md, docs/data-transparency.md -->
