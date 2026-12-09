# Phase 03 : Navigateur de fichiers distant

## Objectif

Depuis l'UI, parcourir l'arborescence de chaque agent (dans ses racines autorisées), niveau par niveau, et préparer une sélection de sources.

## Périmètre

### Agent
- Gestion de `ListDirectory` :
  - chemin vide -> liste des racines autorisées (et, sous Windows, uniquement les lecteurs couverts par une racine) ;
  - normalisation (`Path.GetFullPath`), résolution des liens symboliques et jonctions, comparaison sensible à la casse sous Linux et insensible sous Windows ;
  - rejet `ERROR_FORBIDDEN_PATH` hors racine ou dans une exclusion par défaut (voir `SECURITY.md` S4) ;
  - un seul niveau, tri dossiers puis fichiers, pagination par `page_token` ;
  - métadonnées uniquement, `readable = false` si accès refusé sans faire échouer toute la liste ;
  - aucune lecture de contenu de fichier.
- Tests unitaires exhaustifs de la validation de chemin : `..`, chemins relatifs, liens symboliques sortant de la racine, jonctions Windows, chemins UNC, `\\?\`, casse, caractères Unicode, racine elle-même.

### Serveur
- Corrélation requête/réponse sur le flux : `correlation_id`, `TaskCompletionSource` avec timeout, nettoyage en cas de déconnexion.
- `GET /api/v1/agents/{id}/fs?path=&pageToken=` : 409 si agent hors ligne, 403 si `ERROR_FORBIDDEN_PATH`, 504 sur timeout.
- Audit de chaque consultation (agent + chemin), avec agrégation possible pour éviter l'inondation (ex. une entrée par minute et par dossier).

### Front
- Onglet « Fichiers » du détail agent : arbre paresseux, liste détaillée, fil d'Ariane, pagination, états vide/erreur/hors ligne.
- Sélection multiple conservée pendant la navigation, panneau « Sélection » récapitulatif.
- Le panneau de sélection sera réutilisé par l'éditeur de jobs (phase 04/05) : composant isolé.

## Sous-étapes

| Sous-étape | Contenu | Statut |
|---|---|---|
| 3a | Contrat (`ListDirectory`, `CommandResponse`, `DirectoryListing`, `FsEntry`) ; agent : `PathGuard`, exclusions par défaut, `DirectoryLister`, `CommandDispatcher` dans la boucle `Connect` | Fait |
| 3b | Serveur : file d'envoi par connexion, corrélation et timeout, `GET /api/v1/agents/{id}/fs`, audit agrégé, test de bout en bout | Fait |
| 3c | Front : onglet « Fichiers », sélection multiple, panneau « Sélection » isolé | Fait |

### Notes de la sous-étape 3a

- Règles détaillées dans `PROTOCOL.md`, « Navigateur de fichiers ». Un chemin non canonique (`..`, `.`, séparateur doublé, relatif, UNC, périphérique, flux alternatif) répond `ERROR_INVALID` ; hors racine ou exclu, `ERROR_FORBIDDEN_PATH`.
- Résolution par le système : `realpath` (libc) sous Linux, `GetFinalPathNameByHandle` sous Windows (liens, jonctions, noms 8.3, casse), par `LibraryImport` (`AllowUnsafeBlocks` dans le projet agent). Aucun paquet ajouté.
- Les éléments exclus sont masqués des listes ; un lien est listé `SYMLINK`, jamais suivi au listage, et s'ouvre s'il reste dans les racines (chemin affiché : le chemin logique sous la racine).
- Jeton de page sans état (clé de la dernière entrée) ; la page est sélectionnée par un tas borné, sans trier tout le dossier en mémoire.
- `readable` : `access(2)` sous Unix (rien n'est ouvert), ouverture sans lecture de données sous Windows. Test « FIFO » : lister un dossier contenant un tube nommé ne bloque pas, preuve qu'aucune entrée n'est ouverte en lecture.
- Le serveur n'envoie encore aucune requête : le flux accepte `response` côté agent ; le serveur le traitera en 3b (aujourd'hui, un message autre que `Heartbeat` y ferme le flux en `INVALID_ARGUMENT`).

### Notes de la sous-étape 3b

- Règles détaillées dans `PROTOCOL.md`, « Envoi et corrélation côté serveur » et « API du navigateur ». Contrat applicatif `IAgentCommands` / `IAgentRequestLink` (`AgentCommandContracts.cs`) : aucun type protobuf hors de la couche gRPC du serveur.
- Le registre `ConnectedAgents` porte, par flux, une file d'envoi bornée (32) et les requêtes en attente, indexées par un `correlation_id` généré par le serveur ; timeout `BackupHub:Agents:CommandTimeout` (10 s) ; la fin du flux fait échouer les requêtes en attente (409). La tâche d'écriture de `Connect` est seule à écrire sur le flux après le `Welcome`.
- Décisions validées : lecture ouverte aux lecteurs (`ReaderPolicy`) ; réponse illisible de l'agent -> 502 sans fermer le flux ; pas de paramètre `pageSize` dans l'API (défaut de l'agent, 200).
- Audit `AgentDirectoryBrowsed` agrégé en mémoire (`DirectoryBrowseAuditThrottle`) : une entrée par minute par tenant, utilisateur, agent, chemin (haché) et résultat ; au-delà de 10 000 clés vivantes, chaque consultation est écrite plutôt que perdue. Un redémarrage du serveur peut écrire une entrée en double.
- Tests : `AgentCommandsTests` (corrélation, timeout, fin de flux, file pleine, tenant, réponses illisibles), `FileBrowserEndpointTests` (faux agent : codes HTTP, 504, 502 sans couper le flux, audit agrégé), `DirectoryBrowseAuditThrottleTests`, et `AgentConnectionTests.Ui_BrowsesTheRealAgent...` (vrai agent : racines, 2 pages pour 252 entrées, 403 hors racine et lien sortant, 404, 400 sur `..`, audit, aucun nom de fichier dans les logs, 409 une fois arrêté).
- Côté serveur, un agent hors ligne répond 409 aussitôt et un agent muet 504 après 10 s : le critère « Agent hors ligne » sera coché en 3c avec le message de l'UI.

### Notes de la sous-étape 3c

- Code dans `src/web/src/files` : `paths.ts` (chemins Linux et Windows, fil d'Ariane), `filesApi.ts` (`useDirectory` en `useInfiniteQuery`, jeton `nextPageToken`, clé de cache hors de `['agents']` pour que les événements de présence ne rechargent pas les dossiers), `FileList` (tableau fenêtré), `DirectoryTree` (arbre paresseux), `FsState` (états d'erreur), `FilesTab`, et `selection/` (`selection.ts` pur, `useSelection`, `SelectionPanel`). `ApiError` porte désormais le champ `code` des problem details.
- Onglets du détail agent (`?tab=files&path=...` : rechargement et retour arrière conservent la place). Pas d'onglet Fichiers pour un agent Android ou iOS ; pour un agent révoqué l'onglet explique que l'arborescence n'est plus consultable.
- **10 000 entrées** : seules les lignes visibles (hauteur fixe 44 px, 8 lignes de marge) sont dans le DOM ; la page suivante est demandée quand la fin des lignes chargées approche, avec un bouton « Afficher la suite » de secours. Fenêtrage écrit à la main : aucun paquet ajouté.
- **États** selon `code` : `agent_offline` (reprise automatique au retour en ligne, via l'événement SSE de présence), `agent_timeout`, `agent_busy` (3 nouvelles tentatives à 1 s puis message), `forbidden_path` (retour aux racines), `path_not_found` (remonter au parent), `invalid_path`, `agent_error`. Un dossier déjà chargé d'un agent hors ligne reste affiché avec un avertissement.
- **Sélection** (décisions validées) : un dossier sélectionné couvre son contenu (les entrées en dessous sont cochées et verrouillées, les éléments déjà choisis en dessous sont absorbés) ; un lien n'en couvre aucun ; une entrée illisible est affichée mais non sélectionnable. La sélection vit dans le détail agent : elle survit aux changements de dossier et d'onglet, pas au rechargement de la page.
- **Panneau « Sélection »** : composant sans dépendance à l'API ni à l'agent (`items`, `onRemove`, `onClear`, emplacement `actions`) ; les boutons « Créer un job avec cette sélection » et « Ajouter à un job existant » de `UI.md` arrivent avec les jobs (phases 04 et 05).
- Tests : Vitest (`paths`, `selection`, `SelectionPanel` seul, `FilesTab` : navigation, arbre, pagination, 10 050 entrées, entrée illisible, 7 états d'erreur, reprise en ligne, sélection, Windows, mobile, révoqué) ; E2E sur serveur réel et **vrai agent** (`e2e/agent-process.ts`) : dossier de 10 050 fichiers, fichier illisible, arrêt de l'agent.

## Critères d'acceptation

- [x] Navigation fluide sur un dossier de plus de 10 000 entrées (pagination, pas de blocage UI). *(3c : liste fenêtrée, test Vitest à 10 050 entrées et E2E avec vrai agent : première page en moins de 5 s, 10 050 entrées chargées au défilement en environ 6 s, moins de 80 lignes dans le DOM)*
- [x] Tous les cas d'évasion de racine listés ci-dessus sont rejetés (tests agent, Linux et Windows en CI matrix). *(3a : `PathGuardTests`, job .NET Ubuntu et Windows)*
- [x] Un fichier illisible n'empêche pas l'affichage du reste du dossier. *(3c : Vitest, et E2E avec un agent non privilégié et un fichier en mode 000)*
- [x] Agent hors ligne : message clair dans l'UI, pas d'attente infinie. *(3c : état `agent_offline`, reprise automatique ; E2E : arrêt de l'agent, badge « Hors ligne » puis message)*
- [x] Aucune commande permettant de lire le contenu d'un fichier n'existe dans le protocole (revue). *(3a : revue automatisée `BrowsingContractTests`)*
