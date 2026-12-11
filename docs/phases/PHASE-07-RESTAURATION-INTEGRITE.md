# Phase 07 : Restauration, snapshots, intégrité et protection

Fonctionnalités : F20, F21, F24, F25, F26, F23.

## Objectif

Restaurer finement depuis l'UI, vérifier régulièrement que les sauvegardes sont saines et restaurables, et se protéger contre les suppressions intempestives.

## Périmètre

### Snapshots et restauration de fichiers (F21, F24, F25)
- `ListSnapshots`, `ListSnapshotDirectory` (un niveau, pagination, mêmes principes que le navigateur de fichiers).
- `DiffSnapshots` (`restic diff --json`) : ajouts, modifications, suppressions, avec volumes.
- `RestoreFiles` : snapshot entier ou sélection, vers `restoreDirectory` de l'agent dans un sous-dossier horodaté. Jamais d'écrasement en place.
- Restauration vers **un autre agent** (F25) : l'agent cible reçoit les secrets du dépôt source pour la durée de l'opération uniquement ; audit renforcé ; réservé aux Admins avec ré-authentification 2FA.

### Intégrité (F20)
- `CheckRepository` planifiable par dépôt : `restic check` + `--read-data-subset` (défaut : 5 %, mensuel complet optionnel).
- Résultats dans `IntegrityCheck`, affichés dans l'UI et remontés au tableau de bord.

### Test de restauration automatique (F23)
- `VerifyRestore` planifiable par job : choisit aléatoirement N fichiers (et pour les bases, restaure le dump dans une base temporaire si possible), restaure dans un dossier temporaire, vérifie les sommes avec la source quand elle n'a pas changé (ou `restic restore --verify`), nettoie.
- Rapport consultable et téléchargeable.

### Protection contre la suppression (F26)
- Seuil minimal de conservation (défaut 7 jours) appliqué à toute rétention et à toute suppression.
- Suppression manuelle de snapshots : `DeletionRequest` différée (défaut 24 h), annulable, 2FA, audit.
- Avertissement visible dans l'UI : Google Drive n'est pas immuable (voir `SECURITY.md` S15).

## Critères d'acceptation

- [ ] Restauration d'un fichier unitaire et d'un dossier sur Linux et Windows, contenu identique (sommes). Linux fait en 07a-2 (`FileRestorerTests.ARealFileAndARealFolder_AreRestored_Identical`, vrai restic, SHA-256) ; Windows à valider à la main.
- [x] Restauration hors `restoreDirectory` impossible (tests). 07a-2 : le serveur n'envoie aucun dossier (`BrowsingContractTests.RestoreFiles_CarriesIdsAndSnapshotPaths_NeverATarget`) ; l'agent écrit dans un sous-dossier neuf qu'il nomme (`FileRestorerTests`, `FileRestoreCommandsTests`), refuse motifs et chemins hors arbre (`FileRestoreTests` domaine et serveur), et `restoreDirectory` ne peut contenir `dataDirectory` (`AgentOptionsTests`).
- [x] Restauration vers un autre agent fonctionnelle ; les secrets du dépôt source ne restent pas dans le cache de l'agent cible (test). 07a-2 : `FileRestoreTests.OnAnotherAgent_TheCodeIsRequired_AndOnlyThatAgentGetsTheSourceRepository_EvenFromARevokedSource` (serveur) et `FileRestorerTests.TheSourceSecrets_AreNeverWrittenOnTheAgent` (rien écrit dans le dossier de données de l'agent, cache `job-secrets.bin` inchangé). Interface en 07a-3 (dialogue de restauration, E2E `snapshots and file restores` avec deux vrais agents).
- [x] Comparaison de deux snapshots cohérente avec `restic diff` en ligne de commande (07a-1 : `SnapshotReaderTests.TheComparison_MatchesResticDiffOnTheCommandLine`, vrai restic dans la CI Linux).
- [ ] Un dépôt volontairement corrompu est détecté par `CheckRepository`.
- [ ] Un test de restauration automatique produit un rapport et ne laisse aucun fichier temporaire.
- [ ] Une rétention qui supprimerait un snapshot de moins de 7 jours est refusée ; une demande de suppression est annulable pendant son délai de grâce.

## Découpage

Validé le 2026-12-11 : 07a est redécoupée en 07a-1 (lecture des snapshots, F24), 07a-2 (`RestoreFiles`, F21 et F25) et 07a-3 (front et E2E) ; 07b reste entière.

### Notes de la sous-étape 7a-1

- Décisions validées le 2026-12-11 : lectures en `--no-lock` (comme `GetRepositoryStats` : ni un run ni un prune ne sont bloqués ; une lecture pendant un prune peut échouer et se relance) ; lister, naviguer et comparer sont ouverts aux lecteurs (mêmes métadonnées que le navigateur de fichiers), la restauration restera réservée aux administrateurs (07a-2).
- Contrat : `ServerMessage` gagne `list_snapshots` (13), `list_snapshot_directory` (14), `diff_snapshots` (15) ; `CommandResponse` gagne `snapshots` (9, `SnapshotList`), `snapshot_directory` (10, `DirectoryListing` réutilisé, `readable` toujours vrai) et `snapshot_diff` (11). Voir `PROTOCOL.md`, « Snapshots ».
- Agent : `Snapshots/SnapshotCommands` (contrôles, arguments, lecture du JSON de restic) et `Snapshots/SnapshotReader` (secrets par `GetJobSecrets`, une commande restic par requête, 4 min 30 s). Les lectures prennent un des 4 créneaux de commandes, jamais celui des runs : elles sont possibles pendant une sauvegarde. `ChildProcessStart.KeptOutputLength` garde jusqu'à 32 Mi caractères de `restic snapshots --json`, qui écrit une seule ligne.
- Constats sur restic 0.20 : `ls <snap> <dossier>` sans `--recursive` liste le dossier lui-même puis ses enfants directs (l'agent retire le premier et en déduit « absent » ou « pas un dossier ») ; un chemin n'est jamais un motif ; `snapshots` refuse un filtre de tag avec des identifiants, d'où la vérification du tag du job par l'agent avant `diff` ; `--tag a,b` veut dire « a et b ».
- Serveur : `IAgentCommands.ReadSnapshotsAsync`, `BackupHub:Agents:SnapshotCommandTimeout` (5 min, de 1 à 30 min), `Server/Jobs/SnapshotEndpoints` ; audits `SnapshotBrowsed` (agrégé par minute avec `DirectoryBrowseAuditThrottle`) et `SnapshotsCompared`. Un dépôt pas encore créé donne une liste vide.
- Tests : agent (`SnapshotCommandsTests`, `SnapshotReaderTests` avec faux restic et vrai restic : liste par type, navigation paginée, comparaison égale à `restic diff`), contrat (`BrowsingContractTests`), dispatcher, serveur (`SnapshotTests` : filtres, lecteurs, refus, réponses hors forme, audit, tenant).
- À valider à la main : lecture sur un vrai Google Drive (durée de chargement de l'index d'un gros dépôt), snapshot d'un agent Windows (chemins `/C/...`).

### Notes de la sous-étape 7a-2

- Décisions validées le 2026-12-11 (D1 à D8) : modèle de `RestoreDatabase` (`RunAccepted { run_id = restore_id }`, `JobEvent` de déclencheur `FILE_RESTORE`, créneau unique des runs, `CancelRun`, `Lost`, pas de `PROGRESS`) ; entité dédiée `FileRestore` à la place de `RestoreOperation` ; `ServerMessage.restore_files` (7, ancien emplacement réservé `RestoreRequest`) et `JobEvent.restore_directory` (9) ; secrets par `GetRestoreSecrets` étendu.
- Dossier : l'agent seul le nomme, `<restoreDirectory>/<aaaaMMjj-HHmmss UTC>-<8 premiers chiffres hexadécimaux de restore_id>`, neuf, `0700` sous Unix ; jamais `--overwrite`. Écart avec D4 constaté en cours de route : les scripts d'installation placent `restoreDirectory` dans `<dataDirectory>/restore` ; refuser tout `restoreDirectory` sous `dataDirectory` aurait empêché les agents installés de démarrer. La règle retenue refuse seulement `restoreDirectory` égal à `dataDirectory` ou le contenant.
- Constats sur restic 0.20 : `--include /chemin/absolu` restaure le chemin, ses enfants et ses dossiers parents ; le résumé `summary` compte aussi les dossiers dans `files_restored` ; sans correspondance, résumé vide et code 0 (l'agent supprime le dossier vide et échoue avec ce motif) ; snapshot inconnu : `exit_error` sur stderr, code 1.
- Autre agent : agent actif du même tenant, administrateur avec code TOTP (faux code compté pour le verrouillage, audité) ; secrets du dépôt source remis une seule fois à l'agent cible (mise à jour conditionnelle de `SecretsIssuedAt`), sans mots de passe de base, jamais mis en cache par l'agent. Une source révoquée reste restaurable.
- Serveur : `Restores/FileRestoreEndpoints`, `EfFileRestores`, migration `AddFileRestores`, balayage des restaurations perdues dans `LostRunSweeper` ; audits `FileRestoreRequested`, `RestoreSecretsIssued` (`kind=file`), `FileRestoreFinished`, `FileRestoreCancelRequested` (libellés ajoutés au front pour le journal d'audit).
- Tests : agent (`FileRestoreCommandsTests`, `FileRestorerTests` avec faux restic et vrai restic, `RunCoordinatorTests`, `BrowsingContractTests`, `AgentOptionsTests`), domaine (`FileRestoreTests`), serveur (`FileRestoreTests` : même agent, autre agent, refus avant l'agent, agent sans `restoreDirectory`, annulation).
- À valider à la main : restauration sur un agent Windows (chemins `/C/...`, droits du dossier), sur un vrai Google Drive.

### Notes de la sous-étape 7a-3

- Décisions validées le 2026-12-11 : page de détail d'un job `/jobs/:id` (onglets Snapshots et Restaurations) plutôt qu'un dialogue ; choix du snapshot d'une base inclus (liste au lieu d'un identifiant saisi) ; correctif du test E2E « expired session » livré à part (`fix/e2e-session-sse` : le flux SSE rouvert après la reconnexion, non compté par `trackApiRequests`, renvoyait la page vers la connexion avant le clic).
- Front : `src/snapshots/` (`snapshotsApi` : hooks TanStack Query, `failureOf` sur les codes stables ; `SnapshotList`, `SnapshotBrowser` qui réutilise `FileList`, `Breadcrumb` et `SelectionPanel` en style POSIX, `SnapshotDiff`, `FileRestoreDialog`, `FileRestoreProgress`, `FileRestoreList`, `JobDetailPage`). L'état affiché (filtre, snapshot parcouru, dossier, comparaison, onglet) est dans l'adresse. Le filtre « Bases » lit la liste complète et garde les snapshots portant un tag `bh-db:` (l'API exige une instance avec `kind=database`, réservé au dialogue de restauration de base). Les restaurations en cours sont relues toutes les 2 à 3 s (pas de SSE : pas de `PROGRESS` avant 07b). Statuts : `RestoreStatusBadge` des bases réutilisé.
- Tests : Vitest (`JobDetailPage.test.tsx` : liste et filtre, erreurs par code, comparaison dans l'ordre chronologique, navigation et sélection, restauration même agent et annulation, autre agent avec code obligatoire puis effacé après refus, refus de l'API, lecteurs sans restauration ; `RestoreDialog.test.tsx` : snapshots de la base). E2E avec deux vrais agents et un faux restic (`e2e/fake-restic.sh` : deux snapshots fixes, `ls`, `diff`, `restore` qui écrit l'arbre dans `--target` et peut être retenu pour l'annulation) : liste, filtre, comparaison, navigation, restauration sur le même agent (fichiers vérifiés sur disque dans le sous-dossier daté), sur l'autre agent avec un faux code puis le bon, annulation, historique, thème sombre et largeur téléphone, audit.
- À valider à la main : un snapshot réel d'un agent Windows dans l'interface (chemins `/C/...`), la durée de lecture d'un gros dépôt sur Google Drive.
