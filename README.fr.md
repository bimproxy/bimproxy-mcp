# BIMproxy

**Un serveur MCP et un complément Revit qui donnent aux assistants IA comme Claude un accès sûr et anonymisé à la
maquette Revit que vous avez ouverte.** Gratuit et open source (Apache-2.0), Windows uniquement.
Site : [bimproxy.com](https://bimproxy.com). English: [README.md](README.md).

Version 0.3.0. Revit 2027 est testé ; Revit 2024, 2025 et 2026 sont compilés mais **non testés** dans cette version
(voir [Versions prises en charge](#versions-prises-en-charge)).

## Ce que fait BIMproxy

Vous posez une question à votre assistant IA sur la maquette ouverte dans Revit (« Liste les niveaux de ma maquette »,
« Quelles portes n'ont pas de résistance au feu ? », « Renomme ces feuilles »). L'assistant appelle les outils BIMproxy
pour lire la maquette, la contrôler, capturer des vues et, si vous le demandez, la modifier. BIMproxy s'exécute sur
votre ordinateur, à côté de Revit, et ne dialogue qu'avec votre client MCP local.

- **154 outils, dont 27 toujours listés.** Éléments, familles, paramètres, matériaux, vues, feuilles, nomenclatures,
  pièces, MEP, structure, annotation, exports, coordination, analyse et documents. Les 27 outils de base sont toujours
  visibles par l'IA ; les autres sont trouvés à la demande, ce qui garde sa liste d'outils courte et peu coûteuse.
  Référence : [docs/tools.md](docs/tools.md) (en anglais).
- **Moins d'étapes, des écritures plus sûres.** L'IA peut lire en un appel ce qui en demandait beaucoup (`read_chain`),
  modifier en un lot les éléments qu'elle a trouvés, et placer des murs et des pièces « sur la grille B, de la grille 2 à
  la grille 4 ». Après chaque écriture, un court rapport dit ce qui semble anormal, et la fenêtre Revit affiche
  « N modif. » avec **Garder** et **Tout annuler**. Une écriture sur un élément emprunté par un autre
  utilisateur est refusée. Voir [Limites](docs/limits.fr.md) et le [journal des modifications](CHANGELOG.md).
- **Ressources et prompts** pour les tâches courantes (audit de maquette, jeux de feuilles, contrôle de charte BIM),
  en français et en anglais.

## Sécurité et confidentialité

- **Anonymisé par défaut.** Les noms de personnes, de projets, de clients, de fichiers, les adresses et le nom
  d'utilisateur Windows sont remplacés par des alias stables (`PROJECT_1`, `PERSON_3`, `FILE_1`) avant de quitter Revit ;
  les textes libres sont masqués, et les captures de vues sont masquées et contrôlées par une OCR hors ligne. Ce que voit
  l'IA est affiché dans la fenêtre BIMproxy. Voir [docs/data-transparency.md](docs/data-transparency.md) (en anglais).
- **Vous gardez la main sur les modifications.** Chaque outil a un niveau de risque ; les changements importants ou
  irréversibles demandent votre accord ; essai à blanc, lots atomiques, annulation en un clic et journal d'audit local
  infalsifiable pour chaque écriture.
- **100 % local.** Aucune télémétrie, aucun accès réseau sortant à l'exécution. La seule sortie est la réponse à votre
  client MCP local ; ce que ce client en fait dépend du client. Une seule exception, uniquement si vous l'activez
  (installation ou réglages) : une fois par jour, le module demande à GitHub le numéro de la dernière version, pour vous
  prévenir quand une nouvelle sort. Rien d'autre n'est envoyé et rien n'est téléchargé. Voir
  [docs/adr/0029-update-notice.md](docs/adr/0029-update-notice.md) (en anglais).
- **Mode expert désactivé par défaut.** Des scripts C# libres et des réponses aux dialogues de Revit existent, mais
  seulement si vous les activez dans les réglages, et chaque script vous est présenté pour accord sauf choix contraire.
  Voir [docs/adr/0027-expert-mode.md](docs/adr/0027-expert-mode.md) et [docs/threat-model.md](docs/threat-model.md)
  (en anglais).

## Téléchargement et installation

Téléchargez depuis la page [GitHub Releases](https://github.com/bimproxy/bimproxy-mcp/releases/latest) :

- `bimproxy-0.3.0-setup.exe` : l'installeur (recommandé). Par utilisateur, sans droits administrateur.
- `bimproxy-0.3.0-win-x64.zip` : les mêmes fichiers avec `install.ps1` et `uninstall.ps1` pour une installation
  manuelle.
- `SHA256SUMS.txt` : le SHA-256 des deux fichiers. Vérifiez-le avant de lancer quoi que ce soit :
  `Get-FileHash .\bimproxy-0.3.0-setup.exe -Algorithm SHA256`.

**L'installeur n'est pas encore signé.** Windows SmartScreen peut avertir d'un éditeur inconnu : cliquez sur
« Informations complémentaires », puis « Exécuter quand même », après avoir vérifié le SHA-256. Smart App Control de Windows, s'il est activé, bloque les
programmes non signés : l'installeur le détecte et s'arrête avec une explication avant de rien modifier. Revit demande
aussi une fois s'il faut toujours charger le module : cliquez sur « Toujours charger ». Travaillez sur une copie de votre projet.

### Installer avec votre assistant IA

Donnez à votre assistant (par exemple Claude Code) le lien de ce dépôt et demandez-lui d'installer BIMproxy. Il suit les
instructions pour assistants de la section « Install with your AI assistant » du [README en anglais](README.md) :
téléchargement de la dernière version, vérification de l'empreinte SHA-256, lecture de `install.ps1`, puis installation
après vous avoir dit ce qu'il va faire.

Pas à pas, ce qui est modifié sur votre PC, dépannage et désinstallation : [docs/install.fr.md](docs/install.fr.md)
([in English](docs/install.md)).

### Politique de signature du code (Code signing policy)

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org). Signature de code gratuite fournie par SignPath.io, certificat de la
SignPath Foundation. La signature est demandée et en cours : aucune version n'est encore signée. Une fois accordée,
les versions seront compilées sur GitHub Actions à partir de ce dépôt, et chaque demande de signature sera approuvée
par un mainteneur. Ce qui est signé, les rôles et la confidentialité :
[docs/code-signing.md](docs/code-signing.md) (en anglais).

## Démarrage rapide

1. Installez BIMproxy, redémarrez Claude Desktop (ou utilisez Claude Code), démarrez Revit et ouvrez une maquette.
2. Demandez à votre assistant : **« Liste les niveaux de ma maquette. »** Le menu et la fenêtre BIMproxy dans Revit
   montrent la demande.
3. Essayez ensuite plus large : « Donne-moi une vue d'ensemble de cette maquette », ou « Vérifie qu'aucune de mes feuilles
   n'a de titre manquant ».

## Versions prises en charge

| | État |
|---|---|
| Revit 2027 | Compilé et testé dans Revit |
| Revit 2024, 2025, 2026 | Compilé, **non testé dans Revit** dans cette version |
| Windows | 10 et 11, installation par utilisateur, sans droits administrateur |
| Clients IA | Claude Desktop et Claude Code (testés) ; tout client MCP qui lance un serveur local en stdio devrait fonctionner |

## Principe

```
Client MCP --stdio--> BIMproxy.Server --canal local sécurisé--> complément BIMproxy dans Revit
```

Le complément exécute chaque demande sur le fil principal de Revit, via une file unique, et renvoie du JSON structuré.
Les textes lus dans la maquette (noms, commentaires, paramètres) sont toujours renvoyés comme des données, jamais
comme des instructions. Architecture : [docs/architecture.md](docs/architecture.md) (en anglais).

## Documentation

- [Guide d'installation](docs/install.fr.md) ([English](docs/install.md))
- [Référence des outils](docs/tools.md) (en anglais)
- [Ce que voit l'IA](docs/data-transparency.md), [ce que chaque outil peut envoyer](docs/data-by-tool.md) et [fichiers et dossiers](docs/files-and-folders.md) (en anglais)
- [Limites](docs/limits.fr.md) ([English](docs/limits.md))
- [Guide du cabinet](docs/guide-cabinet.fr.md) ([English](docs/practice-guide.md))
- [Architecture](docs/architecture.md), [conventions](docs/conventions.md) et [décisions (ADR)](docs/adr) (en anglais)
- [Feuille de route](ROADMAP.md) et [journal des modifications](CHANGELOG.md) (en anglais)
- [Le banc de mesure : comment BIMproxy est mesuré, et comment le reproduire](docs/bench.md) (en anglais)
- [Politique de signature du code](docs/code-signing.md) (en anglais)

## Contribuer

Les instructions de compilation et de test, le certificat d'origine du développeur (DCO) et les conventions sont dans
[CONTRIBUTING.md](CONTRIBUTING.md) (en anglais). Les signalements de sécurité passent par le signalement privé de
vulnérabilités de GitHub : [SECURITY.md](SECURITY.md).

## Qui utilise BIMproxy ?

Vous utilisez BIMproxy dans votre pratique, votre entreprise ou vos cours ? Nous serons heureux de le savoir.
Ajoutez-vous à la liste : [ouvrez une issue](https://github.com/bimproxy/bimproxy-mcp/issues/new) avec votre nom ou
celui de votre organisation et une ligne sur votre usage, ou ouvrez une pull request qui ajoute une entrée dans
`USERS.md`. Seul ce que vous choisissez de partager est publié.

## Licence et marques

BIMproxy est publié sous [licence Apache 2.0](LICENSE). Voir [NOTICE](NOTICE) et
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) pour les avis, et [TRADEMARKS.md](TRADEMARKS.md) pour l'usage du nom
« BIMproxy ».

Autodesk et Revit sont des marques déposées ou des marques de commerce d'Autodesk, Inc. et/ou de ses filiales.
BIMproxy est un projet indépendant, non affilié à Autodesk, ni approuvé ou parrainé par Autodesk.
