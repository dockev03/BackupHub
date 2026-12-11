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

- [ ] Restauration d'un fichier unitaire et d'un dossier sur Linux et Windows, contenu identique (sommes).
- [ ] Restauration hors `restoreDirectory` impossible (tests).
- [ ] Restauration vers un autre agent fonctionnelle ; les secrets du dépôt source ne restent pas dans le cache de l'agent cible (test).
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
