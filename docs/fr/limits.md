# Limites de BIMproxy

Cette page dit ce que BIMproxy ne fait pas, ne voit pas ou ne garantit pas. Elle décrit le contenu de ce dépôt.
Les sources sont en commentaire sous chaque section. English version: [limits.md](../limits.md).

## Versions de Revit
- Seul Revit 2027 est testé dans Revit.
- Revit 2024, 2025 et 2026 sont compilés et installés, mais n'ont jamais été exécutés dans Revit. Travaillez sur une copie.
- Revit 2022 et 2023 ne sont pas pris en charge.
<!-- source: README.md (Support), docs/fr/install.md (Pris en charge), docs/adr/0001-target-frameworks.md -->

## Ce que Revit sait faire et BIMproxy pas encore
BIMproxy couvre 97,0 % de ce que permet l'API Revit, compté par capacité ([docs/reference/revit-coverage.md](../reference/revit-coverage.md),
en anglais). Pas encore disponible (le test dans Revit n'a pas réussi, sauf mention contraire) :
- Charges ponctuelles, linéaires et surfaciques, et propriétés des éléments et panneaux analytiques.
- Liens et imports DGN.
- Choix du type d'une cote d'élévation ou de coordonnées ponctuelle.
- Création d'une légende ou d'une grille de guidage : l'API Revit ne crée ni l'une ni l'autre.
<!-- source: docs/reference/revit-coverage.md (Summary) -->

## Clients IA
- Claude Desktop et Claude Code sont testés.
- « Tout client MCP devrait fonctionner » veut dire : un client qui lance un serveur local en stdio. Cela n'a pas été
  testé et n'est pas garanti.
- Les mesures du banc d'essai du dépôt sont faites avec Claude Code.
<!-- source: README.md (Support), docs/adr/0024-ai-evaluations.md -->

## Ce que l'IA voit encore
Au niveau Protégé (le niveau par défaut), BIMproxy réduit fortement l'exposition des données. Il ne la supprime pas.
- **La géométrie et l'organisation du bâtiment** restent visibles : forme, niveaux, positions, quantités.
- **Les noms techniques** (niveaux, vues, types, familles) sont envoyés en clair. Seules les valeurs sensibles connues
  y sont remplacées par un alias. Un nom de projet qui n'est pas dans les informations de projet n'est pas connu.
- **Le texte libre** (commentaires, paramètres texte) passe par des détecteurs. Au niveau Protégé, ils remplacent ce qu'ils
  reconnaissent. Au niveau Strict, tout le texte libre est masqué. La détection n'est jamais parfaite : un nom de famille
  seul, un prénom absent de la liste et une société sans forme juridique ne sont pas détectés.
- **Mesure** : sur un corpus de textes inventés par le projet, au niveau Protégé, sans valeur connue d'avance, le rappel est
  de 100 % pour les e-mails, téléphones, IBAN et adresses, d'environ 99 % pour les personnes et d'environ 89 % pour les
  sociétés, et aucun texte d'architecture n'est modifié. Des modèles réels donneront de moins bons résultats.
- **Ce que vous écrivez vous-même** à l'IA n'est pas filtré.
- **Ce que le client IA fait des données** ne dépend pas de BIMproxy : il les envoie à son fournisseur selon sa propre règle.
- **Les filtres sur du texte** (`eq`, et au niveau Protégé `contains`) permettent à l'IA de tester une valeur qu'elle suppose.
  Cela confirme une hypothèse, cela ne révèle pas une valeur.
- **Les coordonnées réelles** (coordonnées partagées, point topographique) ne sont renvoyées qu'au niveau Ouvert. Aux niveaux
  Protégé et Strict, elles sont absentes et le repère `shared` est refusé. Il n'existe pas de révélation par l'utilisateur dans
  cette version. L'angle par rapport au nord vrai est conservé. Les exports écrits sur disque gardent leurs coordonnées.
- **Les images de vues** : avant l'export, annotations, textes, étiquettes, cartouches, images et CAO importées sont masqués,
  puis une reconnaissance de texte locale couvre les lignes sensibles. Elle ne retire pas un texte dessiné en géométrie (lettres
  extrudées, lignes), ni une image non importée, et elle manque des polices rares et des textes minuscules ou courbes. Les
  modèles liés restent visibles. Le dessin du bâtiment est toujours visible. Au niveau Ouvert, rien n'est masqué.
- **Le niveau** se choisit dans la fenêtre BIMproxy, dans Réglages, puis Confidentialité : Protégé (par défaut), Strict ou Ouvert.
  Un changement s'applique au prochain démarrage de Revit, et la fenêtre indique le niveau en cours. Le niveau Ouvert demande
  d'abord une confirmation. L'IA ne peut pas changer le niveau.
<!-- source: docs/adr/0016-anonymization.md (sections 3, amendments 2026-11-30, 2026-12-01, 2026-12-07, 2026-12-09), docs/security/threat-model.md
(I2, residual risks), docs/adr/0018-coordinate-frames.md (amendment 2026-12-07), docs/adr/0019-vision.md, SECURITY.md (scope),
src/BIMproxy.Core/Settings/BimproxySettings.cs, docs/reference/data-by-tool.md -->

## Après une écriture
Chaque réponse d'écriture contient un court rapport, `check`, sur ce que l'écriture a touché.
- Le rapport informe. Il n'annule jamais une écriture, ne la transforme pas en erreur et ne demande pas de confirmation.
- Il examine les éléments touchés et leurs voisins proches (1 m), pas tout le modèle. `qa_check` vérifie le modèle entier, à la demande.
- Il applique neuf règles : avertissement de Revit, doublon, chevauchement de murs, mur qui s'arrête près d'un autre, mur presque
  parallèle à une grille, pièce non fermée, pièce non placée, porte ou fenêtre sans hôte, élément sans niveau.
- Il ne regarde pas les murs courbes, les hauteurs et attaches, les conflits entre disciplines, ni les noms et paramètres requis.
- Les seuils sont fixes : mur à 1 mm à 0,50 m d'un autre, écart à la grille de 0,01 à 1,0 degré. Il n'y a pas de réglage.
- Au-delà de 500 éléments touchés, il en examine 500 et le dit. Son budget de temps est de 150 ms, il montre au plus 20 cas.
  Mesure : lecture de 500 murs touchés et de leurs voisins en 24 ms environ, modèle de test de 4 140 murs, Revit 2027, build Debug.
- Un mur laissé court exprès est signalé quand même. Deux murs qui se recouvrent exprès (finitions) aussi.
- Dans Revit 2027, un doublon ou une pièce ouverte arrivent le plus souvent comme avertissement de Revit, avec son texte.
- Un rapport sans anomalie ne prouve pas que la conception est juste.
- Pas de rapport pour une écriture qui ne touche que des vues ou des feuilles, ni pour un script en lecture.
- Avec une charte de cabinet (version 2 du fichier de règles), le contrôle `off_charter` vérifie seulement les types créés
  ou changés par l'écriture, pas les types hors charte déjà présents. `allowedViewTemplates` est lu, jamais contrôlé.
- Sur un modèle partagé (worksharing), un essai à blanc emprunte les éléments qu'il touche, jusqu'à la prochaine synchronisation ou libération.
<!-- source: docs/adr/0031-post-write-verification.md (sections 1 to 5, "Verified in Revit 2027"), docs/adr/0034-practice-profile.md, src/BIMproxy.Core/Verification/VerificationTolerances.cs -->

## Annuler
- Une suppression ne s'annule pas depuis BIMproxy. Utilisez Ctrl+Z dans Revit.
- L'annulation d'une action est refusée (`undo_conflict`) si un élément touché a changé depuis, si l'action est déjà annulée,
  si le document a été fermé puis rouvert, ou si l'historique des changements n'est plus disponible dans cette session de Revit.
- Un échec d'annulation depuis l'historique affiche : « Cette action ne peut plus être annulée depuis BIMproxy. »
  Ctrl+Z reste possible dans Revit.
- Les enregistrements d'annulation restent sur cet ordinateur et sont purgés avec le journal, après 90 jours.
- **Tout annuler** défait en une fois les modifications de l'IA que vous n'avez pas gardées (**Garder** les valide).
  Il est refusé en entier, sans rien changer, si une action contient une suppression, n'a pas d'enregistrement d'annulation,
  ou si un élément a été modifié depuis par autre chose que ces actions. La liste n'existe que pour le document ouvert : elle
  disparaît à la fermeture du document ou de Revit. Une synchronisation avec le central la vide : les modifications sont alors
  publiées, et BIMproxy ne peut pas l'empêcher. Une écriture sans groupe de transactions n'y entre pas. Le journal des
  changements de Revit est borné : sur une longue session, Tout annuler peut être refusé (nombre d'écritures non mesuré).
<!-- source: docs/adr/0008-undo-strategy.md, docs/adr/0032-pending-changes.md, src/BIMproxy.Core/Writes/UndoRecord.cs (UndoConflictEvaluator), Strings.fr.resx (History_UndoFailed), docs/data-transparency.md -->

## Autorisation dans Revit
- « Approuver dans Revit » est activé sur les nouvelles installations (depuis la 0.4.1) : une carte que vous seul pouvez
  cliquer apparaît dans Revit avant que l'IA supprime ce qu'elle n'a pas créé, avant un gros changement et avant un script.
  Le niveau de confidentialité n'y change rien.
- Dans Réglages, « Votre autorisation », vous pouvez demander une carte à chaque modification, ou seulement au-delà des
  limites (alors toujours pour les vues, feuilles, niveaux, familles existants et la purge).
- Si vous le désactivez, seul ce qui dépasse les limites est confirmé, par votre client IA : il vous demande lui-même s'il
  gère l'élicitation MCP, sinon l'IA vous demande dans la conversation, et rien ne l'empêche de répondre seule.
- Supprimer ce que l'IA a créé pendant la session (un niveau avec ses vues compris) se fait sans carte ni confirmation, tant
  que rien d'autre ne part avec ; c'est journalisé et annulable.
- Chaque réponse d'écriture dit comment elle a été autorisée (`authorization` : directe, approuvée dans Revit, confirmée
  dans la conversation, éléments de l'IA), pour que l'assistant le rapporte tel quel.
- Une mise à jour garde vos réglages. Une carte sans réponse est refusée au bout de 2 minutes.
<!-- source: docs/adr/0007-permissions-thresholds.md (amendment 0.4.1), src/BIMproxy.Core/Writes/ApprovalMode.cs, src/BIMproxy.Core/Writes/WritePolicy.cs -->

## Travail à plusieurs (modèle partagé)
- Recharger la dernière version, rendre ce que l'on possède et synchroniser avec le central existent dans un seul outil, `central_model` (ADR 0038). Recharger ne met à jour que la copie locale et demande la confirmation habituelle. Rendre (seulement ce que l'utilisateur possède et n'a pas modifié) et synchroniser sont refusés tant que l'utilisateur n'a pas activé « Synchroniser avec le fichier central » dans les réglages (désactivé par défaut). Une synchronisation publie pour toute l'équipe et BIMproxy ne peut pas l'annuler : chaque appel demande l'approbation de l'utilisateur dans la fenêtre BIMproxy (le `confirm` de l'IA ne suffit pas) et un commentaire. Jamais dans un lot, une chaîne ou un script, jamais relancée seule. BIMproxy n'emprunte jamais un élément volontairement. Revit emprunte lui-même un élément quand on le modifie.
- On peut activer le travail partagé avec `save_document` mode `enable_worksharing` : le modèle est enregistré comme modèle central sous un nouveau nom, sans annulation possible. Refusé tant que « Synchroniser avec le fichier central » n'est pas activé, et chaque appel demande l'approbation de l'utilisateur dans la fenêtre BIMproxy (le `confirm` de l'IA ne suffit pas) ; jamais dans un lot. Un modèle cloud ne peut être ni ouvert ni enregistré par BIMproxy : Revit ne liste aucun projet cloud à un complément et BIMproxy n'a pas de source pour ses identifiants.
- Avant une écriture, sur un modèle partagé, il lit l'état de chaque élément sur le point de changer (cache local de Revit :
  aucun aller-retour vers le central). Si un autre utilisateur en a emprunté un, ou si le central en détient une version plus
  récente, toute l'écriture est refusée avec l'erreur `element_owned_by_other` : rien n'est modifié et aucun enregistrement
  d'annulation n'est sauvé. L'erreur donne les identifiants des éléments (20 au plus) et le nom du propriétaire, remplacé par
  un alias aux niveaux Protégé et Strict. Demandez au propriétaire de synchroniser et de rendre l'élément, ou rechargez la
  dernière version, puis recommencez.
- L'état local peut être périmé. Si Revit refuse lui-même l'écriture parce qu'un élément appartient à quelqu'un d'autre ou
  demande un rechargement, l'écriture est annulée en entier et la même erreur est renvoyée, avec les identifiants donnés par
  Revit et sans nom de propriétaire.
- Le contrôle porte sur les éléments que l'écriture enregistre pour l'annulation. Certaines écritures atteignent un élément
  autrement (la plupart des suppressions et changements de type) : pour celles-là, seul le refus de Revit s'applique. Un refus
  qui ne concerne ni la propriété ni un rechargement reste une erreur `revit_failure`.
- Sur un modèle non partagé, le contrôle ne fait rien et n'appelle pas le worksharing.
- Un essai à blanc sur un modèle partagé emprunte les éléments qu'il touche et les garde jusqu'à la prochaine synchronisation
  ou libération (voir « Après une écriture » plus haut). C'est le comportement de Revit, pas une conséquence du contrôle : annuler une
  modification ne rend pas l'élément, et l'API de Revit 2027 ne permet pas de libérer seulement certains éléments. Un collègue
  est bloqué sur ces éléments entre-temps.
- Aucun modèle de test n'est partagé : le refus dû à un autre utilisateur n'est testé que par des tests unitaires, pas dans
  Revit. Les contrôles à un seul utilisateur (pas de faux refus, une écriture refusée laisse l'élément libre) ont été faits
  dans Revit 2027.
<!-- source: docs/contributing/write-failures.md (section "Worksharing"), src/BIMproxy.Core/Writes/ElementOwnership.cs, src/BIMproxy.Revit/Tools/WriteContext.cs (EnsureEditable, WorksharingCheck) -->

## Positions données par référence
- Une grille courbe ne sert pas de référence de position. Le croisement de deux grilles est calculé sur leurs droites
  prolongées : une grille dessinée trop courte pour atteindre le croisement donne quand même un point.
- Une référence qui ne se résout pas est refusée (`reference_not_found`) ; `near` ne s'accroche qu'à moins de 0,3 m.
- Les références ne marchent que dans cinq champs de quatre outils (`create_wall`, `create_room`, `create_beam`, `place_instance`) ; les autres
  outils prennent des coordonnées. Un point peut toujours être donné en `[x, y]` ou `{"x": ..., "y": ...}`, en mètres dans le
  repère du projet.
<!-- source: docs/adr/0033-geometric-references.md -->

## Taille et durée
- Les appels passent un par un dans une file unique, par tranches de 250 ms. Si Revit n'est pas libre (boîte de dialogue,
  commande en cours), l'appel est abandonné au bout de 15 s (`revit_busy`).
- Une réponse d'écriture liste au plus 100 éléments créés, modifiés et supprimés, avec le total. `set_parameters` accepte
  500 changements par appel. Les valeurs avant et après sont limitées à 200.
- Les seuils de confirmation par défaut sont 20 suppressions et 200 modifications. Vous les changez dans Réglages,
  « Votre autorisation ».
- Un `read_chain` fait au plus 10 étapes, 100 appels internes et 20 000 éléments par étape.
- Le tube local accepte 16 connexions et 32 requêtes en cours. Une image fait de 256 à 2048 px de large.
- Le plus grand modèle de test compte 4 140 murs, 1 200 portes et 600 pièces sur 12 niveaux. Au-delà, rien n'est mesuré.
<!-- source: docs/adr/0005-revit-execution-queue.md, docs/adr/0031 (section 7), WriteResult.cs (MaxListed), docs/security/threat-model.md (D2, D3), WriteThresholds.cs, Strings.fr.resx (Settings_ApprovalSection), tests/models/README.md -->

## Installation
- Cette version n'est pas signée. Windows SmartScreen peut afficher « éditeur inconnu », et Revit demande une fois de charger
  le module : **Toujours charger**.
- Smart App Control de Windows, quand il est activé, bloque cette version non signée, même sans la marque Internet :
  l'installeur le détecte, ne change rien et s'arrête (code de sortie 6). Attendez une version signée, ou désactivez
  Smart App Control (votre choix : cela abaisse une protection de Windows).
- Il n'y a pas de fichier MSI. L'installeur est par utilisateur, pour Windows 10 et 11.
- Avec Claude Desktop installé comme application empaquetée (MSIX), l'installation depuis son onglet Code se termine avec le code 4.
<!-- source: docs/fr/install.md -->

## Ce que BIMproxy n'est pas
- Ce n'est pas un contrôle réglementaire. Aucun outil ne vérifie un code de construction ; `qa_check` vérifie vos règles de projet.
- Il n'envoie aucune télémétrie. Personne n'est prévenu quand quelque chose se passe mal chez vous, sauf si vous le signalez.
  Seul l'avis de nouvelle version, que vous activez vous-même, utilise le réseau.
- Le mode expert exécute des scripts C# écrits par l'IA, avec les droits de Revit. Il est désactivé par défaut. Ce n'est
  pas un bac à sable : un script voit les vrais noms et peut les envoyer à l'IA.
- Le journal d'audit aide à détecter une modification. Il ne l'empêche pas : un programme lancé par le même utilisateur
  Windows peut effacer les dernières lignes.
- Les réglages `files` et `approvalMode` de `settings.json` ne sont pas signés. Un programme du même utilisateur peut les changer.
- Une IA manipulée par un texte du modèle peut encore agir sous les seuils. Les seuils, les confirmations et l'annulation
  réduisent le risque, sans le supprimer.
- Pour un projet très sensible, utilisez une IA locale.
<!-- source: docs/security/threat-model.md (T1, T2, E2, E4, I1, I5, residual risks), docs/adr/0027-expert-mode.md, docs/adr/0029-update-notice.md, docs/reference/tools/ (qa toolset), Strings.fr.resx (Settings_ExpertWarningBody) -->
