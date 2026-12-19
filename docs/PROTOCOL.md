# Protocole serveur <-> agent

Contrat de référence pour `src/BackupHub.Contracts/*.proto`. Toute évolution du protocole met à jour ce document dans le même commit.

## Principes

- **gRPC sur HTTP/2**, port dédié, TLS.
- L'agent **initie toutes les connexions**. Le serveur n'appelle jamais l'agent directement : il lui envoie des requêtes sur le flux bidirectionnel ouvert par l'agent.
- Chaque requête serveur -> agent porte un `correlation_id` ; l'agent répond avec le même identifiant. Le serveur applique un timeout par type de requête.
- **Versionnement** : `protocol_version` envoyé dans `Hello`. Le serveur refuse une version majeure incompatible avec un message explicite.
- **Jeu de commandes fermé** : l'agent rejette tout type de message inconnu (`oneof` non reconnu) avec `ERROR_UNSUPPORTED`.

## Services

```proto
syntax = "proto3";
package backuphub.v1;

// Accessible SANS certificat client. Seul point d'entrée non mTLS.
service Enrollment {
  rpc Enroll (EnrollRequest) returns (EnrollResponse);
}

// mTLS obligatoire. Identité de l'agent = certificat client.
service AgentGateway {
  // Flux principal, ouvert en permanence par l'agent.
  rpc Connect (stream AgentMessage) returns (stream ServerMessage);

  // Récupération des secrets d'un job au moment de l'exécution.
  rpc GetJobSecrets (GetJobSecretsRequest) returns (GetJobSecretsResponse);

  // Secrets d'une restauration de base en attente ou en cours (06b).
  rpc GetRestoreSecrets (GetRestoreSecretsRequest) returns (GetJobSecretsResponse);

  // Renouvellement du certificat avant expiration.
  rpc RenewCertificate (RenewCertificateRequest) returns (RenewCertificateResponse);

  // Configuration rclone d'une destination, pour le TestDestination en attente (phase 04).
  rpc GetDestinationSecrets (GetDestinationSecretsRequest) returns (GetDestinationSecretsResponse);

  // Paquet d'une mise à jour en attente de cet agent, par morceaux de 1 Mio (10b-2).
  rpc DownloadUpdate (DownloadUpdateRequest) returns (stream UpdateChunk);
}
```

## Enrôlement

```proto
message EnrollRequest {
  string enrollment_token = 1;  // jeton à usage unique fourni à l'installation
  bytes  csr_der = 2;           // CSR PKCS#10 généré localement par l'agent
  AgentInfo info = 3;
}

message EnrollResponse {
  string agent_id = 1;          // UUID attribué par le serveur
  bytes  certificate_der = 2;   // certificat signé par la CA interne
  bytes  ca_certificate_der = 3;// pour épingler la CA côté agent
}

message AgentInfo {
  string hostname = 1;
  string os = 2;                // "linux" | "windows"
  string os_version = 3;
  string arch = 4;              // "x64" | "arm64"
  string agent_version = 5;
  string restic_version = 6;
  string rclone_version = 7;
}
```

Erreurs : jeton inconnu, expiré ou déjà consommé -> `PERMISSION_DENIED` avec message générique (ne pas révéler lequel des trois). Requête de certificat invalide (signature, clé faible) ou `AgentInfo` invalide -> `INVALID_ARGUMENT`, le jeton reste utilisable. Trop de tentatives depuis une même adresse -> `RESOURCE_EXHAUSTED`.

Le certificat signé ne reprend ni le sujet ni les extensions de la requête : `CN` = `agent_id`, EKU client auth. L'agent appartient au tenant du jeton.

### Vérification de la CA avant l'envoi du jeton

L'agent reçoit à l'installation l'URL du serveur, le jeton et l'**empreinte SHA-256 de la CA** interne. Les piles TLS retirent la racine auto-signée de la chaîne envoyée par le serveur : le certificat du canal agents embarque donc la CA (certificat DER) dans une **extension privée non critique**, OID `1.2.840.113556.1.8000.2554.5940.327.48164.16833.46061.6962874.6474770`. Avant d'appeler `Enroll`, pendant la poignée de main TLS, l'agent :

1. extrait la CA de cette extension ;
2. compare son SHA-256 à l'empreinte fournie (comparaison à temps constant) ;
3. vérifie que le certificat du serveur est signé par cette CA, valide, et que le nom (IP ou DNS) correspond.

Si l'une de ces étapes échoue, la connexion est coupée et le jeton n'est jamais envoyé. Après l'enrôlement, l'agent épingle `ca_certificate_der` et ne fait plus confiance qu'à cette CA. Implémentation de référence : `AgentChannelTrust` (`BackupHub.Contracts`).

## Flux principal `Connect`

### Messages agent -> serveur

```proto
message AgentMessage {
  oneof payload {
    Hello            hello = 1;            // premier message obligatoire
    Heartbeat        heartbeat = 2;        // toutes les 30 s par défaut
    CommandResponse  response = 3;         // réponse à une requête serveur
    JobEvent         job_event = 4;        // progression / fin d'un run
    UpdateEvent      update_event = 5;     // progression / fin d'une mise à jour (10b-2)
  }
}

message Hello {
  uint32 protocol_version = 1;
  AgentInfo info = 2;
  repeated string allowed_roots = 3;       // racines locales, pour affichage UI
  repeated string available_hooks = 4;     // noms des hooks déclarés localement
  string schedule_revision = 5;            // révision du planning appliqué (05a-1 : 32 hex, vide sinon)
}

message Heartbeat {
  int64 timestamp_unix_ms = 1;
  repeated DiskUsage disks = 2;
  string running_run_id = 3;               // vide si aucun run en cours
}

message DiskUsage {
  string mount_point = 1;
  uint64 total_bytes = 2;
  uint64 free_bytes = 3;                   // <= total_bytes
}

message JobEvent {
  string run_id = 1;                       // généré par l'agent (UUID v7)
  string job_id = 2;
  JobEventType type = 3;                   // STARTED | PROGRESS | SUCCEEDED | FAILED | CANCELLED
  int64 timestamp_unix_ms = 4;
  RunTrigger trigger = 5;                  // SCHEDULED = 1 | MANUAL = 2 | DATABASE_RESTORE = 3 (06b) | FILE_RESTORE = 4 (07a-2) | INTEGRITY_CHECK = 5, RESTORE_TEST = 6, SNAPSHOT_DELETION = 7 (07b) | LOCAL_TRAY = 8 (09a) ; hors sauvegardes, run_id = identifiant de l'opération
  ProgressInfo progress = 6;               // si PROGRESS, 1 par seconde au plus
  RunSummary summary = 7;                  // si SUCCEEDED
  string error_message = 8;                // si FAILED, ou avertissement d'un SUCCEEDED ; sans secret
  string restore_directory = 9;            // FILE_RESTORE : dossier choisi par l'agent, sur chaque événement (07a-2)
  IntegrityResult integrity = 10;          // INTEGRITY_CHECK, sur SUCCEEDED (07b)
  RestoreTestReport restore_test = 11;     // RESTORE_TEST, sur SUCCEEDED (07b)
}

message ProgressInfo {                     // compteurs seulement, jamais un nom de fichier
  double percent_done = 1;                 // 0 à 1
  int64 files_done = 2;
  int64 total_files = 3;
  int64 bytes_done = 4;
  int64 total_bytes = 5;
  int64 error_count = 6;
  int64 seconds_elapsed = 7;
  int64 seconds_remaining = 8;
}

message RunSummary {                       // ligne summary de restic
  string snapshot_id = 1;
  int64 files_new = 2;
  int64 files_changed = 3;
  int64 files_unmodified = 4;
  int64 data_added_bytes = 5;
  int64 total_files_processed = 6;
  int64 total_bytes_processed = 7;
  int64 duration_ms = 8;
  bool incomplete = 9;                     // code 3 de restic : fichiers illisibles
  int64 unreadable_files = 10;
  bool repository_initialized = 11;        // ce run a créé le dépôt
  bool pruned = 12;                        // 05b : la rétention de ce run a lancé un prune (le serveur mesure alors le dépôt)
}
```

Les `JobEvent` produits hors connexion sont gardés par l'agent et rejoués à la reconnexion, dans l'ordre. Le serveur les traite de façon **idempotente** (clé `run_id` + `type`). Depuis 05a-3, cette file est **sur disque** (10 000 événements au plus, le plus ancien abandonné au-delà) et survit à un redémarrage de l'agent ; les événements écrits juste avant une fin de flux sont renvoyés (« Exécution hors ligne »). Les `PROGRESS` ne sont jamais gardés hors connexion, et un `PROGRESS` plus récent remplace celui qui attend encore.

Le serveur répond à `Hello` par `Welcome`. Erreurs du flux : `Hello` absent en premier, `AgentInfo`, racines, hooks ou heartbeat invalides, message inattendu -> `INVALID_ARGUMENT` ; version majeure incompatible -> `FAILED_PRECONDITION` avec la version parlée par le serveur ; certificat absent, d'une autre CA, inconnu, révoqué ou agent non `Active` -> `UNAUTHENTICATED` (fatal pour l'agent) ; flux remplacé par une connexion plus récente du même agent -> `ABORTED` ; agent révoqué pendant que son flux est ouvert -> `UNAUTHENTICATED` (« Agent revoked. »), envoyé dès la révocation ; aucun message reçu pendant `BackupHub:Agents:OfflineAfter` (90 s par défaut) -> `UNAVAILABLE`, le flux est fermé et l'agent passe hors ligne.

Côté serveur : l'état « en ligne » est la présence d'un flux ouvert dans le registre. Le délai `OfflineAfter` est réarmé à chaque message (`Hello`, `Heartbeat`) : une machine coupée ou un réseau perdu sans fermeture TCP fait passer l'agent hors ligne en 90 s au plus ; un arrêt propre de l'agent, immédiatement. La révocation écrit d'abord en base puis ferme le flux, et `Connect` relit le statut de l'agent après son inscription au registre : un agent révoqué entre son `Hello` et cette inscription ne garde pas son flux.

Côté agent : keepalive HTTP/2 (PING après 15 s de silence, réponse attendue sous 5 s) ; `Welcome` attendu 30 s au plus et vérifié (même `agent_id` que le certificat, même version majeure, intervalle de 5 s à 10 min). `console_url` n'est gardée qu'en mémoire, pour le client de bureau, et seulement si c'est une adresse http(s) absolue sans identifiants de 2 048 caractères au plus ; sinon elle est ignorée (avertissement journalisé sans la valeur), sans couper le flux. Seul `UNAUTHENTICATED` est fatal : l'agent s'arrête sans nouvelle tentative (code de sortie `4`). `FAILED_PRECONDITION` reconnecte au délai maximal ; `ABORTED`, coupure réseau, keepalive sans réponse, serveur non reconnu et fin du flux reconnectent avec le backoff ci-dessous, remis à zéro après chaque `Welcome` valide.

### Messages serveur -> agent

```proto
message ServerMessage {
  string correlation_id = 1;
  oneof payload {
    Welcome           welcome = 2;          // réponse à Hello
    ListDirectory     list_directory = 3;
    SyncSchedule      sync_schedule = 4;    // définition complète des jobs de l'agent
    RunJobNow         run_job_now = 5;      // phase 04 : réponse RunAccepted, puis JobEvent
    CancelRun         cancel_run = 6;       // phase 04 : réponse Ack, puis JobEvent CANCELLED
    RestoreFiles      restore_files = 7;    // 07a-2 : restic restore vers un sous-dossier de restoreDirectory (F21, F25) ; RunAccepted, puis JobEvent

    TestDestination   test_destination = 9; // phase 04 : rclone lsd sur une destination
    GetRepositoryStats get_repository_stats = 10; // 05b : restic stats + rclone about (F13)
    DiscoverDocker    discover_docker = 11; // 06a-2 : conteneurs de bases et projets Compose (F02)
    RestoreDatabase   restore_database = 12; // 06b : restic dump d'une base vers une instance (F22) ; RunAccepted, puis JobEvent
    ListSnapshots     list_snapshots = 13;  // 07a-1 : snapshots d'un job (F21), voir « Snapshots »
    ListSnapshotDirectory list_snapshot_directory = 14; // 07a-1 : un niveau d'un dossier d'un snapshot
    DiffSnapshots     diff_snapshots = 15;  // 07a-1 : comparaison de deux snapshots (F24)
    CheckRepository   check_repository = 16; // 07b : restic check (F20) ; RunAccepted, puis JobEvent
    VerifyRestore     verify_restore = 17;  // 07b : test de restauration (F23) ; RunAccepted, puis JobEvent
    ForgetSnapshots   forget_snapshots = 18; // 07b : suppression de snapshots après délai de grâce (F26) ; RunAccepted, puis JobEvent
    UpdateAgent       update_agent = 19;    // 10b-2 : installer un paquet signé (F41) ; Ack, puis UpdateEvent
  }                                         // le numéro 8 n'est pas utilisé
}

message GetRepositoryStats {
  string job_id = 1;                    // le dépôt est celui de ce job ; aucun secret, voir GetJobSecrets
}

message TestDestination {
  string destination_id = 1;            // aucun secret : voir GetDestinationSecrets
}

message ListDirectory {
  string path = 1;              // chemin absolu ; vide = liste des racines autorisées
  uint32 page_size = 2;         // borné côté agent (max 500)
  string page_token = 3;
}

message Welcome {
  string agent_id = 1;                  // issu du certificat client
  uint32 protocol_version = 2;          // version parlée par le serveur
  uint32 heartbeat_interval_seconds = 3;
  int64 server_time_unix_ms = 4;
  uint64 certificate_renewal_window_seconds = 5;  // renouveler quand il reste moins que cette durée
  string console_url = 6;               // BackupHub:PublicUrl, ouverte par le client de bureau ; vide = non configurée
}

message SyncSchedule {                  // 05a-1 : réponse Ack
  string revision = 1;                  // 32 caractères hexadécimaux minuscules
  repeated JobDefinition jobs = 2;      // TOUS les jobs de l'agent (remplace ce qu'il connaissait)
}

message RunJobNow {
  JobDefinition job = 1;
}

message CancelRun {
  string run_id = 1;                    // celui de RunAccepted
}

message JobDefinition {                 // 04c-2 : champs 1 à 5 et 11 ; 04d-2 : 13 ; 05a-1 : 6 à 8 et 14 ; 05b : 9, 10 et 15 ; 06a-1 : 16 ; tags plus tard
  string job_id = 1;
  string name = 2;
  bool   enabled = 3;
  reserved 4;                           // 06a-1 : ancien repeated string sources (chemins), remplacé par 16
  repeated string excludes = 5;         // motifs restic --exclude
  string cron = 6;                      // expression cron 5 champs ; vide : job à la demande seulement
  string timezone = 7;                  // IANA, ex. "Europe/Paris", lu sur l'horloge de l'agent
  RetentionPolicy retention = 8;        // absente ou tout à 0 : tout est conservé
  string pre_hook = 9;                  // 05b : NOM d'un hook local, ou vide
  string post_hook = 10;                // 05b : NOM d'un hook local, ou vide
  string destination_id = 11;
                                        // le numéro 12 n'est pas utilisé
  BandwidthLimit bandwidth = 13;        // 04d-2 : limite d'envoi (F12), absente = illimité
  bool catch_up = 14;                   // 05a-1 : rattraper une exécution manquée au démarrage
  bool continue_on_pre_hook_failure = 15; // 05b : sauvegarder malgré l'échec du pré-hook (avertissement)
  repeated JobSource sources = 16;      // 06a-1 : 1 à 64 sources typées (voir « Sources typées (phase 06) »)
}

message RetentionPolicy {               // restic forget --tag bh-job:<job_id> --keep-* (seuls les nombres > 0)
  uint32 keep_last = 1;
  uint32 keep_daily = 2;
  uint32 keep_weekly = 3;
  uint32 keep_monthly = 4;
  uint32 keep_yearly = 5;
  PruneMode prune_mode = 6;             // WEEKLY (défaut) | EACH_RUN
  uint32 keep_within_days = 7;          // 07b (S15) : âge minimal du tenant, --keep-within=<N>d sur toute rétention ; 0 = 7 jours, borné à 365
}
```

### Réponses

```proto
message CommandResponse {
  string correlation_id = 1;
  ResponseStatus status = 2;            // OK | ERROR_INVALID | ERROR_FORBIDDEN_PATH |
                                        // ERROR_NOT_FOUND | ERROR_BUSY | ERROR_UNSUPPORTED | ERROR_DISABLED | ERROR_INTERNAL
                                        // | ERROR_DESTINATION (phase 04 : l'outil a tourné, la destination a refusé)
  string message = 3;                   // lisible, sans secret
  oneof result {
    DirectoryListing directory = 4;
    Ack ack = 5;                        // phase 04 : succès sans donnée
    RunAccepted run_accepted = 6;       // phase 04 : réponse à RunJobNow
    RepositoryStatsResult repository_stats = 7; // 05b : réponse à GetRepositoryStats
    DockerDiscoveryResult docker_discovery = 8; // 06a-2 : réponse à DiscoverDocker
    SnapshotList snapshots = 9;         // 07a-1 : réponse à ListSnapshots
    DirectoryListing snapshot_directory = 10; // 07a-1 : réponse à ListSnapshotDirectory
    SnapshotDiff snapshot_diff = 11;    // 07a-1 : réponse à DiffSnapshots
  }
}

message RepositoryStatsResult {         // 05b (F13)
  uint64 stored_bytes = 1;              // restic stats --mode raw-data : total_size (compressé, dédupliqué)
  uint64 uncompressed_bytes = 2;        // total_uncompressed_size
  uint64 snapshot_count = 3;
  optional uint64 quota_total_bytes = 4;   // rclone about --json ; absents si la destination ne les donne pas
  optional uint64 quota_used_bytes = 5;    // Google Drive : tout le compte (Gmail, Photos compris)
  optional uint64 quota_free_bytes = 6;
  optional uint64 quota_trashed_bytes = 7;
}

message Ack {}

message RunAccepted {
  string run_id = 1;                    // UUID v7 généré par l'agent
}

message DirectoryListing {
  string path = 1;                      // chemin demandé ; vide pour la liste des racines
  repeated FsEntry entries = 2;
  string next_page_token = 3;           // vide sur la dernière page
}

message FsEntry {
  string name = 1;                      // nom du fichier ; chemin absolu de la racine dans la liste des racines
  FsEntryType type = 2;                 // FILE | DIRECTORY | SYMLINK | OTHER
  int64 size_bytes = 3;                 // 0 pour un dossier ou un lien
  int64 modified_unix_ms = 4;           // 0 si inconnue
  bool readable = 5;
}
```

Dans le `.proto`, les valeurs d'énumération portent le préfixe de leur type (`RESPONSE_STATUS_OK`, `FS_ENTRY_TYPE_FILE`...) et la valeur `0` est `..._UNSPECIFIED`. `TestDestination`, `Ack` et `ERROR_DESTINATION` (9) existent depuis la sous-étape 04a-2.

### Runs (`RunJobNow`, `CancelRun`)

Depuis la sous-étape 04c-2 (côté agent) et 04d-1 (envoi par le serveur, stockage des `JobRun`).

- **Un run à la fois par agent, sans file d'attente** (décision 04c) : un `RunJobNow` reçu pendant un run, même pour le même job, reçoit `ERROR_BUSY`. Le run ne prend aucune des 4 places de requêtes : la réponse `RunAccepted { run_id }` part dès le démarrage, la suite arrive en `JobEvent` (`STARTED`, `PROGRESS`, puis `SUCCEEDED`, `FAILED` ou `CANCELLED`, déclencheur `MANUAL`).
- **Refus immédiats** : `JobDefinition` absente ou `job_id` qui n'est pas un GUID -> `ERROR_INVALID` ; job désactivé -> `ERROR_DISABLED`. Les sources et exclusions sont contrôlées par l'exécuteur (liens résolus, voir PHASE-04, notes 4c-1) : un refus termine le run en `FAILED` avec un message citant la source.
- **Secrets** : `GetJobSecrets` est appelé sur le canal du flux qui a reçu `RunJobNow`. Le run survit ensuite à une reconnexion ; ses événements partent sur le flux courant.
- **`Heartbeat.running_run_id`** : le run en cours, vide sinon ; il disparaît après la mise en file de l'événement final.
- **`CancelRun`** : `run_id` qui n'est pas un GUID -> `ERROR_INVALID` ; autre que le run en cours (ou run terminé) -> `ERROR_NOT_FOUND` ; sinon `Ack`, puis `CANCELLED`. Sous Linux et macOS, restic reçoit `SIGINT` (il libère son verrou et arrête rclone) puis l'arbre de processus est tué après 10 s ; sous Windows, l'arbre est tué aussitôt. Le dépassement d'un timeout tue toujours aussitôt. L'arrêt du service agent annule de même le run en cours.
- **Côté serveur (04c-2)** : `job_event` est accepté à tout moment après `Hello` et journalisé (run, job, type ; jamais le message d'erreur) ; un événement illisible (`run_id` ou `job_id` qui n'est pas un GUID, type ou déclencheur inconnu ou non renseigné) est ignoré et journalisé en `Warning`, **le flux reste ouvert**.

#### Limite d'envoi (F12, 04d-2)

```proto
message BandwidthLimit {
  int32 default_kib_per_second = 1;     // hors de toute plage ; 0 = illimité
  string time_zone = 2;                 // identifiant IANA
  repeated BandwidthWindow windows = 3; // 16 au plus, sans chevauchement
}

message BandwidthWindow {
  int32 start_minute = 1;               // minutes depuis minuit, 0 à 1439, inclus
  int32 end_minute = 2;                 // exclu ; pas après le début : franchit minuit
  int32 days = 3;                       // masque, bit 0 = lundi ... bit 6 = dimanche
  int32 kib_per_second = 4;             // 0 = illimité dans la plage
}
```

- **Calcul par l'agent, une fois, au démarrage du run** (`BandwidthPlan`) : l'heure de démarrage est lue dans `time_zone` (changement d'heure suivi) ; la première plage qui contient l'instant (jour et minute) donne la limite, sinon `default_kib_per_second`. Le résultat est passé à `restic backup --limit-upload=<Kio/s>` (jamais à `snapshots` ni `init`) et ne change pas pendant le run : un run commencé de jour reste limité après 19 h.
- **Rien n'est cru sur parole** : une plage dont une borne sort de 0 à 1439 ou dont début et fin sont égaux est ignorée ; une limite de 0 ou moins veut dire illimitée, une limite au-delà de 1 Tio/s est ramenée à 1 Tio/s ; un fuseau inconnu de la machine fait ignorer les plages (seule la limite par défaut s'applique, avertissement au journal). Le contrat ne porte que des nombres et le fuseau : le serveur ne peut pas faire passer une option restic (`BrowsingContractTests`).
- **Validation côté serveur** (`BandwidthLimit.TryCreate`, 400 avec le champ `bandwidth` ou `bandwidth.windows[i]`) : limite de 1 Kio/s à 1 Tio/s, 16 plages au plus, heures `HH:mm`, début différent de la fin, jours `mon` à `sun` ou `weekdays` (lundi à vendredi), `weekend` (samedi et dimanche), `everyday`, fuseau IANA connu du serveur, pas de chevauchement. Toutes les erreurs sont rendues ensemble.

#### Lecture des runs (04d-2)

- **`GET /api/v1/runs?jobId=&agentId=&pageSize=&pageToken=`** (tout utilisateur connecté) : les runs du tenant, du plus récent au plus ancien (`StartedAt` puis `Id` décroissants), filtrés au besoin par job et/ou par agent (un identifiant d'un autre tenant ne correspond à rien). Réponse `{ items, nextPageToken }` ; `pageSize` vaut 50 par défaut, de 1 à 200 (400 sinon) ; `nextPageToken` (nul sur la dernière page) est un curseur opaque à renvoyer tel quel dans `pageToken` (400 s'il n'a pas été émis par le serveur). Pagination par clé : pas de doublon ni de trou si un run arrive entre deux pages.
- **`GET /api/v1/runs/{id}`** : le run, 404 s'il est inconnu ou d'un autre tenant. Champs : `id`, `jobId`, `agentId`, `trigger`, `status`, `startedAt`, `finishedAt`, `snapshotId`, `filesNew`, `filesChanged`, `filesUnmodified`, `dataAddedBytes`, `totalBytesProcessed`, `durationMs`, `errorMessage`. Pas de lien vers le job : le nom d'un job supprimé n'est plus connu.

#### Envoi et stockage côté serveur (04d-1)

- **`POST /api/v1/jobs/{id}/run`** (administrateurs) : le serveur envoie `RunJobNow` avec la `JobDefinition` du job (complète : planning, rétention, hooks par nom, sources typées, cohérence Docker ; **aucun secret**) à l'agent du job, dans le tenant de la session, et attend la réponse pendant `CommandTimeout`. `RunAccepted` -> **202** (`{ runId }`, en-tête `Location: /api/v1/runs/{runId}`) et le `JobRun` est créé aussitôt (`Running`, `Manual`). Refus : job inconnu ou d'un autre tenant -> 404 ; job désactivé (vérifié avant l'envoi, ou `ERROR_DISABLED`) -> 409 `job_disabled` ; `ERROR_BUSY` (un run est en cours) -> 409 `run_in_progress` ; agent hors ligne ou flux fermé -> 409 `agent_offline` ; timeout -> 504 ; file pleine -> 503 ; autre refus ou réponse illisible (`run_id` qui n'est pas un GUID, `Ack` au lieu de `RunAccepted`, `RunAccepted` joint à une erreur) -> 502 `agent_error`.
- **`POST /api/v1/runs/{id}/cancel`** (administrateurs) : run inconnu ou d'un autre tenant -> 404 ; run qui n'est pas `Running` -> 409 `run_not_running` sans rien envoyer ; sinon `CancelRun` : `Ack` -> **202** (le run se termine par `CANCELLED`), `ERROR_NOT_FOUND` (l'agent ne fait plus tourner ce run) -> 409 `run_not_running` ; les autres échecs comme ci-dessus.
- **Audit** : `RunStarted` et `RunCancelRequested` dès que la requête a atteint le flux de l'agent (`Success` = accepté ; `Details.jobId`, `Details.runId`, `Details.result`).
- **Stockage idempotent** (clé `run_id` + type) : `STARTED` crée le run ou ne change rien ; `SUCCEEDED`, `FAILED` et `CANCELLED` le terminent une seule fois (un deuxième événement final est ignoré) ou le créent terminé si son début a été perdu ; `RunAccepted` et `STARTED` peuvent arriver dans les deux ordres (une création concurrente perd sur la clé primaire et s'applique au gagnant). `PROGRESS` n'est pas stocké. L'heure d'un événement est celle de l'agent, sauf si elle est absente ou à plus de 5 min dans le futur (heure du serveur). Le message (erreur, ou avertissement d'un run réussi) est borné à 1 024 caractères et n'est jamais journalisé. Un `SUCCEEDED` avec `repository_initialized` date `Repository.InitializedAt` (la première fois).
- **Contrôle d'appartenance** : un événement n'est enregistré que pour un job de l'agent du certificat, dans son tenant ; un run déjà connu doit avoir le même job et le même agent. Sinon l'événement est ignoré et journalisé en `Warning`, **le flux reste ouvert** (S3, S19). Un run déjà connu reste mis à jour si son job a été supprimé depuis (l'historique est gardé).
- **État `Lost`** : chaque événement et chaque `Heartbeat` dont `running_run_id` désigne le run en mettent à jour `LastSeenAt`. Toutes les minutes, le serveur passe en `Lost` les runs `Running` sans nouvelles depuis `BackupHub:Runs:LostAfter` (10 min par défaut, de 2 min à 24 h), tenant par tenant, en une seule instruction (une fin enregistrée entre-temps n'est jamais écrasée). Une nouvelle tardive l'emporte : un `Heartbeat` qui nomme le run, ou un nouveau `STARTED`, le remet en `Running` ; un événement final le termine.

#### Relais vers le navigateur (04e)

Le serveur relaie les événements d'un run au navigateur sur le flux SSE `GET /api/v1/events` (ADR-0015), événement `run`, uniquement aux sessions du tenant du run : `{ runId, jobId, agentId, kind, status, at, progress }`. `kind` vaut `started` (à `RunAccepted` et au `STARTED` de l'agent), `progress` (chaque `PROGRESS`, avec `progress` : `percentDone` de 0 à 1, `filesDone`, `totalFiles`, `bytesDone`, `totalBytes`, `errorCount`, `secondsElapsed`, `secondsRemaining`) ou `finished` (`status` : `Succeeded`, `Failed` ou `Cancelled`). Ni nom de fichier, ni message d'erreur, ni tenant n'y figurent : l'API de lecture reste la seule source du détail. Une progression n'est relayée que pour un run connu, `Running` et de l'agent du certificat ; les nombres sont ramenés à des valeurs saines.

L'agent ne répond pas à un message sans `correlation_id` ou dont l'identifiant dépasse 64 caractères (journalisé). Il traite 4 requêtes à la fois au plus ; au-delà, `ERROR_BUSY`. Un message serveur dont le `oneof` est inconnu (protocole plus récent) reçoit `ERROR_UNSUPPORTED`.

### Planning (`SyncSchedule`, 05a-1)

- **Contenu** : la définition complète de **tous** les jobs de l'agent (activés ou non), jamais un secret ni une commande. Un job absent de la liste est supprimé pour l'agent. `RunJobNow` porte la même `JobDefinition`.
- **Révision** : SHA-256 des couples (`job_id`, `Revision` du job) triés par identifiant, 32 premiers caractères hexadécimaux. Toute modification d'un job incrémente sa révision, un ajout ou une suppression change l'ensemble : rien n'est stocké pour elle. Un agent sans job a la révision `e3b0c44298fc1c149afbf4c8996fb924`.
- **Envoi** : à la connexion, après `Welcome`, si `Hello.schedule_revision` n'est pas la révision courante ; après chaque création, modification ou suppression d'un job de l'agent (moins de 5 s s'il est connecté). En arrière-plan, une tâche par agent : les demandes arrivées pendant un envoi sont fusionnées en un passage de plus, qui relit les jobs (l'agent finit toujours avec le dernier ensemble, dans l'ordre). Agent hors ligne : rien n'est gardé, le planning part à sa connexion suivante. Échec (timeout, refus) : journalisé, repris à la connexion suivante.
- **Agent** : vérifie la forme (révision de 32 caractères hexadécimaux minuscules, 1 000 jobs au plus, identifiants GUID uniques) puis remplace son planning et répond `Ack` ; sinon `ERROR_INVALID` et l'ancien planning reste. Depuis 05a-2, le planning accepté est écrit sur disque (`schedule.bin` dans le dossier de données, le message tel que reçu, `0600`, écriture atomique) et relu au démarrage : sa révision est annoncée dans `Hello` (une reconnexion ou un redémarrage sans changement ne renvoie rien). Un fichier illisible est ignoré : révision vide, le serveur renvoie le planning. Les sources restent contrôlées contre les racines locales au moment du run (S4).
- **Fin de flux pendant un envoi** (05a-2) : quand l'agent ferme son flux, le serveur ne prend plus de requête mais laisse finir l'écriture en cours (5 s au plus) ; l'appel se termine sans erreur. Un planning non accusé parce que l'agent s'est déconnecté est repris à sa connexion suivante, comme pour un agent hors ligne.
- **Validation côté serveur** (Cronos, le même analyseur que l'agent) : exactement 5 champs (pas de macro `@daily` ni de secondes), 128 caractères au plus, fuseau IANA connu (64 caractères au plus), au moins une exécution possible, et **au moins 5 minutes entre deux exécutions** (vérifié sur 4 000 occurrences ou 400 jours à partir d'une date fixe). Rétention : nombres de 0 à 10 000, mode `weekly` ou `eachRun`.
- **Changement d'heure** (Cronos) : une heure sautée au printemps s'exécute une fois au moment du changement (02:30 le 29 mars 2026 à Paris -> 03:00) ; une heure répétée à l'automne s'exécute une fois ; une expression à intervalle (`*/5`) garde son intervalle en temps réel.

#### Exécution sur l'agent (05a-2)

- **Horloge** : chaque job activé qui a un `cron` est exécuté selon l'horloge de l'agent, dans son fuseau (`timezone`), avec Cronos comme le serveur. Un job dont le cron ou le fuseau est illisible sur la machine n'est pas programmé (avertissement dans le journal de l'agent), les autres le sont. L'ordonnanceur regarde l'horloge au moins une fois par minute (une horloge système déplacée est vue dans ce délai).
- **File** : un seul run à la fois par agent. Un job qui arrive à échéance pendant un run attend dans une file qui le garde **une seule fois** (une échéance pendant un run du même job n'est pas doublée) ; la file se vide dans l'ordre à la fin de chaque run. Un job désactivé, devenu à la demande ou supprimé quitte la file. `RunJobNow` reste refusé par `ERROR_BUSY` pendant un run.
- **Rattrapage** : au démarrage de l'agent seulement, un job avec `catch_up` est exécuté **une fois** si une échéance est tombée depuis sa dernière réussite locale (ou, sans réussite, depuis sa réception par l'agent), quel que soit le nombre d'échéances manquées. Sans `catch_up`, il reprend à l'échéance suivante. L'historique local (`job-state.json` : réception, dernière réussite, dernier prune) est propre à l'agent, `0600`, et oublie les jobs retirés du planning.
- **Déclencheur** : les `JobEvent` d'un run programmé portent `SCHEDULED` ; le serveur crée le `JobRun` à son premier événement (pas de `RunAccepted`, pas d'audit de lancement).
- **Secrets** : demandés par `GetJobSecrets` sur le flux ouvert au moment du run. Serveur injoignable (pas de flux, `UNAVAILABLE` ou `DEADLINE_EXCEEDED`) : le run utilise le cache local chiffré (« Exécution hors ligne », 05a-3) ; sans entrée en cache, il se termine en `FAILED` (« The server is unreachable: the job secrets are not available. »), gardé dans la file des événements, et la dernière réussite ne change pas.

#### Exécution hors ligne (05a-3)

- **Cache des secrets** (ADR-0005, SECURITY.md S5) : `job-secrets.bin` dans le dossier de données (propriétaire seul, écriture atomique), une entrée par job, la réponse `GetJobSecrets` chiffrée. Linux et macOS : AES-256-GCM, nonce aléatoire, clé aléatoire de 32 octets propre à l'agent dans `secrets.key` (`0600`, créée au premier usage) ; Windows : DPAPI portée machine. Données associées : version du format et identifiant du job (une entrée déplacée vers un autre job ne s'ouvre pas).
- **Alimentation** : chaque réponse valide de `GetJobSecrets` (run programmé ou manuel) remplace l'entrée du job, **seulement pour un job du planning courant**. Pas d'expiration (décision 05a-3) : un serveur arrêté longtemps ne bloque pas les sauvegardes.
- **Usage** : seulement si le serveur est injoignable (pas de flux, `UNAVAILABLE`, `DEADLINE_EXCEEDED`). Un refus du serveur (`PERMISSION_DENIED`, `FAILED_PRECONDITION`) supprime l'entrée et fait échouer le run : le cache ne contredit jamais une réponse du serveur. Une entrée illisible (fichier altéré, autre clé) est supprimée.
- **Invalidation** : entrée supprimée quand son job quitte le planning (à la réception d'un `SyncSchedule`, et au démarrage d'après le planning stocké) ; fichier et clé supprimés quand l'agent reçoit `UNAUTHENTICATED` (révocation). Un agent coupé du réseau ne voit pas sa révocation : risque résiduel accepté (ADR-0005).
- **File des `JobEvent`** : `job-events.bin` (propriétaire seul) garde les événements non transmis (hors `PROGRESS`), 10 000 au plus (environ une semaine de runs toutes les 5 minutes), le plus ancien abandonné au-delà. Un événement est ajouté au fichier à sa publication ; son retrait après écriture sur le flux est regroupé (1 s au plus). Au démarrage, la file est relue dans l'ordre et le fichier réécrit (un enregistrement coupé par un arrêt brutal termine le fichier, les précédents sont gardés).
- **Livraison au moins une fois, sans doublon d'historique** : une écriture réussie sur le flux ne prouve pas la réception. Quand le flux se termine autrement que par l'arrêt de l'agent (erreur, fermeture, renouvellement du certificat), les événements écrits dans les 5 dernières minutes repassent en tête de file, dans leur ordre (décision 05a-3, option A). Le serveur les enregistre de façon idempotente (`run_id` + type) : un renvoi ne change pas l'historique.
- **Rétention** (après un backup réussi, y compris avec fichiers illisibles, et pour un run manuel comme programmé) : si au moins un `keep_*` est supérieur à 0, `restic forget --tag bh-job:<job_id> --group-by=tags --keep-<n>=... --keep-within=<N>d`. `--group-by=tags` met les snapshots de chemins du job dans un groupe (un job dont les sources changent garde son compte) et chaque base ou projet Compose dans le sien. `--keep-within=<N>d` garde toujours les snapshots plus jeunes que le seuil du tenant (`RetentionPolicy.keep_within_days`, 7 jours par défaut, SECURITY.md S15). `--prune` est ajouté à chaque run (`EACH_RUN`) ou si le dernier prune réussi de ce job date de 7 jours ou plus (`WEEKLY`, défaut, aussi pour `UNSPECIFIED`), avec la limite d'envoi du run. Délai : 10 min pour `forget` seul, aucun avec `--prune` (annulable). Un échec, un dépassement ou une annulation de la rétention laisse le run `SUCCEEDED` avec un avertissement dans `error_message` (« Snapshot created, but the retention failed: ... ») : le snapshot existe, la réussite suivante réessaie.

### Hooks (05b)

- **Déclaration** : seulement dans `agent.json` (`hooks` : nom -> `command`, `timeoutSeconds`), annoncés par nom dans `Hello.available_hooks` (SECURITY.md S4). Nom : 1 à 64 caractères `[A-Za-z0-9._-]`, commençant par une lettre ou un chiffre.
- **Référence** : `JobDefinition.pre_hook` et `post_hook` portent un **nom**, jamais une commande. Le serveur refuse à l'enregistrement du job un nom mal formé (400, erreur par champ `hooks.preHook`, `hooks.postHook`) ou absent des hooks annoncés par l'agent (400, `code` `hook_unknown`, `hooks` : les noms inconnus). L'agent revérifie au moment du run : un nom qu'il ne déclare pas fait échouer le pré-hook (« Pre-hook 'x' is not declared in agent.json on this machine. »).
- **Exécution** : la commande déclarée, sans argument ni shell ajouté par l'agent, dans un environnement construit de zéro (SECURITY.md S5) : les variables de base du système, `PATH` fixe (Linux, macOS : `/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin` ; Windows : dossiers système), `BACKUPHUB_JOB_ID`, `BACKUPHUB_RUN_ID` et, pour le post-hook, `BACKUPHUB_RUN_STATUS` (`succeeded`, `failed` ou `cancelled`). Aucun secret. Délai : `timeoutSeconds` du hook, puis arrêt de l'arbre de processus.
- **Pré-hook** : avant les secrets et restic. Échec (code non nul, délai dépassé, lancement impossible, nom non déclaré) : run `FAILED` sans sauvegarde, `error_message` « Pre-hook 'x' failed with exit code N. Output: ... » ; avec `continue_on_pre_hook_failure`, la sauvegarde a lieu et le message devient un avertissement du `SUCCEEDED`. Annulation pendant le pré-hook : le hook est arrêté, le run se termine `CANCELLED`.
- **Post-hook** : après la sauvegarde et la rétention, quel que soit le résultat (y compris pré-hook en échec ou annulation), avant l'envoi de l'événement final. Il n'est pas interrompu par l'annulation du run, seulement par son délai ou l'arrêt de l'agent. Son échec ne change pas le statut du run : il s'ajoute en avertissement à `error_message`.
- **Sortie** : la fin de la sortie d'erreur (à défaut, de la sortie standard), caractères de contrôle retirés, dans `error_message` (1 024 caractères au plus pour tout le message) ; la sortie plus longue (64 Kio) va au journal local de l'agent.

### Espace et quota (`GetRepositoryStats`, 05b, F13)

- **Agent** : demande les secrets du job (`GetJobSecrets`), puis `restic --no-lock stats --mode raw-data --json` et `rclone about <racine de la destination> --json` (même environnement fermé que les runs). Refus `ERROR_BUSY` pendant un run ; dépôt absent (code 10 de restic) : `ERROR_NOT_FOUND` ; échec de restic : `ERROR_INTERNAL` (message masqué). Un échec de `rclone about` ne fait pas échouer la mesure : le quota est simplement absent. Identifiant de job invalide : `ERROR_INVALID`.
- **Serveur** : mesure un dépôt **après chaque run `SUCCEEDED` dont `summary.pruned` est vrai**, et **une fois par jour** (`BackupHub:Storage:StatsInterval`) pour chaque dépôt initialisé dont l'agent est connecté ; une passe toutes les heures met en file les mesures dues (une seule en attente par job). Un agent occupé ou hors ligne est simplement repris à la passe suivante. Délai : `BackupHub:Agents:RepositoryStatsTimeout` (25 min). Les mesures sont gardées 90 jours.
- **API** : `GET /api/v1/destinations/storage` (tout utilisateur) : `warningPercent`, `trendDays` (30) et, par destination, `storedBytes` (somme de la dernière mesure de chaque dépôt), quota (`quotaTotalBytes`, `quotaUsedBytes`, `quotaFreeBytes`, `quotaTrashedBytes` : la mesure la plus récente qui en porte un, null sinon), `usedPercent`, `warning` (au-delà de `BackupHub:Storage:QuotaWarningPercent`, 85 % par défaut), `collectedAt`, `repositories` (dernière mesure de chacun) et `trend` (un point par jour mesuré). `POST /api/v1/repositories/{id}/stats/refresh` (administrateurs, audité `RepositoryStatsRequested`) : 202, la mesure part en arrière-plan ; 404 ; 409 avec `code` `repository_not_initialized`, `agent_offline` ou `no_job`.

#### API (05a-1)

- **`GET/POST/PUT /api/v1/jobs`** : champs `schedule` (`{ cron, timeZone, catchUp }`, null = à la demande ; `catchUp` vrai par défaut) et `retention` (`{ keepLast, keepDaily, keepWeekly, keepMonthly, keepYearly, pruneMode }`, absente = tout conservé, `pruneMode` `weekly` par défaut). Comme les autres champs, un `PUT` sans `schedule` ou sans `retention` les retire. Erreurs de validation par champ : `schedule.cron`, `schedule.timeZone`, `retention.keepLast`... Lecture : `nextRunAt`, la prochaine exécution d'un job activé et planifié calculée par le serveur (l'agent suit sa propre horloge).
- **`POST /api/v1/schedules/preview`** (`{ cron, timeZone }`, tout utilisateur connecté, ne modifie rien) : `{ cron, timeZone, occurrences }`, l'expression normalisée et ses 5 prochaines exécutions en UTC ; 400 avec les mêmes erreurs par champ. Le front n'embarque aucune bibliothèque cron.

### Découverte Docker (`DiscoverDocker`, 06a-2, F02)

```proto
message DiscoverDocker {}

enum DbEngine { DB_ENGINE_UNSPECIFIED = 0; DB_ENGINE_MARIADB = 1; DB_ENGINE_MYSQL = 2;
                DB_ENGINE_POSTGRESQL = 3; DB_ENGINE_MONGODB = 4; DB_ENGINE_REDIS = 5;
                DB_ENGINE_SQLITE = 6; } // 06d : jamais découvert, fichier sur l'hôte de l'agent

message DockerDiscoveryResult {
  string docker_version = 1;                       // version du démon
  repeated DockerDatabaseContainer containers = 2; // 200 au plus, par nom
  repeated DockerComposeProject projects = 3;      // 100 au plus, par nom
  bool truncated = 4;                              // conteneurs ou projets laissés de côté (bornes)
}
message DockerDatabaseContainer {
  string container_id = 1;     // identifiant complet, 64 chiffres hexadécimaux minuscules
  string name = 2;             // sans le '/' initial
  string image = 3;
  DbEngine engine = 4;
  string engine_version = 5;   // tag de l'image ; vide s'il est absent ou vaut latest
  string compose_project = 6;  // label com.docker.compose.project ; vide hors Compose
  uint32 port = 7;             // port dans le conteneur
  bool has_credentials = 8;    // l'environnement NOMME une variable d'identifiants exploitable (jamais sa valeur)
}
message DockerComposeProject {
  string name = 1;
  string working_dir = 2;      // label com.docker.compose.project.working_dir ; vide s'il manque
  uint32 running_containers = 3;
}
```

- **Agent** : `ERROR_DISABLED` **avant de lancer quoi que ce soit** si `docker.enabled` est faux dans `agent.json` (S10). Sinon, CLI `docker` lancée sans shell, environnement vide, 30 s par commande, trois commandes figées seulement : `docker version --format {{.Server.Version}}`, `docker ps --quiet --no-trunc`, puis `docker inspect --type container --format <modèle figé> <id>...` (50 identifiants par appel, 500 conteneurs inspectés au plus ; seuls des identifiants complets de 64 chiffres hexadécimaux venus de `ps` sont passés). Le modèle d'`inspect` ne fait sortir que l'identifiant, le nom, l'image, les deux labels Compose, les ports exposés et les **noms** des variables d'environnement (`split` des modèles Go de Docker) : la valeur d'une variable ne quitte jamais le processus `docker` ; l'agent coupe en plus tout ce qui suit un `=`. Un conteneur dont l'identifiant, le nom, l'image ou le projet ne respecte pas les règles ci-dessous est écarté (compté dans le journal). Échecs : CLI introuvable, démon injoignable ou délai dépassé : `ERROR_INTERNAL` avec un message fixe ; une découverte déjà en cours : `ERROR_BUSY`.
- **Registre local** : chaque découverte réussie remplace en bloc le registre des conteneurs de bases (`docker-containers.json` du dossier de données, relu au démarrage avec les mêmes contrôles). Une source `DatabaseSource` en mode conteneur (06a-3) ne peut viser qu'un conteneur de ce registre, par son identifiant (S10).
- **Règles** (vérifiées par l'agent puis par le serveur) : identifiant `^[0-9a-f]{64}$` ; nom `^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$` ; image `^[A-Za-z0-9][A-Za-z0-9._/:@-]{0,254}$` ; version (tag) `^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}$` ; projet `^[a-z0-9][a-z0-9_-]{0,127}$` ; dossier de travail absolu (Unix ou `X:\`), 4 096 caractères, sans caractère de contrôle (sinon vide) ; port 1 à 65 535. Le serveur refuse une réponse entière qui en sort (502 `agent_error`).
- **Moteurs** : dernier segment du dépôt de l'image (sans tenir compte de la casse) : `mariadb` ; `mysql`, `mysql-server` ; `postgres`, `postgresql`, `postgis` ; `mongo`, `mongodb` ; `redis`. Port : celui du moteur s'il est exposé ou si rien ne l'est, sinon le plus petit port TCP exposé. Identifiants exploitables : un jeu complet de variables présentes (une variante `_FILE` vaut la variable), voir `DATABASES.md`.
- **Serveur** : délai `BackupHub:Agents:DockerDiscoveryTimeout` (7 min, de 1 min à 30 min). Seule une réponse valide remplace la découverte enregistrée de l'agent (`DockerDiscovery`, une ligne par agent).
- **API** : `GET /api/v1/agents/{id}/docker` (tout utilisateur connecté) : `{ agentId, collectedAt, dockerVersion, truncated, containers: [{ containerId, name, image, engine, engineVersion, composeProject, port, hasCredentials }], projects: [{ name, workingDir, runningContainers }] }`, `engine` parmi `mariadb`, `mysql`, `postgresql`, `mongodb`, `redis` ; 404 (agent inconnu, ou `code` `not_discovered`). `POST /api/v1/agents/{id}/docker/discover` (administrateurs, audité `DockerDiscoveryRequested`) : 200 avec la découverte ; 404 ; 409 `agent_offline` ou `docker_disabled` ; 503 `agent_busy` (`Retry-After`) ; 504 `agent_timeout` ; 502 `docker_error` (message de l'agent dans `detail`) ou `agent_error`. Pas de découverte automatique : elle se fait à la demande.

### Restauration de base (`RestoreDatabase`, 06b, F22)

```proto
message RestoreDatabase {
  string restore_id = 1;                // UUID choisi par le serveur, repris comme run_id
  string job_id = 2;                    // le job dont le dépôt porte le snapshot
  string source_instance_id = 3;        // l'instance sauvegardée (tag bh-db:<source>/<base>)
  string database = 4;
  string snapshot = 5;                  // "latest" ou identifiant (8 à 64 chiffres hexadécimaux minuscules)
  DatabaseSource target = 6;            // paramètres de l'instance cible, sans liste de bases
  string target_database = 7;
  bool overwrite = 8;                   // confirmé par l'administrateur (nom saisi + TOTP)
}

message GetRestoreSecretsRequest { string restore_id = 1; }
```

- **Réponse immédiate** : `RunAccepted { run_id = restore_id }`, puis des `JobEvent` (`STARTED`, puis `SUCCEEDED`, `FAILED` ou `CANCELLED`, déclencheur `DATABASE_RESTORE`, `job_id` = le job de la requête). `SUCCEEDED` porte `summary.total_bytes_processed` (octets lus par le client) et `summary.duration_ms`. Pas de `PROGRESS`. Le battement de cœur nomme la restauration en cours dans `running_run_id`.
- **Refus** : `ERROR_INVALID` (identifiants, cible, noms ou snapshot hors règle ; cible égale à la source sans `overwrite` ; moteur Redis ou SQLite, restaurés à la main, 06d) ; `ERROR_BUSY` (un run ou une restauration en cours : un seul créneau) ; `ERROR_UNSUPPORTED` (agent sans restauration). Un refus de la configuration locale (client absent, Docker non autorisé) arrive en `FAILED` après `RunAccepted`, avant `GetRestoreSecrets`.
- **Fichier lu** : dérivé par l'agent, `/<moteur>/<source>/<base>.sql` (`.dump` pour PostgreSQL, `.archive` pour MongoDB) ; le serveur n'envoie aucun chemin.
- **`GetRestoreSecrets`** : même réponse que `GetJobSecrets` pour le dépôt du job, `database_passwords` limité à l'instance cible (l'agent refuse la réponse entière sinon). Restauration inconnue, d'un autre agent ou terminée : `PERMISSION_DENIED` ; dépôt ou cible inutilisable : `FAILED_PRECONDITION`. Jamais mis en cache par l'agent. Chaque appel est audité (`RestoreSecretsIssued`).
- **Serveur** : une restauration non prise par l'agent passe `failed` avec la raison ; sans nouvelles pendant le délai des runs, `lost` (le balayage des runs perdus la couvre). Fin auditée (`DatabaseRestoreFinished`). Détails dans `DATABASES.md`, « Mise en oeuvre (06b) ». Annulation (06e) : `POST /api/v1/databases/restores/{restoreId}/cancel` envoie `CancelRun` avec l'identifiant de la restauration (créneau unique de l'agent), audit `DatabaseRestoreCancelRequested`.

### Snapshots (`ListSnapshots`, `ListSnapshotDirectory`, `DiffSnapshots`, 07a-1, F21, F24)

```proto
message ListSnapshots {
  string job_id = 1;
  SnapshotKind kind = 2;                // UNSPECIFIED (tous) | PATHS | DATABASE | COMPOSE
  string instance_id = 3;               // DATABASE : l'instance du tag bh-db
  string database = 4;                  // DATABASE : une base ; vide = toutes celles de l'instance
  string project = 5;                   // COMPOSE : un projet ; vide = tous
}
message SnapshotList { repeated SnapshotInfo snapshots = 1; bool truncated = 2; }
message SnapshotInfo {
  string id = 1; int64 time_unix_ms = 2; string hostname = 3; repeated string paths = 4; repeated string tags = 5;
  string parent = 6; optional int64 total_files_processed = 7; optional int64 total_bytes_processed = 8; optional int64 data_added_bytes = 9;
}
message ListSnapshotDirectory { string job_id = 1; string snapshot_id = 2; string path = 3; uint32 page_size = 4; string page_token = 5; }
message DiffSnapshots { string job_id = 1; string from_snapshot_id = 2; string to_snapshot_id = 3; }
message SnapshotDiff {
  repeated SnapshotChange changes = 1; bool truncated = 2;
  int64 changed_files = 3; int64 added_files = 4; int64 added_dirs = 5; int64 added_others = 6; int64 added_bytes = 7;
  int64 removed_files = 8; int64 removed_dirs = 9; int64 removed_others = 10; int64 removed_bytes = 11;
}
message SnapshotChange { string path = 1; SnapshotChangeKind kind = 2; } // ADDED | REMOVED | MODIFIED | TYPE_CHANGED | METADATA
```

- **Lectures seules, sans verrou** : `restic --no-lock snapshots --tag ...`, `ls -- <snapshot> <dossier>` (un niveau : sans `--recursive`), `diff -- <de> <à>`. Ni un run ni un prune ne sont bloqués ; une lecture pendant un prune peut échouer (la relancer). Secrets par `GetJobSecrets` avec un identifiant neuf (pas un run), comme `GetRepositoryStats`. Chaque lecture prend un des 4 créneaux de commandes de l'agent, jamais celui des runs.
- **Contrôles de l'agent avant les secrets** : `job_id` UUID ; snapshot de 8 à 64 chiffres hexadécimaux minuscules (pas `latest`) ; chemin `/` ou absolu en `/` (aussi pour un agent Windows : `/C/Users/...`), sans segment vide, `.` ou `..`, sans `/` final, NUL ni retour à la ligne, 4 096 caractères au plus ; jeton de page comme le navigateur de fichiers ; filtre cohérent avec son type (instance UUID pour `DATABASE`, base `[A-Za-z0-9_$][A-Za-z0-9_$-]{0,63}`, projet Compose validé comme en 06c). Sinon `ERROR_INVALID`.
- **Tags construits par l'agent** : `--tag bh-job:<job>` (plus `,bh-db:<instance>/<base>` ou `,bh-compose:<projet>` quand ils sont nommés : la virgule est un « et » pour restic) ; `PATHS` (ni `bh-db:` ni `bh-compose:`), une instance sans base et `COMPOSE` sans projet sont filtrés par l'agent. Un snapshot sans le tag du job est « introuvable » (`ERROR_NOT_FOUND`) : lu dans la première ligne de `ls`, et par `restic snapshots -- <de> <à>` avant `diff` (restic refuse tag et identifiants ensemble).
- **Réponses bornées** (sous 3 Mio, la taille max gRPC étant 4 Mo) : 1 000 snapshots au plus, les plus récents (`truncated`), 64 chemins et 16 tags par snapshot ; page de dossier de 200 entrées par défaut, 500 au plus, choisies au fil de la sortie de restic sans garder tout le dossier ; 10 000 modifications au plus (`truncated`), les statistiques comptant tout. Les entrées d'un dossier sont des `FsEntry` (`readable` toujours vrai), dossiers d'abord puis par nom.
- **Erreurs** : dépôt absent (code 10) ou snapshot inconnu : `ERROR_NOT_FOUND` ; chemin qui n'est pas un dossier : `ERROR_INVALID` ; identifiant court ambigu : `ERROR_INVALID` ; délai (4 min 30 s par commande) ou autre échec : `ERROR_INTERNAL` avec le message de restic sans secret.
- **API** (lecteurs et administrateurs ; job d'un autre tenant : 404) :
  - `GET /api/v1/jobs/{id}/snapshots?kind=all|paths|database|compose&instanceId=&database=&project=` : `{ snapshots: [{ id, shortId, time, hostname, paths, tags, parent, totalFilesProcessed, totalBytesProcessed, dataAddedBytes }], truncated }`. Dépôt pas encore créé : liste vide.
  - `GET /api/v1/jobs/{id}/snapshots/{snapshotId}/tree?path=&pageToken=` (chemin `/` par défaut) : même forme que le navigateur de fichiers. Audit `SnapshotBrowsed` agrégé par minute (utilisateur, job, snapshot, chemin, résultat).
  - `GET /api/v1/jobs/{id}/snapshots/diff?from=&to=` : `{ from, to, changes: [{ path, kind }], truncated, statistics: { changedFiles, addedFiles, addedDirs, addedOthers, addedBytes, removedFiles, removedDirs, removedOthers, removedBytes } }`, `kind` = `added`, `removed`, `modified`, `typeChanged` ou `metadata`. Audit `SnapshotsCompared` à chaque réponse de l'agent.
  - Codes : ceux du navigateur (`agent_offline` 409, `agent_timeout` 504, `agent_busy` 503, `agent_error` 502 avec le message de l'agent en `detail`), plus `snapshot_not_found` (404) et `invalid_request` (400). Forme refusée par le serveur avant l'agent : 400 (*validation problem*).

### Restauration de fichiers (`RestoreFiles`, 07a-2, F21, F25)

```proto
message RestoreFiles {
  string restore_id = 1;                // UUID choisi par le serveur, repris comme run_id
  string job_id = 2;                    // le job dont le dépôt porte le snapshot (celui de l'agent source)
  string snapshot_id = 3;               // 8 à 64 chiffres hexadécimaux minuscules, jamais "latest"
  repeated string paths = 4;            // 0 à 100 chemins de l'arbre du snapshot ; vide = tout le snapshot
}
```

- **Jamais en place** : le serveur n'envoie aucun dossier cible. L'agent crée `<restoreDirectory>/<aaaaMMjj-HHmmss UTC>-<8 premiers chiffres hexadécimaux de restore_id>`, neuf (échec s'il existe déjà), en `0700` sous Unix ; `restoreDirectory` est créé en `0700` s'il manque. Sans `restoreDirectory` dans `agent.json` : `ERROR_DISABLED`. `restoreDirectory` ne peut être ni `dataDirectory` ni un dossier qui le contient (refus au démarrage) ; un sous-dossier dédié de `dataDirectory`, comme celui des scripts d'installation, est accepté.
- **Contrôles de l'agent avant les secrets** : identifiants UUID, snapshot comme en 07a-1, chemins comme ceux de `ListSnapshotDirectory` sauf `/` lui-même, et jamais un caractère que restic lit comme motif dans `--include` (`* ? [ ] \`) ; doublons ignorés. Sinon `ERROR_INVALID`. `ERROR_BUSY` si un run ou une restauration occupe le créneau unique ; `ERROR_UNSUPPORTED` pour un agent sans restauration de fichiers.
- **Exécution** : `restic --no-lock snapshots -- <snapshot>` (délai des lectures de snapshots) vérifie d'abord que le snapshot existe, n'est pas ambigu et porte le tag `bh-job:<job>` (sinon `FAILED` « snapshot introuvable pour ce job ») ; puis `restic restore --target <dossier> [--include <chemin>]... -- <snapshot>`, **sans `--overwrite`** (le dossier est neuf), sans délai maximal (arrêt par `CancelRun`), avec les options globales des runs (`-r`, `-o rclone.program=`, `--json`). Les chemins restaurés gardent leur arborescence sous le dossier. Aucun chemin sélectionné présent dans le snapshot : le dossier vide est supprimé et la restauration échoue avec ce motif.
- **Réponse immédiate** : `RunAccepted { run_id = restore_id }`, puis des `JobEvent` (`STARTED`, puis `SUCCEEDED`, `FAILED` ou `CANCELLED`, déclencheur `FILE_RESTORE`), chacun avec `restore_directory`. `SUCCEEDED` porte `summary.total_files_processed` (fichiers et dossiers écrits), `summary.total_bytes_processed` et `summary.duration_ms`. Pas de `PROGRESS` (07b). Le battement de cœur nomme la restauration en cours dans `running_run_id`. `CancelRun { run_id = restore_id }` l'arrête ; ce qui est déjà écrit reste dans le dossier.
- **Autre agent (F25)** : l'agent cible restaure le dépôt du job d'un autre agent (machine perdue ou agent révoqué). `GetRestoreSecrets` n'est servi qu'à l'agent cible, pour une restauration `pending` ou `running`, **une seule fois** par restauration (le second appel : `PERMISSION_DENIED`), avec le dépôt et le mot de passe du job source, sans `database_passwords` (l'agent refuse la réponse entière sinon). Jamais mis en cache ni écrit sur disque par l'agent (ni `job-secrets.bin`, ni journal).
- **Serveur** : une restauration refusée par l'agent passe `failed` avec la raison ; sans nouvelles pendant le délai des runs, `lost`. Un événement d'un autre agent que la cible est ignoré. Le premier `restore_directory` reçu est gardé.
- **API** :
  - `POST /api/v1/jobs/{id}/snapshots/{snapshotId}/restore` (administrateur) `{ paths?, targetAgentId?, code? }` : `202` avec la restauration et `Location`. `targetAgentId` absent ou égal à l'agent du job : même agent. Autre agent : agent actif du même tenant et `code` TOTP obligatoire (absent : 400 ; faux : 400 `invalid_code`, compté pour le verrouillage du compte, `locked_out` 403 sinon).
  - `GET /api/v1/file-restores?jobId=&agentId=&limit=` (1 à 200, 50 par défaut ; `agentId` = source ou cible) et `GET /api/v1/file-restores/{id}` (lecteurs) : `{ id, jobId, sourceAgentId, targetAgentId, crossAgent, snapshotId, paths, status, requestedBy, requestedAt, startedAt, finishedAt, restoreDirectory, entriesRestored, bytesRestored, durationMs, message }`, `status` = `pending`, `running`, `succeeded`, `failed`, `cancelled` ou `lost`.
  - `POST /api/v1/file-restores/{id}/cancel` (administrateur) : `202`, ou `409 restore_not_running`.
  - Codes : `agent_offline` (409), `run_in_progress` (409), `restore_disabled` (409), `agent_too_old` (409), `restore_target_not_found` (404, aussi pour un agent d'un autre tenant), `agent_revoked` (409, cible révoquée ; une source révoquée reste lisible), `agent_timeout` (504), `agent_error` (502). Forme refusée avant l'agent (snapshot `latest`, motif, `/`, plus de 100 chemins) : 400 (*validation problem*). Job d'un autre tenant : 404.
- **Audit** : `FileRestoreRequested` (acceptée ou refusée, motif, job, snapshot, agents source et cible, `crossAgent`, nombre de chemins ; jamais les chemins ni le code), `RestoreSecretsIssued` (`kind=file`, `crossAgent`, agent source), `FileRestoreFinished` (statut, dossier en cible), `FileRestoreCancelRequested`.

### Intégrité, test de restauration et suppression (`CheckRepository`, `VerifyRestore`, `ForgetSnapshots`, 07b, F20, F23, F26)

```proto
message CheckRepository {
  string check_id = 1;                  // UUID choisi par le serveur, repris comme run_id
  string job_id = 2;                    // un job du dépôt : son tag et ses secrets
  uint32 read_data_percent = 3;         // 0 : structure seule ; 1 à 100 : --read-data-subset=N%
}

message VerifyRestore {
  string test_id = 1;                   // UUID choisi par le serveur, repris comme run_id
  string job_id = 2;
  uint32 sample_size = 3;               // 1 à 100 fichiers tirés par l'agent
}

message ForgetSnapshots {
  string deletion_id = 1;               // UUID choisi par le serveur, repris comme run_id
  string job_id = 2;
  repeated string snapshot_ids = 3;     // 1 à 100 identifiants complets (64 chiffres hexadécimaux), distincts
  uint32 minimum_age_days = 4;          // âge minimal du tenant (S15), 1 à 365
}
```

- **Modèle commun** (celui de `RestoreFiles`) : contrôles de l'agent avant les secrets (UUID, bornes, identifiants complets ; sinon `ERROR_INVALID`), créneau unique des runs (`ERROR_BUSY`), réponse immédiate `RunAccepted { run_id = <identifiant> }`, puis `JobEvent` `STARTED` et `SUCCEEDED`, `FAILED` ou `CANCELLED`, déclencheurs `INTEGRITY_CHECK` (5), `RESTORE_TEST` (6) ou `SNAPSHOT_DELETION` (7) ; `summary.duration_ms` sur `SUCCEEDED`, pas de `PROGRESS`. Secrets par `GetJobSecrets { job_id, run_id = <identifiant> }` : le serveur n'y met aucun mot de passe de base. Le battement de cœur nomme l'opération en cours ; `CancelRun` arrête un contrôle ou un test. Un agent sans ces commandes répond `ERROR_UNSUPPORTED`.
- **`CheckRepository`** : `restic check [--read-data-subset=N%]` (options globales des runs). `SUCCEEDED` porte `IntegrityResult { damaged, error_count, broken_packs (20 au plus), errors (20 de 1 024 caractères au plus, masqués), read_data_percent }` : un dépôt endommagé est un contrôle réussi avec `damaged` ; `FAILED` veut dire que le contrôle n'a pas pu tourner (dépôt absent, accès refusé).
- **`VerifyRestore`** : `restic --no-lock snapshots --tag bh-job:<job> --group-by tags --latest 1` (le dernier snapshot de chaque type : fichiers, chaque base, chaque projet Compose), `restic --no-lock ls --json` de chacun, tirage uniforme de `sample_size` fichiers réguliers (1 Gio au plus, sans caractère de motif), puis `restic restore --verify --target <dataDirectory>/verify/<test_id> --include <chemin>... -- <snapshot>`. Chaque fichier : `IDENTICAL` (même SHA-256 que la source restée identique : même taille et même date à la microseconde, chemin dans les racines autorisées), `VERIFIED` (vérifié par restic ; source changée, absente ou hors de cet agent), `DIFFERENT` (source inchangée mais contenu différent) ou `MISSING` (non restauré, ou d'une autre taille). Le dossier est supprimé quoi qu'il arrive (les restes d'un agent arrêté au démarrage). `SUCCEEDED` porte `RestoreTestReport { snapshot_id, candidate_files, files, temporary_files_left }` : chemins, tailles et résultats seulement, jamais de contenu. Le test passe si au moins un fichier a été lu, tous `IDENTICAL` ou `VERIFIED`, sans reste temporaire.
- **`ForgetSnapshots`** : `restic --no-lock snapshots -- <ids>` vérifie que chaque snapshot existe, porte `bh-job:<job>` et a au moins `minimum_age_days` jours sur l'horloge de l'agent (sinon `FAILED` sans rien supprimer), puis `restic forget -- <ids>` et `restic prune`. Un `prune` raté laisse la suppression `SUCCEEDED` avec un avertissement (le prochain `prune` libère la place).
- **Serveur** : le serveur enregistre l'opération avant de l'envoyer. La passe de maintenance (`BackupHub:Maintenance:PassInterval`, 5 min par défaut, de 1 min à 1 jour) envoie les suppressions dont le délai de grâce est passé et démarre les contrôles et tests dus ; une opération planifiée que l'agent ne prend pas (hors ligne, occupé) est abandonnée et retentée plus tard, une suppression reste planifiée ; une opération manuelle refusée passe `failed` avec la raison. Sans nouvelles pendant le délai des runs : `lost`. L'âge minimal part aussi dans `RetentionPolicy.keep_within_days` de `SyncSchedule` et `RunJobNow` ; la révision du planning n'en tient compte que s'il diffère de 7.
- **API** (lecture : lecteurs ; écriture : administrateurs ; énumérations en noms, `Pending`, `Succeeded`...) :
  - `GET /api/v1/repositories/integrity`, `GET /api/v1/repositories/{id}/integrity` : `{ repositoryId, agentId, destinationId, initialized, settings, health, nextCheckAt, checks }`, `health` = `healthy`, `damaged`, `failed` ou `unknown` ; `PUT .../integrity` `{ enabled, intervalDays, subsetPercent, fullMonthly }` (tous requis) ; `POST .../integrity/checks` : `202` avec le contrôle.
  - `GET /api/v1/jobs/{id}/restore-tests` : `{ jobId, settings, nextTestAt, tests }` ; `PUT .../restore-tests/settings` `{ enabled, intervalDays, sampleSize }` ; `POST .../restore-tests` : `202` ; `GET /api/v1/restore-tests/{id}/report` : le test et son rapport en fichier JSON (`Content-Disposition: attachment`).
  - `POST /api/v1/maintenance/{id}/cancel` : `202`, ou `409 not_cancellable`.
  - `GET /api/v1/jobs/{id}/deletion-requests` ; `POST .../deletion-requests` `{ snapshotIds, code }` (code TOTP, faux code compté pour le verrouillage) : `202` avec la demande `Scheduled` et `effectiveAt` ; `POST /api/v1/deletion-requests/{id}/cancel` : `200`, ou `409 not_cancellable` une fois envoyée.
  - `GET /api/v1/settings/protection` : `{ minimumRetentionDays, deletionGraceHours, effectiveMinimumRetentionDays, effectiveDeletionGraceHours, updatedAt }` ; `PUT` `{ minimumRetentionDays?, deletionGraceHours?, code }` (null : défaut ; code TOTP toujours exigé).
  - Codes : `repository_not_initialized`, `repository_without_job`, `operation_in_progress`, `agent_offline`, `run_in_progress`, `snapshot_too_recent`, `snapshot_unknown`, `not_cancellable` (409), `invalid_code` (400), `locked_out` (403), `agent_error` (502). Ressource d'un autre tenant : 404.
- **Audit** : `IntegrityCheckRequested`, `IntegrityCheckFinished` (échec si endommagé), `IntegritySettingsChanged`, `RestoreTestRequested`, `RestoreTestFinished` (échec si le test ne passe pas), `RestoreTestSettingsChanged`, `MaintenanceCancelRequested`, `SnapshotDeletionRequested` (acceptée ou refusée, motif, nombre de snapshots), `SnapshotDeletionCancelled`, `SnapshotDeletionSent`, `SnapshotDeletionFinished`, `ProtectionSettingsChanged` (`unlock=true` sous les défauts). Jamais un code, un chemin restauré ni un secret.

### Mise à jour de l'agent (`UpdateAgent`, `DownloadUpdate`, `UpdateEvent`, 10b-2, F41, S11)

```proto
// ServerMessage.update_agent = 19
message UpdateAgent {
  string update_id = 1;                 // UUID choisi par le serveur, repris par chaque UpdateEvent
  string version = 2;                   // X.Y.Z annoncée ; le commentaire signé fait foi
  uint64 size_bytes = 3;                // taille exacte du paquet, 512 Mio au plus
  string sha256 = 4;                    // 64 chiffres hexadécimaux
  string signature = 5;                 // fichier .minisig, 2 048 caractères au plus
}

// AgentMessage.update_event = 5, sans identifiant de corrélation
message UpdateEvent {
  string update_id = 1;
  UpdateState state = 2;                // DOWNLOADING, REJECTED, INSTALLING, COMMITTED, ROLLED_BACK, FAILED
  string version = 3;                   // version de l'agent qui envoie l'événement
  string reason = 4;                    // code stable (minuscules, chiffres, _), vide sinon
  int64 timestamp_unix_ms = 5;
}

message DownloadUpdateRequest { string update_id = 1; }
message UpdateChunk { bytes data = 1; } // 1 Mio au plus ; le flux se termine après le dernier octet
```

- **Aucune URL, aucune commande** : le serveur désigne une mise à jour, l'agent télécharge le paquet par `DownloadUpdate` sur son propre canal mTLS. Le serveur ne sert le paquet qu'à l'agent nommé par le certificat, tant que sa mise à jour est `pending` ou `downloading` (sinon `PERMISSION_DENIED`, identifiant malformé : `INVALID_ARGUMENT`).
- **Réponse immédiate** : `Ack`, ou `ERROR_INVALID` (champs malformés), `ERROR_DISABLED` (`updates.allowRemoteUpdate` à `false` dans `agent.json`), `ERROR_BUSY` (un run, une restauration ou une autre mise à jour occupe le créneau unique, réservé ensuite jusqu'à la fin), `ERROR_UNSUPPORTED` (plateforme non prise en charge, agent Linux hors systemd, agent trop ancien).
- **Contrôles de l'agent** avant toute installation : taille reçue égale à `size_bytes` (et 512 Mio au plus), puis `UpdatePackageVerifier` (10b-1 : clé embarquée, signature, produit, plateforme, version plus récente sauf `allowDowngrade`, SHA-256), puis version signée égale à `version`, puis en-tête du fichier (ELF sous Linux, MSI sous Windows). Le paquet est écrit dans `<dataDirectory>/updates/package` (`0600`).
- **Installation par la garde** : l'agent copie son propre exécutable dans `<dataDirectory>/updates/guard/`, écrit `update-state.json` (phase `Installing`), envoie `INSTALLING` et lance cette copie (`update-guard --config <agent.json>`) hors de son service : `systemd-run --collect` (unité transitoire) sous Linux, processus détaché sous Windows. La garde remplace l'exécutable (Linux : copie `0755` puis renommage atomique, `systemctl restart --no-block`) ou lance `msiexec /i <paquet> /qn /norestart` (Windows, codes 0 et 3010) puis redémarre le service.
- **Validation** : le nouvel agent, à son premier `Welcome`, lit le journal et, s'il porte sa version, passe en `Committed` et envoie `COMMITTED`. Le serveur déduit aussi la réussite d'un `Hello` portant la version cible.
- **Retour arrière** : sans validation sous `updates.rollbackAfterMinutes` (10 min par défaut, de 2 à 60), ou si l'installation échoue, la garde écrit `RolledBack` dans le journal, remet l'exécutable précédent (sa propre copie) et redémarre le service ; l'ancienne version envoie alors `ROLLED_BACK` (raison `no_reconnection` ou `install_failed`). Sous Windows, seul l'exécutable de l'agent est remis : la base MSI garde la nouvelle version (une réparation ou une nouvelle mise à jour la corrige).
- **Codes de raison** : `download_failed` (`FAILED`), `size_mismatch`, `unexpected_format`, `version_mismatch` et les codes du vérificateur (`unknown_key`, `invalid_signature`, `wrong_product`, `wrong_platform`, `not_newer`, `checksum_mismatch`...) (`REJECTED`), `guard_failed`, `agent_error` (`FAILED`), `install_failed`, `no_reconnection`, `rollback_failed` (`ROLLED_BACK`) ; côté serveur `timed_out` (aucune nouvelle pendant `BackupHub:Updates:StaleAfter`, 2 h par défaut) et les refus de l'agent (`agent_offline`, `run_in_progress`, `update_disabled`, `agent_cannot_update`...).
- **Serveur** : un événement d'un autre agent ou d'une mise à jour inconnue est ignoré, le flux reste ouvert ; un état final ne change plus et un état ne recule jamais. Les paquets sont rangés dans `<DataDirectory>/updates/<tenant>/<id>` (`BackupHub:Updates:PackageDirectory`), propriétaire seul.
- **API** :
  - `POST /api/v1/agent-updates/packages` (administrateur) : corps `application/octet-stream` (le paquet), en-tête `X-Package-Signature` = fichier `.minisig` en base64. Le serveur lit seulement la forme du commentaire signé (`product`, `version`, `rid` connu) et calcule la SHA-256 ; il ne vérifie pas la signature (l'agent seul le fait). `201` avec `{ id, product, version, rid, sizeBytes, sha256, uploadedBy, uploadedAt }` ; `400 invalid_signature`, `400 invalid_size`, `409 package_exists`, `413 package_too_large`.
  - `GET /api/v1/agent-updates/packages` (lecteurs) ; `DELETE /api/v1/agent-updates/packages/{id}` (administrateur) : `204`, ou `409 package_in_use` pendant une mise à jour vers ce paquet.
  - `POST /api/v1/agents/{id}/update` (administrateur) `{ packageId, code }` : code TOTP obligatoire (absent : 400 ; faux : `400 invalid_code`, compté pour le verrouillage, `403 locked_out` sinon). `202` avec la mise à jour et `Location`. Refus : `404` (agent), `404 package_not_found`, `409 agent_revoked`, `409 package_wrong_platform`, `409 update_in_progress`, `409 agent_offline`, `409 run_in_progress`, `409 update_disabled`, `409 agent_cannot_update`, `504 agent_timeout`, `502 agent_error`. Une mise à jour refusée par l'agent ou hors ligne est gardée `failed` avec sa raison.
  - `GET /api/v1/agent-updates?agentId=&limit=` (1 à 200, 50 par défaut) et `GET /api/v1/agent-updates/{id}` (lecteurs) : `{ id, agentId, packageId, fromVersion, toVersion, status, reason, requestedBy, requestedAt, lastSeenAt, finishedAt }`, `status` = `pending`, `downloading`, `installing`, `succeeded`, `rolledBack`, `rejected` ou `failed`.
- **Audit** : `AgentUpdatePackageUploaded` (acceptée ou refusée, produit, plateforme, SHA-256, taille), `AgentUpdatePackageDeleted`, `AgentUpdateRequested` (acceptée ou refusée, motif ; jamais le code), `AgentUpdateFinished` (statut, raison, versions).

### Envoi et corrélation côté serveur

Implémentation de référence : `ConnectedAgents` (Infrastructure) et `AgentGatewayGrpcService` (Server), depuis la sous-étape 03b.

- **File d'envoi par flux** : chaque flux `Connect` ouvert a une file bornée ; une tâche unique l'écrit sur le flux après le `Welcome` (gRPC n'autorise qu'une écriture à la fois). Au-delà de 32 requêtes en attente sur un flux, la requête est refusée sans attendre (HTTP 503).
- **`correlation_id`** : un GUID généré par le serveur (32 caractères hexadécimaux), jamais repris d'une requête HTTP. Une réponse dont l'identifiant est vide, dépasse 64 caractères ou n'attend plus rien (arrivée après le timeout, ou inconnue) est ignorée et journalisée en `Debug`, sans le chemin.
- **Timeout** : `BackupHub:Agents:CommandTimeout` (10 s par défaut ; aussi `RunJobNow` et `CancelRun`, auxquels l'agent répond aussitôt), `BackupHub:Agents:DestinationTestTimeout` (60 s par défaut, 50 s au moins) pour `TestDestination` ; la requête échoue alors (HTTP 504), sa place est libérée, et sa réponse tardive est ignorée.
- **Fin du flux** (remplacé, révoqué, muet ou fermé par l'agent) : toutes les requêtes en attente échouent aussitôt (HTTP 409), la file est fermée.
- **Tenant** : l'agent est cherché dans le registre avec le tenant de la session (S19) ; un agent d'un autre tenant est « hors ligne » pour elle, et l'API répond 404 avant même ce point.
- **Réponse illisible** (statut ou type d'entrée inconnu, résultat d'un autre type, plus de 500 entrées, chemin différent de celui demandé, nom vide ou contenant un caractère nul, taille négative, jeton de plus de 2 048 caractères, résultat joint à une erreur) : la requête échoue (HTTP 502), journalisée en `Warning` ; **le flux reste ouvert**, un agent fautif ne fait échouer que sa requête.
- `AgentMessage.response` et `AgentMessage.job_event` sont acceptés à tout moment après `Hello` ; un autre `Hello`, ou un message vide, ferme toujours le flux en `INVALID_ARGUMENT`.

### API du navigateur : `GET /api/v1/agents/{id}/fs?path=&pageToken=`

Lecture ouverte aux administrateurs et aux lecteurs. Le serveur ne fait que borner la forme (chemin de 4 096 caractères au plus, jeton de 2 048, sans caractère nul ; sinon 400) : les règles de chemin restent celles de l'agent. La taille de page est celle de l'agent (200).

```json
{ "path": "/srv", "entries": [ { "name": "data", "type": "directory", "sizeBytes": 0, "modifiedAt": "2026-12-09T10:00:00+00:00", "readable": true } ], "nextPageToken": "..." }
```

`type` vaut `file`, `directory`, `symlink` ou `other` ; `modifiedAt` et `nextPageToken` valent `null` quand ils sont inconnus ou sur la dernière page. Les erreurs sont des *problem details* avec un champ `code` stable :

| Cas | HTTP | `code` |
|---|---|---|
| Agent inconnu ou d'un autre tenant | 404 | (aucun) |
| Agent hors ligne, ou déconnecté pendant la requête | 409 | `agent_offline` |
| `ERROR_FORBIDDEN_PATH` | 403 | `forbidden_path` |
| `ERROR_NOT_FOUND` | 404 | `path_not_found` |
| `ERROR_INVALID` | 400 | `invalid_path` |
| `ERROR_BUSY`, ou file d'envoi pleine | 503, `Retry-After: 1` | `agent_busy` |
| Pas de réponse dans `CommandTimeout` | 504 | `agent_timeout` |
| Réponse illisible, `ERROR_UNSUPPORTED`, `ERROR_DISABLED`, `ERROR_INTERNAL` | 502 | `agent_error` |

**Audit** : chaque réponse de l'agent est journalisée (`AgentDirectoryBrowsed`, cible = chemin, `Success` faux pour un refus), au plus une fois par minute pour un même utilisateur, agent, chemin et résultat : parcourir les pages d'un dossier ou le rafraîchir n'inonde pas le journal. Une requête qui n'a reçu aucune réponse (hors ligne, timeout, forme refusée) n'est pas auditée : rien n'a été consulté.

### Navigateur de fichiers (`ListDirectory`)

Implémentation de référence : `src/BackupHub.Agent/Browsing` (`PathGuard`, `DirectoryLister`, `CommandDispatcher`). Règles appliquées par l'agent, jamais par le serveur (`SECURITY.md` S4) :

- **Chemin vide** : liste des racines de `agent.json`, telles qu'écrites (sous Windows, seuls les lecteurs couverts par une racine apparaissent donc). `name` est le chemin absolu de la racine ; une racine absente est listée avec `readable = false`.
- **Forme du chemin** : absolu et déjà canonique, c'est-à-dire inchangé par `Path.GetFullPath` (ni `.`, ni `..`, ni séparateur doublé, ni `/` sous Windows), 4 096 caractères au plus, sans caractère nul. Sous Windows sont aussi refusés : chemins UNC, `\\?\` et `\\.\`, chemins relatifs à un lecteur (`C:dir`, `\dir`), flux de données alternatifs (`:` après le lecteur), caractères `* ? " < > |`, segments finissant par un point ou une espace, noms de périphériques (`CON`, `NUL`, `COM1`...), noms courts 8.3 (`PROGRA~1`, dépliés par `GetFullPath`, donc non canoniques). Sinon `ERROR_INVALID`.
- **Racines** : le chemin doit être sous une racine telle qu'écrite (frontière de segment : `/data2` n'est pas sous `/data`), puis, une fois résolu par le système (`realpath` sous Linux, `GetFinalPathNameByHandle` sous Windows : liens symboliques, jonctions, noms courts 8.3 et casse), sous le chemin résolu d'une racine. Comparaison sensible à la casse sous Linux, insensible sous Windows. Une cible résolue sur le réseau (`\\?\UNC\...`) ou hors d'un lecteur est refusée. Sinon `ERROR_FORBIDDEN_PATH`.
- **Exclusions par défaut** (non désactivables, codées dans l'agent) : `/etc/shadow`, `/etc/shadow-`, `/etc/gshadow`, `/etc/gshadow-`, `/etc/ssh/ssh_host_*`, `/root/.ssh`, `/home/*/.ssh` ; `%SystemRoot%\System32\config` et `<lecteur système>\Users\*\.ssh` sous Windows ; le dossier de données de l'agent. Elles s'appliquent au chemin demandé et au chemin résolu, avant tout accès au disque pour le premier : demander un chemin exclu répond `ERROR_FORBIDDEN_PATH`, qu'il existe ou non, et les entrées exclues sont **absentes** des listes.
- **Réponse** : `ERROR_NOT_FOUND` si le dossier n'existe pas, `ERROR_INVALID` si ce n'est pas un dossier, `ERROR_FORBIDDEN_PATH` si le système refuse de lister le dossier lui-même.
- **Un seul niveau**, dossiers d'abord puis le reste, par nom sans tenir compte de la casse puis par nom exact. Un lien est listé comme `SYMLINK` (une jonction Windows aussi), avec les métadonnées du lien, trié avec les fichiers et **jamais suivi** pendant le listage ; l'ouvrir est une nouvelle requête, vérifiée comme les autres.
- **Métadonnées seules** : nom, type, taille, date de modification et `readable`. Aucun fichier n'est ouvert en lecture : `readable` vient de `access(2)` sous Unix et, sous Windows, d'une ouverture sans lecture de données (`CreateFile`, refusée pour un fichier verrouillé en exclusif). Une entrée illisible ou dont les métadonnées échouent reste listée avec `readable = false`.
- **Pagination** : `page_size` 0 = 200, plafonné à 500. Le jeton est la clé de la dernière entrée envoyée (rang, nom), encodée en base64url : l'agent ne garde aucun état et un dossier modifié entre deux pages ne répète ni ne saute les entrées restées en place. Jeton altéré, trop long (plus de 2 048 caractères) ou non canonique : `ERROR_INVALID`.
- **Risque résiduel** : un lien remplacé entre la vérification et le listage (concurrence) ne donne accès qu'à des métadonnées, jamais au contenu ; le listage porte sur le chemin déjà résolu.

### Test d'une destination (`TestDestination`)

Implémentation de référence : `DestinationEndpoints.TestAsync` et `AgentGatewayGrpcService.GetDestinationSecrets` (serveur), `DestinationTester` et `ChildProcessRunner` (agent), depuis la sous-étape 04a-2.

1. `POST /api/v1/destinations/{id}/test?agentId=` (administrateurs). Le serveur vérifie la destination (du tenant, `Connected`) et l'agent (du tenant), puis envoie `TestDestination { destination_id }` sur le flux. **Aucun secret ne transite par le flux** (`SECURITY.md` S5).
2. Tant que cette requête attend sa réponse, l'agent a **le droit d'appeler une fois** `GetDestinationSecrets` avec ce `destination_id` et le `correlation_id` de la requête. Le droit disparaît à la réponse, au timeout, à la fin du flux, ou après usage. Toute autre demande (autre agent, autre destination, autre requête, deuxième appel) : `PERMISSION_DENIED`. Identifiants mal formés : `INVALID_ARGUMENT`. Destination devenue inutilisable : `FAILED_PRECONDITION`. Chaque appel est audité (`DestinationSecretsIssued`, accordé ou refusé).
3. La réponse ne contient que des variables `RCLONE_CONFIG_<NOM>_*` et le remote (`bhgdrive:`). L'agent **refuse toute la réponse** si une variable sort de ce motif ou du nom du remote (`LD_PRELOAD`, `PATH`...), si elle dépasse 16 variables ou 16 Kio par valeur, ou si le remote ne commence pas par `<nom>:` (puis pas par `-`).
4. L'agent exécute `rclone lsd <remote> --config <périphérique nul> --cache-dir <données>/tmp/rclone-cache --retries 1 --low-level-retries 1` : racine du Drive, rien n'est écrit sur la destination ; configuration gardée en mémoire par rclone, un token rafraîchi n'est jamais écrit. Un seul test à la fois (sinon `ERROR_BUSY`) ; rclone est tué après 45 s.
5. Réponse : `OK` + `Ack`, ou `ERROR_DESTINATION` avec la dernière ligne non vide de la sortie d'erreur de rclone, **chaque valeur secrète reçue remplacée par `***`** (y compris les champs du token JSON), caractères de contrôle retirés, 512 caractères au plus. rclone absent, secrets refusés ou configuration refusée : `ERROR_INTERNAL` avec un texte fixe.

**Lanceur de sous-processus** (`ChildProcessRunner`, réutilisé par restic en 04c) : exécutable lancé directement, sans shell, arguments passés un par un (aucune interprétation) ; environnement du processus **vide au départ**, rempli explicitement ; entrée standard fermée ; sorties lues jusqu'au bout, 64 Kio gardés (la fin) par sortie ; arbre de processus tué au timeout ou à l'annulation. Environnement de rclone : les variables du remote, `TMPDIR`/`TEMP`/`TMP` vers `<données>/tmp`, et, si le service les a, `HTTPS_PROXY`, `HTTP_PROXY`, `NO_PROXY` (et leurs minuscules), `SSL_CERT_FILE`, `SSL_CERT_DIR` ; sous Windows aussi `SystemRoot` et `windir`. Rien d'autre (ni `PATH`, ni `HOME`).

Réponses de l'API :

| Cas | HTTP | `code` |
|---|---|---|
| Test exécuté, réussi | 200 `{ succeeded: true, code: "ok", message: null, durationMs }` | |
| Test exécuté, refusé par la destination | 200 `{ succeeded: false, code: "destination_error", message, durationMs }` | |
| `agentId` absent | 400 | (validation) |
| Destination inconnue ou d'un autre tenant | 404 | `destination_not_found` |
| Agent inconnu ou d'un autre tenant | 404 | `agent_not_found` |
| Destination sans token | 409 | `destination_not_connected` |
| Agent hors ligne | 409 | `agent_offline` |
| `ERROR_BUSY` ou file pleine | 503, `Retry-After: 1` | `agent_busy` |
| Pas de réponse dans `DestinationTestTimeout` | 504 | `agent_timeout` |
| Agent incapable de faire le test, réponse illisible | 502, champ `message` de l'agent | `agent_error` |

**Audit** : `DestinationTested` (utilisateur, agent, cible = nom de la destination, `Success` = test réussi) pour toute tentative arrivée sur le flux de l'agent ; pas pour un agent hors ligne.

### Déploiement des mises à jour (10b-3, F41)

Implémentation de référence : `AgentUpdateRollout.Decide` (domaine), `EfAgentUpdateRollouts`, `AgentUpdateDispatcher`, `AgentUpdateRolloutRunner` (serveur), `AgentUpdateRolloutEndpoints`. Le protocole gRPC ne change pas : chaque cible reçoit un `UpdateAgent` ordinaire (aucune URL, aucune commande).

- **Création** : `POST /api/v1/agent-updates/rollouts` (administrateurs, limite de débit) avec `{ packageId, agentIds | groupId, waveSize (5 par défaut, 1 à 50), pilotFirst (vrai), haltOnFailure (vrai), code }`. 200 cibles au plus. Le code TOTP est vérifié une fois (faux code : 400 `invalid_code`, compté pour le verrouillage ; verrouillé : 403 `locked_out`). Les agents révoqués ou d'une autre plateforme que le paquet sont `Skipped` d'emblée ; aucun agent éligible : 409 `no_eligible_agent` avec la liste `skipped`. Paquet inconnu : 404 `package_not_found`. Réponse 201 avec le déploiement.
- **Lecture** : `GET .../rollouts?limit=` (1 à 100, 20 par défaut) et `GET .../rollouts/{id}` (tout rôle lecteur) : `status` (`running`, `completed`, `halted`, `cancelled`), compteurs, cibles par vague avec leur état (`waiting`, `started`, `skipped`) et le statut de leur mise à jour.
- **Annulation** : `POST .../rollouts/{id}/cancel` (administrateurs) : les vagues non envoyées sont abandonnées, les mises à jour déjà demandées vont jusqu'au bout. Déjà terminé : 409 `rollout_not_running`.
- **Déroulement** : le service hébergé réveille chaque déploiement en cours toutes les `BackupHub:Updates:RolloutInterval` (10 s par défaut, de 1 s à 5 min) et à la création. Pilote d'abord (le premier par ordre alphabétique du nom), puis vagues de `waveSize` agents, envoyées dans l'ordre alphabétique ; une vague part quand la précédente est terminée. Un refus `agent_offline` ou `run_in_progress` rend la cible `Skipped` (pas un échec). Les autres refus (`update_disabled`, `agent_cannot_update`, timeout, erreur) comptent comme un échec. Avec `haltOnFailure`, un échec, un refus ou un retour arrière passe le déploiement à `halted` et plus aucune vague ne part ; sinon il continue. Tout le monde terminé : `completed`.
- **Garde-fous** : un seul déploiement en cours par agent ; la suppression d'un paquet est refusée (409 `package_in_use`) tant qu'un déploiement en cours le référence.
- **Audit** : `AgentUpdateRolloutRequested` (utilisateur, paquet, nombre de cibles ; jamais le code), `AgentUpdateRolloutFinished` (statut), `AgentUpdateRolloutCancelled` ; chaque envoi reste audité par `AgentUpdateRequested`, avec `rolloutId` dans ses détails.

## Renouvellement du certificat

```proto
message RenewCertificateRequest {
  bytes csr_der = 1;            // CSR PKCS#10 d'une clé générée pour ce renouvellement
}

message RenewCertificateResponse {
  bytes certificate_der = 1;    // signé par la CA épinglée à l'enrôlement, CN = agent_id
}
```

- **Quand** : `Welcome` donne la fenêtre de renouvellement (`BackupHub:Agents:CertificateRenewalWindow`, 30 jours par défaut). L'agent vérifie son certificat après chaque `Welcome`, puis au moment où la fenêtre s'ouvre (au plus tard toutes les heures), et le renouvelle dès qu'il lui reste moins que cette durée. Une fenêtre absente (`0`) ne déclenche aucun renouvellement.
- **Nouvelle clé** à chaque renouvellement : ECDSA P-256 générée sur la machine. Le serveur refuse une requête pour la clé du certificat présenté.
- **Réponse vérifiée** comme à l'enrôlement (nom de l'agent, clé générée, client auth, signature par la CA épinglée), puis écrite dans `agent.next.key` et `agent.next.crt` avant de remplacer la paire courante ; un renouvellement interrompu est terminé ou abandonné au démarrage suivant. L'agent rouvre alors `Connect` avec le nouveau certificat.
- **Un certificat en usage** : le premier `Hello` authentifié par un certificat révoque tous les autres certificats de l'agent (le prédécesseur après un renouvellement, ou un successeur jamais reçu si l'agent continue avec l'ancien). Un renouvellement révoque de même un successeur encore inutilisé. L'agent a donc au plus deux certificats valides, et seulement entre le renouvellement et la reconnexion.
- **Erreurs** : plus que la fenêtre restante -> `FAILED_PRECONDITION` ; requête invalide ou même clé -> `INVALID_ARGUMENT` ; agent ou certificat révoqué -> `UNAUTHENTICATED`. Un échec côté agent n'est jamais fatal tant que le certificat courant est valide : nouvel essai après 5 min, flux conservé.
- **Audit** : `AgentCertificateRenewed` (numéro de série et fin de validité du nouveau certificat). Ni clé ni certificat dans les logs.

## Secrets

```proto
message GetJobSecretsRequest { string job_id = 1; string run_id = 2; }

message GetJobSecretsResponse {
  string restic_password = 1;
  map<string, string> rclone_env = 2;   // RCLONE_CONFIG_<NAME>_TYPE, _TOKEN, _CLIENT_ID, ...
  string repository = 3;                // ex. "rclone:bhgdrive:BackupHub/<agentId>"
  map<string, string> database_passwords = 4; // 06a-3 : instance_id -> mot de passe stocké, pour les sources DatabaseSource du job
}
```

- **`database_passwords`** (06a-3) : seulement les instances des sources `DatabaseSource` du job, du même agent, qui ont un mot de passe stocké ; déchiffrées avec la clé du tenant au moment de l'appel. L'agent refuse toute la réponse si une clé n'est pas un UUID ou si un mot de passe est vide, trop long (1 024) ou contient un caractère nul ; il masque ces mots de passe dans tout message. Le cache local chiffré garde la réponse entière.

Implémentation de référence : `AgentGatewayGrpcService.GetJobSecrets` et `EfJobSecrets` (serveur), depuis la sous-étape 04b.

- Le serveur vérifie que le job appartient bien à l'agent identifié par le certificat, dans le tenant du certificat. Job inconnu, d'un autre agent ou d'un autre tenant : `PERMISSION_DENIED`, sans distinction (un agent n'apprend pas quels jobs existent). `job_id` ou `run_id` qui n'est pas un UUID : `INVALID_ARGUMENT`. Destination sans token, dépôt absent ou clés illisibles : `FAILED_PRECONDITION`. Agent révoqué : `UNAUTHENTICATED` (certificat refusé).
- **Pas de demande en attente exigée**, contrairement à `GetDestinationSecrets` : les runs planifiés (phase 05) partent de l'agent seul. Le lien job -> agent du certificat suffit.
- Réponse : `restic_password` (à passer en `RESTIC_PASSWORD`), `rclone_env` (mêmes variables et mêmes règles côté agent que pour `GetDestinationSecrets`) et `repository` = `rclone:<remote>:<chemin du dépôt>`, par exemple `rclone:bhgdrive:BackupHub/<agentId>`.
- Chaque appel est audité (`JobSecretsIssued`, accordé ou refusé avec `reason`, `jobId` et `runId`), jamais avec un secret.
- Côté agent (`JobSecrets`, depuis 04c-1) : la réponse est refusée entière si `restic_password` est vide, dépasse 1024 caractères ou contient un caractère nul, si `repository` ne commence pas par `rclone:` suivi d'un remote valide (`<nom>:`, puis pas `-`), ou si une variable sort du motif `RCLONE_CONFIG_<NOM>_*` de ce remote. Le mot de passe va dans `RESTIC_PASSWORD`, le dépôt en argument `-r` (ce n'est pas un secret). L'agent ne demande les secrets qu'après avoir contrôlé les sources du job (`PHASE-04`, notes 4c-1).

```proto
message GetDestinationSecretsRequest { string destination_id = 1; string correlation_id = 2; }

message GetDestinationSecretsResponse {
  map<string, string> rclone_env = 1;   // RCLONE_CONFIG_BHGDRIVE_TYPE, _CLIENT_ID, _CLIENT_SECRET, _SCOPE, _TOKEN
  string remote = 2;                    // "bhgdrive:"
}
```

Accordé seulement pour un `TestDestination` en attente (voir « Test d'une destination »). Pour Google Drive, `SCOPE` est la portée sans son préfixe `https://www.googleapis.com/auth/` (rclone l'ajoute lui-même) et `TOKEN` le JSON attendu par rclone. Seul l'adaptateur `RcloneRemotes` (serveur) connaît la correspondance entre un type de destination et rclone.

## Agents mobiles : `MobileGateway` (prévu, phases 12 et 13)

> Contrat cible : il n'existe pas encore dans `src/BackupHub.Contracts`.

Les mobiles ne maintiennent pas de flux. Service unaire, mTLS obligatoire, même identité par certificat :

```proto
service MobileGateway {
  rpc CheckIn (CheckInRequest) returns (CheckInResponse);       // à chaque réveil
  rpc ReportRun (ReportRunRequest) returns (ReportRunResponse); // résultats, rejouables
  rpc GetJobSecrets (GetJobSecretsRequest) returns (GetJobSecretsResponse);
}

message CheckInRequest {
  AgentInfo info = 1;                 // os = "android" | "ios"
  MobileState state = 2;
  string schedule_revision = 3;
}
message MobileState {
  uint32 battery_percent = 1;
  bool charging = 2;
  NetworkKind network = 3;            // WIFI | CELLULAR | ETHERNET | NONE
  bool network_metered = 4;
  bool allow_cellular = 5;            // préférence locale, affichage seulement
  bool only_when_charging = 6;        // préférence locale, affichage seulement
  uint32 min_battery_percent = 7;
  int64 last_success_unix_ms = 8;
}
message CheckInResponse {
  string schedule_revision = 1;
  repeated JobDefinition jobs = 2;    // sources de type MobileMedia / MobileFolder
  bool run_requested = 3;             // demande d'exécution depuis l'UI, honorée si conditions locales OK
}
```

Si gRPC sur .NET MAUI pose problème lors du spike (phase 12), le même contrat est exposé en JSON sur HTTPS (mTLS) ; décision consignée dans ADR-0013.

## Timeouts et limites (valeurs par défaut, configurables)

| Élément | Valeur |
|---|---|
| Intervalle heartbeat | 30 s |
| Agent considéré hors ligne | 90 s sans message (`OfflineAfter`, plus long que l'intervalle de heartbeat) ; flux fermé en `UNAVAILABLE` |
| Timeout `ListDirectory` (`CommandTimeout`) | 10 s (de 1 s à 1 min) |
| Timeout `TestDestination` (`DestinationTestTimeout`) | 60 s (de 50 s à 10 min) ; rclone tué par l'agent après 45 s |
| Tests de destination simultanés par agent | 1 (`ERROR_BUSY` au-delà) |
| Requêtes en attente par flux (serveur) | 32 |
| Taille page `ListDirectory` | 200 (max 500) |
| Taille max message gRPC | 4 Mo |
| Reconnexion agent | backoff exponentiel 1 s -> 60 s, jitter ±20 % |
| Keepalive HTTP/2 (agent) | PING après 15 s de silence, timeout 5 s |
| Attente de `Welcome` | 30 s |
| Détection des versions restic/rclone | 5 s par binaire |
| Fenêtre de renouvellement du certificat | 30 jours avant expiration (certificats de 90 jours) |
| Nouvel essai après un renouvellement échoué | 5 min |
| Runs simultanés par agent | 1. `RunJobNow` pendant un run : `ERROR_BUSY`, sans file. Les échéances planifiées attendent, une seule fois par job (05a-2) |
| Progression d'un run (`PROGRESS`) | 1 par seconde au plus |
| Arrêt d'un run annulé (Linux, macOS) | `SIGINT`, puis kill de l'arbre après 10 s ; Windows : kill immédiat |
| `JobEvent` gardés hors connexion | 10 000, sur disque (hors `PROGRESS`) ; renvoi des événements écrits dans les 5 dernières minutes après une fin de flux |
| Jobs d'un `SyncSchedule` | 1 000 au plus (agent) ; le message entier reste sous la taille max gRPC |
| Intervalle minimal d'un planning | 5 min entre deux exécutions |
| `GetRepositoryStats` (`RepositoryStatsTimeout`) | 25 min (de 1 min à 1 h) |
| `DiscoverDocker` (`DockerDiscoveryTimeout`) | 7 min (de 1 min à 30 min) ; 30 s par commande `docker` côté agent |
| Lectures de snapshots (`SnapshotCommandTimeout`) | 5 min (de 1 min à 30 min) ; restic arrêté par l'agent après 4 min 30 s |
| Message d'erreur d'un run (`error_message`) | 1 024 caractères, sortie de hook comprise |
| Restauration de fichiers (`RestoreFiles`) | 100 chemins au plus ; vérification du snapshot comme une lecture (4 min 30 s) ; `restic restore` sans délai maximal, arrêtable par `CancelRun` |
| Run sans nouvelles considéré perdu (`Lost`) | 10 min (`BackupHub:Runs:LostAfter`, de 2 min à 24 h) ; vérifié toutes les minutes |
| Paquet de mise à jour (`UpdateAgent`) | 512 Mio au plus ; `DownloadUpdate` par morceaux de 1 Mio, 30 min au plus côté agent |
| Retour arrière d'une mise à jour | sans validation sous `updates.rollbackAfterMinutes` (10 min, de 2 à 60) ; journal relu toutes les 5 s par la garde |
| Passe des déploiements de mises à jour | 10 s (`BackupHub:Updates:RolloutInterval`, de 1 s à 5 min) |
| Mise à jour sans nouvelles (`timed_out`) | 2 h (`BackupHub:Updates:StaleAfter`, de 1 h 10 à 24 h) ; vérifié toutes les minutes |

## Extensions par phase

Les messages ci-dessous complètent le `oneof` de `ServerMessage` / `AgentMessage` lors des phases indiquées. Même règle : jeu fermé, entrées validées côté agent.

### Sources typées (phase 06)

`JobDefinition.sources` (chaînes, champ 4) est remplacé par une liste typée (champ 16), sans compatibilité avec les agents antérieurs (avant la 1.0, agents et serveur sont mis à jour ensemble ; le champ 4 est réservé). Fait en 06a-1 pour `PathSource` seul ; `DatabaseSource` fait en 06a-3 (MariaDB, MySQL, PostgreSQL) et étendu en 06d (MongoDB, Redis, SQLite : `DB_ENGINE_SQLITE` = 6, `file_path` = 11), `ComposeProjectSource` et `JobDefinition.docker_consistency` (champ 17) faits en 06c, chacun avec ses règles de validation.

- **Agent** : une source d'un type qu'il ne connaît pas (`oneof` vide, envoyé par un serveur plus récent) fait échouer le run (`FAILED`, « The job has a source of a type this agent does not support: update the agent. »), avant toute demande de secrets.
- **`DatabaseSource`** (06a-3) : porte les **paramètres** de l'instance, jamais une commande ni un mot de passe (`has_password` dit seulement que `GetJobSecrets` en donnera un). Le serveur les recopie de la `DatabaseInstance` à chaque `RunJobNow` et `SyncSchedule` ; la révision du planning inclut celle des instances de l'agent, si bien qu'une instance modifiée renvoie le planning. Une instance supprimée entre-temps part avec son seul `instance_id` : l'agent fait échouer le run (« ... no longer exists on the server. »). Un job ne peut viser qu'une instance de son agent, une seule fois (400, `code` `database_instance_unknown`, `instances` : les identifiants refusés).
- **Contrôles de l'agent avant les secrets** : moteur MariaDB, MySQL, PostgreSQL, MongoDB, Redis ou SQLite (sinon « update the agent ») ; Redis et SQLite sans liste de bases (un seul snapshot, `_all` ou `main`) ; SQLite en mode local avec `file_path` absolu (sans segment `.` ou `..`), sans port, utilisateur ni mot de passe, le fichier contrôlé comme une source chemin (racines, exclusions, liens résolus) ; `file_path` refusé pour les autres moteurs ; pas de `$` dans un nom de base MongoDB ; mode et champs cohérents (`container_id` de 64 caractères hexadécimaux en mode conteneur seulement, `host` en mode distant seulement) ; port 1 à 65 535 ; utilisateur `[A-Za-z0-9_][A-Za-z0-9_.@-]{0,62}` ; 64 bases au plus, chacune `[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}` ; `credentials_from_container` exclusif de `has_password`. En mode conteneur : `docker.enabled` et `docker.allowExec`, conteneur présent dans le registre local avec le même moteur. En modes local et distant : clients présents (`databases.tools` ou emplacements fixes). Tout refus fait échouer le run avant `GetJobSecrets`.
- **Exécution** : un `restic backup --tag bh-job:<job> --tag bh-db:<instance>/<base> --stdin-filename <moteur>/<instance>/<base>.sql [--limit-upload=N] --stdin-from-command -- <client> <arguments>` par base, après la sauvegarde des chemins du job ; voir `DATABASES.md`, « Mise en oeuvre (06a-3) ». La rétention groupe par tags (`forget --group-by=tags`).
- **Exécution 06d** : MongoDB par `mongodump` dont l'agent copie la sortie dans `restic backup ... --stdin` (le mot de passe sur l'entrée de `mongodump`) ; Redis par `--stdin-from-command -- redis-cli --rdb -` ; SQLite par une copie `sqlite3 .backup` lue dans `restic backup ... --stdin`. Voir `DATABASES.md`, « Mise en oeuvre (06d, F03) ».
- **`ComposeProjectSource`** (06c, F05) : le **nom** d'un projet, jamais son dossier. L'agent prend le dossier (`working_dir`) dans son registre local de la dernière découverte et le contrôle comme une source chemin (racines, exclusions, liens résolus) ; `docker.enabled` exigé. Un snapshot par projet, tagué `bh-compose:<projet>` ; `include_env_files = false` exclut `.env` et `.env.*` sous ce dossier. Voir `DATABASES.md`, « Configuration des stacks (F05) ».
- **`DockerConsistency`** (06c, F04) : arrêt d'un projet Compose de la dernière découverte pendant la sauvegarde des chemins et des sources Compose, `docker.enabled` et `docker.allowStopContainers` exigés, `max_stop_seconds` de 60 à 21 600. Sous-commandes ajoutées au jeu figé : `ps --quiet --no-trunc --filter label=com.docker.compose.project=<projet validé>`, `stop -t 10 <ids>`, `start <ids>` (identifiants complets venus de ce `ps` seulement, 2 min par commande). Redémarrage garanti et reprise après un agent tué : `DATABASES.md`, « Mode cohérence Docker (F04) ».
- **restic ≥ 0.17** (`--stdin-from-command`, code 10 « dépôt absent ») : l'agent détecte la version au démarrage (erreur dans le journal si elle est plus ancienne) puis à chaque connexion. Un run est refusé (`FAILED`, « restic X is too old: version 0.17.0 or later is required. ») si la dernière version détectée est connue et plus ancienne ; une version illisible n'est pas une preuve et ne bloque pas.

Forme cible :

```proto
message JobSource {
  oneof kind {
    PathSource path = 1;
    DatabaseSource database = 2;
    ComposeProjectSource compose = 3;
  }
}
message PathSource { string path = 1; }
message DatabaseSource {
  string instance_id = 1;            // DatabaseInstance connue du serveur
  DbEngine engine = 2;               // MARIADB | MYSQL | POSTGRESQL | MONGODB | REDIS | SQLITE (SQLSERVER après la v1)
  DbAccessMode mode = 3;             // DOCKER_CONTAINER | LOCAL | REMOTE
  string container_id = 4;           // si DOCKER_CONTAINER, doit être un conteneur découvert
  string host = 5;                   // si REMOTE
  uint32 port = 6;
  bool credentials_from_container = 7;
  repeated string databases = 8;     // vide = toutes, bases système exceptées
  string username = 9;               // 06a-3 : vide = lu dans le conteneur, ou administrateur du moteur
  bool has_password = 10;            // 06a-3 : un mot de passe stocké arrive par GetJobSecrets.database_passwords
  string file_path = 11;             // 06d : SQLITE seulement, chemin absolu du fichier sur l'hôte de l'agent
}
message ComposeProjectSource { string project = 1; bool include_env_files = 2; }

// JobDefinition.docker_consistency = 17 (06c) ; absent : rien n'est arrêté. stop_project de la forme d'origine
// est retiré : la présence du message suffit.
message DockerConsistency { string project = 1; uint32 max_stop_seconds = 2; }
```

| Message serveur -> agent | Phase | Rôle |
|---|---|---|
| `DiscoverDocker` | 06 | Fait en 06a-2 : voir « Découverte Docker » |
| `RestoreDatabase` | 06 | Fait en 06b : voir « Restauration de base » |
| `TestDestination` | 04 | `rclone lsd` sur la racine d'une destination |
| `GetRepositoryStats` | 05 | `restic stats` + `rclone about` (F13), fait en 05b : voir « Espace et quota » |
| `ListSnapshots` | 07 | Fait en 07a-1 : voir « Snapshots » |
| `ListSnapshotDirectory` | 07 | Fait en 07a-1 : voir « Snapshots » |
| `DiffSnapshots` | 07 | Fait en 07a-1 (F24) : voir « Snapshots » |
| `RestoreFiles` | 07 | Fait en 07a-2 : restauration vers un sous-dossier neuf de `restoreDirectory`, même agent ou autre agent (F21, F25) |
| `CheckRepository` | 07 | Fait en 07b : `restic check --read-data-subset` (F20) |
| `VerifyRestore` | 07 | Fait en 07b : test de restauration automatique (F23) |
| `ForgetSnapshots` | 07 | Fait en 07b : suppression de snapshots après le délai de grâce (F26) |
| `UpdateAgent` | 10 | Fait en 10b-2 : voir « Mise à jour de l'agent » (aucune URL, aucune commande) |

`JobDefinition` porte `sources` (champ 16, sources typées) et `docker_consistency` (champ 17, F04). `RunTrigger` comprend aussi `LOCAL_TRAY` (client Windows, 09a : une sauvegarde lancée depuis le client de la machine, signalée comme un run planifié, sans commande du serveur ; le serveur l'audite à la réception de `STARTED`), `INTEGRITY_CHECK`, `RESTORE_TEST` et `SNAPSHOT_DELETION` (07b). Le canal local agent <-> client n'est pas du gRPC : voir `WINDOWS-CLIENT.md`.
