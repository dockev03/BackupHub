# Modèle de données

PostgreSQL via EF Core. Identifiants en UUID v7 (triables chronologiquement). Horodatages en UTC (`timestamptz`).

**Multi-tenant (ADR-0014)** : toutes les entités décrites ici appartiennent à un tenant et portent une colonne `TenantId` (uuid, non nul, indexée), y compris les entités filles, sauf mention contraire. Elle n'est pas répétée dans les tableaux. Les index uniques sont préfixés par `TenantId`. Exceptions : `Tenant` lui-même, `AuditEntry` (`TenantId` nullable pour les événements de plateforme) et les réglages de marque (`BrandSettings`, `BrandAsset`) qui restent globaux en v1. Trois index uniques sont globaux par nature : `EnrollmentToken.TokenHash`, `AgentCertificate.Thumbprint` et `User.ActivationTokenHash`, consultés avant que le tenant soit connu (le jeton, le certificat ou le lien le désignent).

## Diagramme

```
User ─────────────┐
                  │ 1..n
                  ▼
             AuditEntry

EnrollmentToken ──(consommé par)──> Agent ──1..n──> AgentCertificate
                                      │
                                      │ 1..n
                                      ▼
Destination ──1..n──> BackupJob ──1..n──> JobRun
                          ▲
                          │ (repository par agent+destination)
                     Repository
```

## Entités

### Tenant

| Champ | Type | Note |
|---|---|---|
| Id | uuid | |
| Name | text | |
| CreatedAt | timestamptz | |

En v1, il n'existe que le tenant par défaut et aucune interface ne permet d'en créer. Il est créé par la migration `AddTenants` avec un identifiant fixe (`Tenant.DefaultId`), comme les rôles : aucun indicateur `IsDefault` n'est nécessaire, l'identifiant le désigne sans ambiguïté.

### User (Identity)

Champs Identity standards + `TenantId`, `DisplayName`, `CreatedAt`, `LastLoginAt`. E-mail et nom d'utilisateur restent uniques sur toute l'instance : un compte appartient à un seul tenant. `TwoFactorEnabled` doit être vrai pour tout accès hors enrôlement 2FA. Rôles : `Admin`, `Viewer`.

Gestion des comptes (10c-2) : `DisabledAt` (compte désactivé par un administrateur, aucune connexion possible), `ActivationTokenHash` (empreinte SHA-256 hexadécimale du lien d'activation en attente, index unique, effacée à l'usage) et `ActivationExpiresAt`. Un compte sans mot de passe est « en attente d'activation » (création ou réinitialisation de la 2FA). Un seul lien actif par compte : en produire un nouveau remplace le précédent.

Passkeys (10c-1, ADR-0018) : table Identity `AspNetUserPasskeys` (schéma Identity version 3). Second facteur possible à la connexion ; le TOTP reste obligatoire.

### EnrollmentToken

| Champ | Type | Note |
|---|---|---|
| Id | uuid | |
| TokenHash | text | SHA-256 du jeton, le jeton clair n'est affiché qu'une fois |
| Label | text | ex. « VPS stacks » |
| CreatedBy | uuid -> User | |
| CreatedAt / ExpiresAt | timestamptz | |
| ConsumedAt | timestamptz? | |
| ConsumedByAgentId | uuid? | |

`ConsumedAt` sert de jeton de concurrence : deux enrôlements simultanés avec le même jeton n'en consomment qu'un. `CreatedBy` n'est pas une clé étrangère (l'historique survit au compte).

### Agent

| Champ | Type | Note |
|---|---|---|
| Id | uuid | attribué à l'enrôlement |
| Name | text | modifiable dans l'UI, défaut = hostname |
| Hostname, Os, OsVersion, Arch | text | |
| AgentVersion, ResticVersion, RcloneVersion | text | mis à jour à chaque `Hello` |
| AllowedRoots | text[] | reçu de l'agent, lecture seule |
| AvailableHooks | text[] | reçu de l'agent, lecture seule |
| Status | enum | `Active`, `Revoked` |
| LastSeenAt | timestamptz? | dernier heartbeat |
| EnrolledAt | timestamptz | |

L'état **en ligne / hors ligne** n'est pas stocké : il est calculé depuis le registre des connexions en mémoire et `LastSeenAt`.

### AgentCertificate

`Id`, `AgentId`, `Thumbprint` (SHA-256), `SerialNumber`, `NotBefore`, `NotAfter`, `RevokedAt?`. Plusieurs certificats par agent (renouvellements).

### Destination

| Champ | Type | Note |
|---|---|---|
| Id | uuid | |
| TenantId | uuid | filtre global (S19) |
| Name | text | 1 à 64 caractères, unique par tenant (sans tenir compte de la casse) |
| Type | enum | `GoogleDrive` (seul type v1), stocké en texte |
| RootFolder | text | chemin relatif dans le Drive (sans `/` initial ou final, ni `.` ni `..`), défaut `BackupHub` |
| Status | enum | `Pending` (client OAuth saisi, pas de token) ou `Connected` (token stocké) ; seule une destination `Connected` est utilisable par un job |
| EncryptedRcloneConfig | text | JSON `{clientId, clientSecret, scope, token?}` chiffré par Data Protection avec la sous-clé du tenant (purpose `destination-config`) ; Data Protection produit du texte, pas un `bytea` |
| OAuthNonceHash | text? | SHA-256 du nonce du `state` OAuth en cours ; effacé au premier callback (usage unique, ADR-0016) |
| CreatedAt / UpdatedAt | timestamptz | |

### Repository

Un dépôt Restic par couple (Agent, Destination).

| Champ | Type | Note |
|---|---|---|
| Id | uuid | |
| TenantId | uuid | filtre global (S19) |
| AgentId / DestinationId | uuid | unique ensemble |
| Path | text | `<RootFolder>/<agentId>`, figé à la création (le dossier racine de la destination ne peut plus changer) |
| EncryptedPassword | text | 32 octets aléatoires en base64url, chiffrés par Data Protection avec la sous-clé du tenant (purpose `repository-password`) ; Data Protection produit du texte |
| PasswordRevealedAt | timestamptz? | dernière révélation (TOTP, auditée) |
| CreatedAt | timestamptz | |
| InitializedAt | timestamptz? | premier run réussi qui a créé le dépôt (`restic init`), depuis 04d-1 |
| IntegrityEnabled, IntegrityIntervalDays, IntegritySubsetPercent, IntegrityFullMonthly | bool, int, int, bool | 07b (F20) : contrôle périodique, défauts actif, 7 jours (1 à 90), 5 % (0 à 100), complet mensuel désactivé |

Créé avec le premier job d'un couple (agent, destination), jamais supprimé par l'application en v1.

Un import de configuration (F45, ADR-0017) peut aussi le créer : il garde alors le chemin et le mot de passe de l'instance d'origine (`Path` sous le dossier racine de la destination, nom de dossier de 64 caractères au plus en lettres, chiffres, `-` et `_`), pour que les jobs importés retrouvent leurs sauvegardes.

### BackupJob

| Champ | Type | Note |
|---|---|---|
| Id | uuid | |
| TenantId | uuid | filtre global (S19) |
| AgentId / DestinationId | uuid | fixés à la création |
| Name | text | 1 à 64 caractères, unique par agent (sans tenir compte de la casse) |
| Enabled | bool | |
| Sources | jsonb | 1 à 64 sources typées (06a-1) : `[{"type":"path","path":"/srv"}]`. `path` : chemin absolu canonique, dans `Agent.AllowedRoots`. Les types `database` (06a-3, `instanceId`, `databases`) et `compose` (06c, `project`, `includeEnvFiles`) s'ajoutent au même tableau |
| Excludes | text[] | 0 à 128 motifs restic |
| Bandwidth | jsonb? | limite d'envoi (F12, 04d-2), null = illimité : limite par défaut en Kio/s (null = illimitée), fuseau IANA (défaut `Europe/Paris`), 0 à 16 plages `{ début, fin, jours, limite? }` (voir ci-dessous) |
| Cron | text? | 5 champs (Cronos, format standard), 128 caractères au plus, 5 minutes au moins entre deux exécutions ; null = job manuel (05a-1) |
| TimeZone | text | IANA, 64 caractères au plus, défaut `Europe/Paris` (05a-1) |
| CatchUp | bool | rattrapage d'une exécution manquée au redémarrage de l'agent, défaut vrai (05a-1) |
| KeepLast/Daily/Weekly/Monthly/Yearly | int | rétention, 0 à 10 000 chacun ; tous à 0 = tout garder (05a-1) |
| PruneMode | text | `Weekly` (défaut) ou `EachRun` : fréquence du `prune` après `forget` (05a-1) |
| PreHook / PostHook | text? | nom d'un hook présent dans `Agent.AvailableHooks` (64 caractères au plus) ; 05b |
| ContinueOnPreHookFailure | bool | sauvegarder malgré l'échec du pré-hook ; 05b |
| ConsistencyProject | text? | projet Compose arrêté pendant la sauvegarde (F04, 06c), 128 caractères au plus ; null = aucun |
| ConsistencyMaxStopSeconds | int | durée maximale d'arrêt, 60 à 21 600 s (défaut 1 800) ; 0 sans projet (06c) |
| Revision | int | 1 à la création, incrémenté à chaque modification |
| CreatedAt / UpdatedAt | timestamptz | |

**Planning et rétention (05a-1).** Colonnes plates du job ; les valeurs par défaut sont posées par la migration (pas dans le modèle EF, pour éviter la valeur sentinelle des booléens). La révision du planning d'un agent est l'empreinte (16 premiers octets du SHA-256, en hexadécimal) de la liste triée `jobId:revision` de ses jobs actifs et programmés.

**Limite d'envoi (`Bandwidth`, 04d-2).** Une plage va de `début` (inclus) à `fin` (exclu), en `HH:mm` dans le fuseau du job ; une fin qui n'est pas après le début franchit minuit (22:00 à 06:00) et la plage appartient aux jours de son **début** (sa partie après minuit tombe le lendemain). `jours` est un masque de jours (lundi à dimanche) ; absent, tous les jours. La limite d'une plage est en Kio/s ; absente, la plage est illimitée. Limites de 1 Kio/s à 1 Tio/s (1 073 741 824 Kio/s). Les plages ne se chevauchent pas (jours et heures confondus). La plage qui contient l'instant du démarrage d'un run l'emporte, sinon la limite par défaut s'applique. Stockage : colonne `jsonb` du job, sans table à part (l'entité `BandwidthRule` annoncée plus tôt n'existe pas).

### JobRun

| Champ | Type | Note |
|---|---|---|
| Id | uuid | `run_id` généré par l'agent |
| TenantId | uuid | filtre global (S19) |
| JobId / AgentId | uuid | pas de clé étrangère vers le job : un job supprimé garde son historique |
| Trigger | enum | `Scheduled`, `Manual`, `LocalTray` (lancé depuis le client de la machine, 09a) |
| Status | enum | `Running`, `Succeeded`, `Failed`, `Cancelled`, `Lost` |
| StartedAt / FinishedAt | timestamptz | heure de l'agent (heure du serveur si absente ou trop en avance) |
| LastSeenAt | timestamptz | heure serveur de la dernière nouvelle (événement, heartbeat qui nomme le run) |
| SnapshotId | text? | id Restic (run réussi) |
| FilesNew / FilesChanged / FilesUnmodified | bigint? | run réussi |
| DataAddedBytes / TotalBytesProcessed | bigint? | run réussi |
| DurationMs | bigint? | résumé restic, sinon écart entre début et fin |
| ErrorMessage | text? | message de l'agent, sans secret : erreur, ou avertissement d'un run réussi ; 1 024 caractères au plus |

Transitions (04d-1, idempotentes) : `Running` -> `Succeeded`, `Failed` ou `Cancelled` une seule fois ; un événement final sans début crée le run terminé. Statut `Lost` : run `Running` sans nouvelles depuis `BackupHub:Runs:LostAfter` (10 min par défaut) ; une nouvelle tardive le remet en `Running` ou le termine.

### AuditEntry

`Id`, `TenantId?` (`null` = événement de plateforme), `Timestamp`, `UserId?`, `AgentId?`, `Action` (enum texte), `Target`, `SourceIp`, `Success`, `Details` (jsonb, sans secret). Aucune mise à jour ni suppression via l'application.

## Règles métier clés

- Une entité ne référence que des entités de son propre tenant (job, agent, destination, dépôt...).

- Un job ne peut référencer que des sources situées dans `Agent.AllowedRoots` (vérifié côté serveur **et** côté agent).
- `PreHook`/`PostHook` doivent exister dans `Agent.AvailableHooks`.
- Un agent `Revoked` ne peut plus se connecter ; ses jobs sont désactivés, ses runs historiques conservés.
- Supprimer une destination est interdit tant qu'un job l'utilise ou qu'un dépôt y vit ; son dossier racine ne change plus dès qu'un dépôt y vit.

## Entités ajoutées par les phases suivantes

| Entité | Phase | Champs principaux |
|---|---|---|
| `AgentLabel` / `AgentLabelAssignment` | 02 | Groupe ou étiquette (F44) : `Kind` (`Group` ou `Tag`), `Name` (1 à 64 caractères, unique par tenant et par type sans tenir compte de la casse), `Color` (clé d'une palette fermée de 8 : `gray`, `orange`, `red`, `green`, `teal`, `blue`, `violet`, `pink`). 100 au plus par type et par tenant. `AgentLabelAssignment` (`AgentId`, `LabelId`, `TenantId`) porte la relation n-n ; supprimer un libellé le retire des agents |
| `BrandSettings` | 01 | Surcharges de `brand.json` enregistrées en base : une seule ligne, `Overrides` jsonb (clés plates, seulement les valeurs qui diffèrent de l'hérité), globale en v1 (ADR-0014) (W01, W02) |
| `BrandAsset` | 01 | Image téléversée : `Slot` (`Light`, `Dark`, `Icon`, `Favicon`, clé), type détecté, extension, `Data` bytea, date. Globale en v1 (ADR-0014) |
| `DatabaseInstance` | 06 | Fait en 06a-3 (F01) : `AgentId` (suppression en cascade avec l'agent), `Name` (1 à 64, unique par agent sans casse), `Engine` et `Mode` (texte), `ContainerId?` (mode conteneur seulement), `ComposeProject?`, `Host?` (mode distant seulement), `Port?`, `Username?`, `EncryptedPassword?` (clé du tenant, jamais renvoyé ; exige `Username`, sauf pour Redis), `CredentialsFromContainer` (mode conteneur, exclusif d'un mot de passe stocké), `FilePath?` (06d : SQLite seulement, mode local, chemin absolu de 4 096 caractères au plus, ni port, ni utilisateur, ni mot de passe), `Revision` (incrémentée à chaque modification, incluse dans la révision du planning de l'agent), `CreatedAt`, `UpdatedAt`. Une instance utilisée par un job ne peut pas être supprimée |
| `DatabaseRestore` | 06 | Fait en 06b (F22) : `AgentId` (clé étrangère, restreinte), `JobId`, `SourceInstanceId` et `TargetInstanceId` (sans clé étrangère : l'historique reste après une suppression), `Database` et `TargetDatabase` (64 caractères), `Snapshot` (`latest` ou identifiant, 64), `Overwrite`, `RequestedBy`, `Status` (texte : `Pending`, `Running`, `Succeeded`, `Failed`, `Cancelled`, `Lost`), `RequestedAt`, `StartedAt?`, `FinishedAt?`, `LastSeenAt`, `BytesRestored?`, `DurationMs?`, `Message?` (1 024, sans caractère nul). Fins idempotentes ; `Lost` comme un run (pending ou running sans nouvelles depuis `BackupHub:Runs:LostAfter`), une nouvelle tardive la reprend. Filtre de tenant (S19). La restauration de fichiers a son entité propre, `FileRestore` (07a-2) |
| `DockerDiscovery` | 06 | Fait en 06a-2 (F02) : `AgentId` (clé, suppression en cascade avec l'agent), `CollectedAt`, `DockerVersion`, `Truncated`, `Containers` jsonb (`containerId`, `name`, `image`, `engine`, `engineVersion?`, `composeProject?`, `port`, `hasCredentials`), `Projects` jsonb (`name`, `workingDir?`, `runningContainers`). Une ligne par agent, remplacée à chaque découverte ; jamais la valeur d'une variable d'environnement |
| `RepositoryStats` | 05 | Fait en 05b (F13) : `RepositoryId` (suppression en cascade), `CollectedAt`, `StoredBytes`, `UncompressedBytes`, `SnapshotCount`, `QuotaTotalBytes?`, `QuotaUsedBytes?`, `QuotaFreeBytes?`, `QuotaTrashedBytes?` (le compte entier, comme la console Google). Une ligne par mesure, gardée 90 jours |
| `IntegrityCheck` | 07 | Fait en 07b (F20) : `RepositoryId` (cascade), `JobId` (le job qui prête tag et secrets), `AgentId`, `ReadDataPercent`, `Trigger` (`Scheduled`, `Manual`), `RequestedBy?`, `Status` (texte : `Pending`, `Running`, `Succeeded`, `Failed`, `Cancelled`, `Lost`), `RequestedAt`, `StartedAt?`, `FinishedAt?`, `LastSeenAt`, `DurationMs?`, `Message?` (1 024), `Damaged?`, `ErrorCount?`, `BrokenPacks` et `Errors` (`text[]`, 20 au plus). Identifiant choisi par le serveur, repris comme `run_id`. Fins idempotentes, `Lost` comme `FileRestore`. Filtre de tenant (S19) |
| `FileRestore` | 07 | Fait en 07a-2 (F21, F25), remplace `RestoreOperation` prévue : `JobId`, `SourceAgentId` (l'agent du job) et `TargetAgentId` (celui qui restaure ; clés étrangères restreintes vers `Agent`), `SnapshotId` (8 à 64 chiffres hexadécimaux, jamais `latest`), `Paths` (`text[]`, 0 à 100 chemins de l'arbre du snapshot, vide = tout), `RequestedBy`, `Status` (texte : `Pending`, `Running`, `Succeeded`, `Failed`, `Cancelled`, `Lost`), `RequestedAt`, `StartedAt?`, `FinishedAt?`, `LastSeenAt`, `SecretsIssuedAt?` (secrets remis une seule fois, posé par une mise à jour conditionnelle), `RestoreDirectory?` (dossier choisi par l'agent, 1 024, gardé au premier signalement), `EntriesRestored?`, `BytesRestored?`, `DurationMs?`, `Message?` (1 024). Fins idempotentes, `Lost` comme `DatabaseRestore`. Filtre de tenant (S19) |
| `RestoreTest` | 07 | Fait en 07b (F23) : mêmes champs d'opération qu'`IntegrityCheck` (sans dépôt), `SampleSize` (1 à 100), `Passed?`, `SnapshotId?`, `CandidateFiles?`, `Files` (jsonb : `snapshotId`, `path`, `size`, `result` = `identical`, `verified`, `different` ou `missing`), `TemporaryFilesLeft`. Planning sur `BackupJob` : `RestoreTestEnabled` (défaut vrai), `RestoreTestIntervalDays` (7, de 1 à 90), `RestoreTestSampleSize` (10), sans changer la révision du job |
| `DeletionRequest` | 07 | Fait en 07b (F26) : mêmes champs d'opération, statut initial `Scheduled` (délai de grâce, annulable), `SnapshotIds` (`text[]`, 1 à 100 identifiants complets), `EffectiveAt`, `MinimumAgeDays` (au moment de la demande), `CancelledBy?`. Envoyée par la passe de maintenance après `EffectiveAt` (`Pending`), remise en `Scheduled` si l'agent ne la prend pas |
| `ProtectionSettings` | 07 | Fait en 07b (S15) : une ligne par tenant (`TenantId` clé), `MinimumRetentionDays?` (1 à 365, null = 7), `DeletionGraceHours?` (1 à 720, null = 24), `UpdatedAt` |
| `NotificationChannel` | 08 | Fait en 08a : `Type` (texte : `Email`, `Webhook`, `Discord`, `Slack`, `Telegram`, `Ntfy`, `UptimeKuma`, `Healthchecks`, inchangeable), `Name` (1 à 100), `Enabled`, `IsDefault` (un seul par tenant, le canal e-mail des alertes de job, non supprimable), `Settings` jsonb en clair (`recipients` : 10 adresses au plus, e-mail seulement ; `chatId` : Telegram), `ProtectedSecrets` (URL et jeton chiffrés avec la clé du tenant, jamais renvoyés), `UrlHost` (hôte seul, affiché), `HasToken`, `CreatedAt`, `UpdatedAt`. Un canal utilisé par une règle ne peut pas être supprimé |
| `NotificationRule` | 08 | Fait en 08a : `Name` (100), `Event` (texte : `RunFailed`, `RunSucceeded`, `JobLate`, `AgentOffline`, `CertificateExpiring`, `QuotaNearlyFull`, `IntegrityFailed`, `RestoreTestFailed`, `DeletionRequested`, `Anomaly`, `WeeklyReport` en 08b-2), `ChannelId` (restreinte), `Enabled`, `Filter` jsonb (`agentIds`, `groupIds`, `jobIds`, 50 au plus chacun ; vide = tout), `Recipients` (`text[]`, canal e-mail seulement ; vide = ceux du canal), `Threshold?` (minutes, jours ou pourcentage selon l'événement), `CooldownMinutes` (0 à 1 440, défaut 30), `GroupSeconds` (0 à 3 600), `NotifyRecovery`, `OwnerJobId?` (règle d'un job, F36 : supprimée avec lui, unique par job et événement), `CreatedAt`, `UpdatedAt` |
| `NotificationDelivery` | 08 | Fait en 08a, remplace `MailMessage` (05c) : `ChannelId?` et `RuleId?` (mis à null à la suppression), `ChannelType` et `ChannelName` (figés), `Event` (y compris `Recovered`, `AgentOnline`, `Test`), `Items` jsonb (1 à 20 modèles de données, nettoyés, S12), `Recipients` (`text[]`, figés), `Status` (`Pending`, `Sent`, `Failed`), `Attempts`, `NextAttemptAt`, `GroupUntil?`, `LastError?` (code court, 512), `CreatedAt`, `SentAt?`. Oubliée après `HistoryRetention` |
| `NotificationEmission` / `NotificationCondition` | 08 | Fait en 08a. Émission : (`RuleId`, `EventKey`) unique, rend l'envoi idempotent et mesure le délai minimal par (`RuleId`, `Event`, `SubjectKey`). Condition : (`RuleId`, `Event`, `SubjectKey`) unique, `OpenedAt` ; un échec, un retard, un agent hors ligne, un certificat ou un espace signalé reste ouvert jusqu'à sa fin (reprise) |
| `MessageTemplate` | 08 | Fait en 08b-1 (W03) : `Event` (tous les événements, `Test` compris), `Locale` (`fr`, `en`), `Kind` (`Email` : `Subject` 500, `Html` 64 Kio et `Text` ; `Text` : `Text` 16 Kio seul, pour Discord, Slack, Telegram et ntfy), `UpdatedAt`. Seuls les modèles personnalisés sont enregistrés, un au plus par (tenant, événement, langue, type) ; sans ligne, le modèle par défaut du serveur s'applique |
| `JobAnomaly` | 08 | Fait en 08b-2 (F35), remplace `AnomalyBaseline` prévue (la référence est recalculée à chaque run sur les 20 derniers succès, rien à stocker) : `JobId`, `RunId`, `AgentId` (restreinte), `Metric` (texte : `DataAdded`, `Duration`), `Value`, `Usual` (octets ou millisecondes), `Ratio?`, `DetectedAt`. (`RunId`, `Metric`) unique. Filtre de tenant (S19) |
| `NotificationSettings` | 08 | Fait en 08b-2 (F33, F35) : une ligne par tenant (`TenantId` clé), `ReportDay` (texte), `ReportHour`, `ReportTimeZone` (IANA, 64), `AnomalyFactor` (2 à 20), `LastReportAt?` (dernier créneau envoyé), `UpdatedAt`. Sans ligne : lundi 8 h, `Europe/Paris`, facteur 5 |
| `JobTemplate` | 10 | Fait en 10a-1 (F40) : `Name` (64, unique par tenant sans tenir compte de la casse), `Description?` (500), `Parameters` jsonb (10 au plus : `Name` identifiant de 32 caractères, `DefaultValue?`), `Definition` jsonb (mêmes champs que la création d'un job sans agent ni destination : sources, exclusions, bande passante, planning, rétention, hooks, alertes, cohérence Docker ; `{parametre}` autorisé dans les chemins, projets et exclusions), `CreatedAt`, `UpdatedAt`. 100 au plus par tenant. Les 4 modèles fournis ne sont pas stockés (identifiants fixes, lecture seule). Aucun lien n'est gardé entre un modèle et les jobs créés depuis lui |
| `AgentUpdatePackage` | 10 | Fait en 10b-2 (F41), remplace `AgentRelease` prévue (pas d'URL : le paquet est servi par le serveur) : `Product` (64), `Version` (`X.Y.Z`), `Rid` (`linux-x64`, `linux-arm64`, `win-x64`), `SizeBytes`, `Sha256` (calculée à l'envoi), `Signature` (fichier `.minisig`, 2 048), `UploadedBy`, `UploadedAt`. (`TenantId`, `Product`, `Version`, `Rid`) unique. Fichier dans `<DataDirectory>/updates/<tenant>/<id>`. Filtre de tenant (S19) |
| `AgentUpdate` | 10 | Fait en 10b-2 (F41) : `AgentId` (clé restreinte), `PackageId` (sans clé : l'historique reste après suppression du paquet), `FromVersion`, `ToVersion`, `Status` (texte : `Pending`, `Downloading`, `Installing`, `Succeeded`, `RolledBack`, `Rejected`, `Failed`), `Reason?` (code stable, 64), `RequestedBy`, `RequestedAt`, `LastSeenAt`, `FinishedAt?`. Identifiant choisi par le serveur, repris par l'agent. Un état ne recule jamais, un état final ne change plus ; `Failed` (`timed_out`) sans nouvelles depuis `BackupHub:Updates:StaleAfter`. Filtre de tenant (S19). Le déploiement par groupe est décrit ci-dessous (10b-3) |
| `AgentUpdateRollout` | 10 | Fait en 10b-3 (F41) : `PackageId`, `Status` (`Running`, `Completed`, `Halted`, `Cancelled`), `WaveSize` (1 à 50), `PilotFirst`, `HaltOnFailure`, `RequestedBy`, `RequestedAt`, `FinishedAt?`, `Reason?`. Filtre de tenant (S19) |
| `AgentUpdateRolloutTarget` | 10 | Fait en 10b-3 : clé `RolloutId` + `AgentId`, `Wave` (0 = pilote), `State` (`Waiting`, `Started`, `Skipped`), `UpdateId?` (l'`AgentUpdate` créé au départ de la vague), `SkipReason?`. Une cible ignorée n'est pas un échec |
| `EmailSettings` | 05 | Serveur SMTP, une ligne par tenant (`TenantId` est la clé) : `Host`, `Port` (587 par défaut), `Security` (`None`, `StartTls`, `SslOnConnect`), `Username?`, `PasswordProtected?` (chiffré), `FromAddress`, `FromName?`, `UpdatedAt`. Filtre de tenant (S19) |
| `AlertThresholds` | 05 | Seuils d'alerte, une ligne par tenant (`TenantId` est la clé) : `QuotaWarningPercent?`, `LateFactor?`, `UpdatedAt` ; null = défaut du serveur. Filtre de tenant (S19) |
| `JobEmailAlert` | 05 | Remplacée en 08a par trois `NotificationRule` du job (`OwnerJobId`) : `RunFailed` (défaut actif), `RunSucceeded` (défaut inactif), `JobLate` (défaut actif), avec les destinataires du job. `BackupJob` garde `AlertLateAfterHours?` et `LateNotifiedAt?` |

L'export de configuration (F45, 10a-2) n'ajoute aucune entité : le fichier `.bhcfg` (format décrit par ADR-0017) n'est jamais conservé par le serveur. Il contient les entités de configuration ci-dessus (marque, destinations, dépôts, instances de bases, jobs, modèles, canaux, règles hors règles de job, modèles de messages, paramètres de notification, SMTP, seuils, groupes et étiquettes), jamais la CA, les comptes, les agents ni l'historique.

### Prévu après la v1.0 (phases 11 à 13, rien n'existe dans le code)

- `MobileState` (phase 12) : dernier état remonté par un mobile (batterie, charge, réseau, préférences locales).
- `Agent` gagnera `Platform` (`Linux`, `Windows`, `MacOS`, `Android`, `IOS`) et `Kind` (`Connected` pour les agents à flux permanent, `Mobile` pour les agents à synchronisation par réveils).
- `JobRun.Trigger` gagnera `MobileOpportunistic`. Les vérifications d'intégrité et les tests de restauration ont leurs propres entités et n'y figurent pas.
