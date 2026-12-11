# Phase 06 : Bases de données et intégration Docker

Fonctionnalités : F01, F02, F22, F03, F04, F05. Référence détaillée : `docs/DATABASES.md`.

## Objectif

Sauvegarder et restaurer proprement les bases de données (sur l'hôte, en conteneur ou distantes) et les projets Docker Compose, sans script maison.

## Périmètre

### Sources typées
- Migration de `BackupJob.Sources` vers `JobSource` typé (`Path`, `Database`, `ComposeProject`), protocole mis à jour (`PROTOCOL.md`, section extensions), migration EF des jobs existants.
- Un job peut combiner plusieurs types de sources ; chaque base produit son propre snapshot tagué `bh-db:<instance>/<base>`.

### Intégration Docker (agent)
- Module activé uniquement par `docker.enabled` local ; options `allowExec` et `allowStopContainers`.
- `DiscoverDocker` : conteneurs de bases (moteur, version, projet Compose, identifiants exploitables oui/non) et projets Compose (`working_dir`).
- Accès au démon Docker par le socket local, via une bibliothèque cliente (Docker.DotNet) ou la CLI sans shell.

### Bases (F01, puis F03)
- `DatabaseInstance` : CRUD serveur, création en un clic depuis la découverte.
- Modèles de commandes internes par moteur ; lancement sans shell ; identifiants selon `DATABASES.md`.
- Dump en flux : `restic backup --stdin-from-command --stdin-filename ...`.
- Ordre : MariaDB, MySQL, PostgreSQL (rôles via `pg_dumpall --globals-only` + une base par `pg_dump -Fc`), puis MongoDB, Redis, SQLite (SQL Server reporté après la v1, `FEATURES.md`).
- Restic épinglé en version ≥ 0.17 (vérification au démarrage de l'agent).

### Restauration de base (F22)
- `RestoreDatabase` : snapshot, base source, instance cible, nom de base cible (défaut : `<base>_restore_<date>`).
- Écrasement d'une base existante : confirmation par saisie du nom + ré-authentification 2FA + audit.

### Cohérence Docker (F04) et configuration des stacks (F05)
- Option de job « arrêter le projet Compose pendant la sauvegarde », redémarrage garanti, durée maximale bornée.
- Source `ComposeProject` : dossier du projet, `.env` inclus par défaut avec option d'exclusion.

### Front
- Onglet « Docker » du détail agent, sélecteurs de sources typées dans l'éditeur de job, page Bases (instances) et écran de restauration de base, annulation d'une restauration, pastille Bases du tableau de bord.

## Critères d'acceptation

- [x] Pour chaque moteur : Testcontainers, jeu de données, sauvegarde, restauration vers une nouvelle base, contenu identique. (06b : fait pour MariaDB 11.4, MySQL 8.4 et PostgreSQL 17 avec restic 0.20.0, `RealEngineRestoreTests` : nouvelle base au contenu identique, refus d'une base existante sans écrasement, puis écrasement de la source modifiée. 06d, `RealMoreEnginesTests`, run complet de l'agent et vrai restic : MongoDB 8.0 restauré par l'agent dans une nouvelle base, refus d'une base existante, puis écrasement de la source modifiée ; Redis 7.4 et SQLite restaurés selon la procédure manuelle (écart validé, D5) : le RDB lu dans le snapshot recharge une nouvelle instance Redis (deux bases numérotées comparées), le fichier SQLite lu dans le snapshot passe `integrity_check` et contient la donnée.)
- [x] Mode « identifiants du conteneur » : aucun mot de passe stocké côté serveur ni présent dans les logs (test). (06d : MongoDB lu dans le conteneur et passé sur l'entrée de l'outil, `MoreEnginesCommandsTests`, `RealMoreEnginesTests`.) (06a-3 : `DatabaseInstanceTests.ADiscoveredContainer_BecomesAnInstance_WithItsCredentials` et `InvalidOrDuplicateInstances_AreRefused` côté serveur ; côté agent, `ContainerCredentialsTests` et `DumpCommandsTests` : valeur jamais en argument ni dans un message, `DatabaseCredentials` ne s'affiche pas ; vrais conteneurs dans `RealEngineDumpTests`.)
- [x] Un nom de base ou de conteneur malveillant (`; rm -rf /`, `$(...)`, guillemets) est rejeté et ne peut provoquer aucune injection (tests). (06a-2 pour les conteneurs ; 06a-3 : `DatabaseSourceTests`, `DatabaseInstanceTests` du domaine, `DumpCommandsTests.AMaliciousDatabaseName_IsRefused_WithoutBeingEchoed`, `DatabaseBackupTests.AMaliciousSource_IsRefused_BeforeAnySecret`.)
- [x] Intégration Docker désactivée : toute commande Docker reçue est refusée avec `ERROR_DISABLED` (06a-2 : `CommandDispatcherTests`, `DockerDiscovererTests.Disabled_IsRefused_WithoutRunningDocker`, aucun processus lancé ; `DiscoverDocker` est la seule commande Docker à ce stade ; 06a-3 : un dump en conteneur sans `docker.enabled` et `docker.allowExec` échoue avant toute demande de secrets et sans lancer `docker`, `DatabaseBackupTests.AContainerInstance_WithoutTheDockerIntegration_IsRefused_BeforeAnySecret` ; 06c : un arrêt de projet ou une source Compose sans `docker.enabled` / `docker.allowStopContainers` échoue avant toute demande de secrets et sans lancer `docker`, `ComposeBackupTests.WithoutAllowStopContainers_TheRunIsRefused_BeforeAnySecret` et `WithoutTheDockerIntegration_AComposeSource_IsRefused_BeforeAnySecret`).
- [x] Arrêt de projet : les conteneurs redémarrent après succès, échec et annulation (tests). (06c : `ComposeStopperTests` avec un faux `docker` : succès, échec, annulation (l'arrêt de l'agent annule le run), durée maximale dépassée, redémarrage en échec signalé, agent tué puis relancé ; `ComposeBackupTests` dans le run complet, sauvegarde entre `stop` et `start` ; `RealComposeTests` avec un vrai démon Docker : conteneurs du projet arrêtés pendant le travail et relancés après, y compris après un échec, ceux d'un autre projet intacts.)
- [x] Un dump qui échoue (mot de passe faux) marque le run en échec avec un message exploitable. (06a-3 : `DatabaseBackupTests.AFailedDump_FailsTheRun_WithAMaskedMessage`, client qui répond « Access denied » : run `FAILED`, base nommée, mot de passe masqué. 06d : `RealMoreEnginesTests.MongoDb_AWrongPassword_FailsTheRun_WithoutASnapshot` avec un vrai MongoDB : run `FAILED`, aucun snapshot.)
- [x] Aucun fichier de dump temporaire écrit sur disque (sauf SQLite, documenté). (06a-3 : MariaDB, MySQL et PostgreSQL passent par `restic --stdin-from-command`, aucun fichier. 06d : Redis par `--stdin-from-command`, MongoDB copié par l'agent dans `restic --stdin` ; SQLite par une copie `0600` supprimée après succès, échec et annulation, et purgée au démarrage, `MoreEnginesBackupTests`.)

## Découpage en sous-étapes

| Sous-étape | Contenu |
|---|---|
| 06a-1 | Sources typées : domaine `JobSource`, colonne jsonb et migration des jobs existants, `JobDefinition.sources` typé (champ 16), API `sources: [{type, path}]`, contrôle restic ≥ 0.17 |
| 06a-2 | Module Docker de l'agent (CLI `docker` sans shell, sous-commandes figées), `DiscoverDocker`, `ERROR_DISABLED`, registre local des conteneurs découverts, stockage et API de la découverte (F02) |
| 06a-3 | `DatabaseInstance` (CRUD, identifiants du conteneur ou stockés chiffrés), sources `Database`, dumps MariaDB / MySQL / PostgreSQL en flux, un snapshot par base (F01) |
| 06b | `RestoreDatabase` : `restic dump` vers l'outil du moteur, nouvelle base par défaut, écrasement avec nom saisi + TOTP + audit (F22) |
| 06c | Arrêt du projet Compose pendant la sauvegarde avec redémarrage garanti (F04), source `ComposeProject` avec `.env` (F05) |
| 06d | MongoDB, Redis, SQLite (F03) |
| 06e | Front (onglet Docker, sources typées, instances, restauration, annulation, pastille Bases), E2E, tag `v0.6.0` |

Décisions du découpage (2026-12-11) :

- 06a et 06c sont redécoupées (règle des 3 fonctionnalités) ; le front est regroupé en fin de phase, comme en phase 04.
- Accès à Docker par la **CLI `docker` sans shell** plutôt que Docker.DotNet : `restic --stdin-from-command` garde le code de sortie du dump, aucune dépendance de plus dans l'agent, et `docker exec -e VAR` sans valeur prend le mot de passe dans l'environnement du processus (jamais en argument). La CLI doit être présente sur l'hôte.
- **SQL Server reporté** après la v1 (fichier temporaire obligatoire).
- Protocole : le champ 4 de `JobDefinition` est retiré sans compatibilité (avant la 1.0, agents et serveur sont mis à jour ensemble).
- Restauration par-dessus une base existante (06b) : PostgreSQL `pg_restore --clean --if-exists` ; MariaDB / MySQL : le dump recrée ses tables (`DROP TABLE` en tête de chacune), les tables absentes du dump restent.
- Paquets prévus : `Testcontainers.MariaDb` et `Testcontainers.MySql` (06a-3), `Testcontainers.MongoDb` et `Testcontainers.Redis` (06d), tous MIT, tests seulement ; restic réel (BSD-2) dans le job de tests Linux de la CI (06a-3).

### Notes de la sous-étape 6a-1

- Les sources sont une colonne **jsonb** de `BackupJobs` (`[{"type":"path","path":...}]`), comme `Bandwidth`, plutôt qu'une table `JobSource` : elles sont toujours lues et écrites avec le job. La migration `TypedJobSources` convertit chaque chemin de l'ancienne colonne `text[]` dans l'ordre (nouvelle colonne puis renommage : PostgreSQL refuse une sous-requête dans `ALTER COLUMN ... USING`) ; le retour arrière ne garde que les sources `path`.
- Le contrat ne déclare que `PathSource` : `DatabaseSource` et `ComposeProjectSource` arrivent avec leur sous-étape (pas de message inutilisé dans le contrat).
- API : `sources` est une liste d'objets `{ "type": "path", "path": "/srv" }` en lecture comme en écriture ; un type inconnu (casse comprise) est refusé en 400 (`errors.sources`). Le front garde la saisie en texte, convertie en sources `path`.
- restic ≥ 0.17 : contrôlé au démarrage de l'agent (erreur dans le journal) et avant chaque run sur la dernière version détectée ; voir `PROTOCOL.md`, « Sources typées (phase 06) ».

### Notes de la sous-étape 6a-2

- Module `src/BackupHub.Agent/Docker/` : `DockerCli` (trois commandes figées : `version`, `ps --quiet --no-trunc`, `inspect --type container --format <modèle>` par lots de 50), `DockerEngines` (moteur par l'image, port, identifiants par noms de variables), `DockerNames` (règles de forme), `DockerDiscoverer` (une découverte à la fois, `ERROR_BUSY` sinon) et `DiscoveredContainers` (registre local `docker-containers.json`, remplacé en bloc, relu au démarrage avec les mêmes contrôles). Décisions validées : `docker.path` absolu optionnel, sinon liste fixe par système, jamais le `PATH` ; environnement vide, donc démon local par défaut (pas de `DOCKER_HOST`) ; registre persisté ; découverte à la demande seulement.
- Les valeurs des variables d'environnement ne quittent jamais le processus `docker` : le modèle d'`inspect` passe chaque entrée par `split` et ne garde que le nom (vérifié avec un vrai démon Docker 29). L'agent coupe en plus tout ce qui suit un `=` (test avec un faux `docker` qui renvoie `POSTGRES_PASSWORD=<valeur>` : ni la réponse, ni le registre, ni le journal ne contiennent la valeur).
- Un conteneur dont l'identifiant, le nom, l'image ou le projet sort des règles est écarté par l'agent (nombre dans le journal) ; le serveur revérifie tout (`DockerDiscovery.IsValid`) et refuse la réponse entière sinon.
- Serveur : entité `DockerDiscovery` (une ligne par agent, deux colonnes jsonb, migration `AddDockerDiscovery`), `IDockerDiscoveries` / `EfDockerDiscoveries`, `DockerEndpoints` (`GET /api/v1/agents/{id}/docker`, `POST .../docker/discover` audité `DockerDiscoveryRequested`), délai `BackupHub:Agents:DockerDiscoveryTimeout` (7 min). Le moteur s'appelle `DatabaseEngine` dans le domaine (`mariadb`, `mysql`, `postgresql`, `mongodb`, `redis` dans l'API), réutilisé par `DatabaseInstance` en 06a-3.
- À valider à la main : agent Windows 11 avec Docker Desktop (chemin par défaut, environnement vide et tube nommé) et macOS.

### Notes de la sous-étape 6a-3

- Une seule sous-étape et une seule PR pour les trois fonctionnalités (instances, sources `Database`, dumps), à la demande du propriétaire, malgré la règle des 3 fonctionnalités.
- Serveur : entité `DatabaseInstance` (migration `AddDatabaseInstances`), `IDatabaseInstances` / `EfDatabaseInstances`, `DatabaseEndpoints` (`/api/v1/databases` : liste, détail, création, `POST /from-discovery`, modification, suppression ; audit `DatabaseInstanceCreated`, `DatabaseInstanceUpdated`, `DatabaseInstanceDeleted`). Mot de passe chiffré avec la clé du tenant (but `database-password`), jamais renvoyé (`hasStoredPassword` seulement). Création en mode conteneur seulement pour un conteneur de la dernière découverte de l'agent, avec le même moteur (409 `container_not_discovered`, `engine_not_supported`). Une instance utilisée par un job ne se supprime pas (409 `database_instance_in_use`, `jobs`).
- Sources : `{ "type": "database", "instanceId": ..., "databases": [...] }` (liste vide ou absente : toutes). Un job ne vise qu'une instance de son agent, une fois (400 `database_instance_unknown`). Les paramètres de l'instance partent avec chaque `RunJobNow` et `SyncSchedule` ; la révision du planning inclut celle des instances. Le front garde les sources `database` d'un job à l'enregistrement (éditeur de chemins seulement, la saisie arrive en 06e).
- Agent : module `src/BackupHub.Agent/Databases/` (`DatabaseTarget` revérifie la source, `ContainerCredentials` lit les identifiants du conteneur, `DumpCommands` construit les commandes, `DatabaseTools` trouve les clients de l'hôte, `DatabaseDumper` prépare les dumps). Décisions validées : identifiants du conteneur lus au moment du dump par un modèle d'`inspect` figé (S10 précisé), `_FILE` refusé au dump et plus compté par la découverte, utilisateur saisi prioritaire, modes local et distant inclus avec clients à chemins fixes (`databases.tools`), « toutes les bases » sans les bases système, rôles PostgreSQL dans un snapshot `_globals`.
- Écarts au plan, à valider : la rétention passe de `--group-by=` à `--group-by=tags` (sinon les snapshots des bases et des chemins se mélangeraient dans un seul groupe) ; le fichier d'une base PostgreSQL finit en `.dump` (format custom, pas du SQL) ; MySQL ajoute `--set-gtid-purged=OFF` et les deux moteurs `--no-tablespaces` (pas de privilège `PROCESS` exigé).
- Tests : domaine, agent (faux restic et faux clients : arguments, environnement, refus avant secrets, masquage), serveur (CRUD, chiffrement, isolation, secrets, `RunJobNow`), et vrais moteurs (`RealEngineDumpTests` : MariaDB 11.4, MySQL 8.4, PostgreSQL 17 par Testcontainers, `docker exec`, vrai restic 0.20.0 sur un dépôt local puis `restic dump`). La CI Linux installe restic épinglé (même somme que `deploy/agent/tools.json`).
- À valider à la main : clients sur l'hôte sous Windows 11 et macOS (emplacements par défaut), dump en conteneur avec Docker Desktop.
### Notes de la sous-étape 6b

- Décisions validées : snapshot `latest` (dernier tagué `bh-db:<instance>/<base>`) ou identifiant explicite, la liste des snapshots arrivant en phase 07 (D1) ; entité dédiée `DatabaseRestore` plutôt qu'un `JobRun` (D2) ; rôles PostgreSQL (`_globals`) jamais restaurés automatiquement, propriétaires gardés sur la même instance, `--no-owner --no-privileges` vers une autre, procédure manuelle dans `DATABASES.md` (D3) ; contrat, agent et serveur dans une seule PR (D4).
- API, contrôles, clients et échec partiel : `DATABASES.md`, « Mise en oeuvre (06b) » ; message et RPC : `PROTOCOL.md`, « Restauration de base ». Cible limitée aux instances du même agent et du même moteur ; un autre agent (F25) attend la phase 07.
- Écarts au plan, validés le 2026-12-11 : pas de message `RestoreEvent` à part, la restauration remonte par `JobEvent` avec le déclencheur `DATABASE_RESTORE` (= 3) et `run_id` = `restore_id`, ce qui réutilise la file durable des événements, le battement de cœur et le créneau unique de run ; MariaDB / MySQL lisent le dump avec `--binary-mode` (un dump peut contenir des octets nuls ou des séquences qui coupent le client en mode texte) ; `pg_restore` tourne avec `--single-transaction --exit-on-error` (rien n'est gardé en cas d'erreur ; vérifié depuis un tube non positionnable, avec et sans `--clean --if-exists`).
- Agent : `RestoreCommands` (validation de la requête, modèles d'arguments), `DatabaseRestorer` (contrôles locaux avant les secrets, liste, création, flux), `ChildProcessRunner.PipeAsync` (copie de la sortie de restic dans l'entrée du client, sans shell ni fichier ; restic en échec tue le client), `GrpcRestoreSecretsClient` (jamais de cache local). `DatabaseDumper` expose ses contrôles et la résolution des identifiants pour les partager.
- Serveur : `EfDatabaseRestores` (préparation, événements, secrets, balayage des restaurations perdues), `DatabaseRestoreEndpoints`, `GetRestoreSecrets` dans la passerelle ; migration `AddDatabaseRestores`. Audit : `DatabaseRestoreRequested` (accordée ou refusée, avec `reason`), `RestoreSecretsIssued`, `DatabaseRestoreFinished`.
- L'API d'annulation d'une restauration n'est pas encore exposée (l'agent accepte déjà `CancelRun` avec son identifiant) : à prévoir avec le front (06e).
- Tests : domaine (`DatabaseRestoreTests`), agent (`RestoreCommandsTests`, `DatabaseRestorerTests` avec faux restic et faux client, restauration dans `RunCoordinatorTests`), serveur (`DatabaseRestoreTests` : nom par défaut, secrets limités à la cible et refusés après la fin, nom saisi et TOTP, agent occupé, refus avant l'agent, isolation), vrais moteurs (`RealEngineRestoreTests`).
- À valider à la main : restauration avec les clients installés sur l'hôte sous Windows 11 et macOS, et en conteneur avec Docker Desktop.

### Notes de la sous-étape 6c

- Décisions validées le 2026-12-11 : arrêt par `docker ps --filter label=com.docker.compose.project=<projet>` puis `docker stop` / `docker start` des seuls conteneurs arrêtés par l'agent, pas `docker compose stop` (D1) ; marqueur `docker-stopped.json` écrit avant l'arrêt et relu au démarrage de l'agent (D2) ; ordre pré-hook, dumps, arrêt, chemins et sources Compose, redémarrage, rétention, post-hook (D3) ; durée maximale 60 s à 6 h, défaut 30 min, redémarrage forcé et run en échec au-delà, redémarrage tenté deux fois (D4) ; un snapshot `bh-compose:<projet>` par source Compose (D5) ; exclusions `<dossier>/**/.env` et `<dossier>/**/.env.*`, refus d'un dossier contenant un caractère de motif quand l'exclusion est demandée (D6).
- Écart au plan : le mode d'arrêt est stocké en deux colonnes plates de `BackupJobs` (`ConsistencyProject`, `ConsistencyMaxStopSeconds`, migration `AddDockerConsistency`), comme les hooks, plutôt qu'en jsonb. Le message `DockerConsistency` perd `stop_project` de la forme cible (sa présence suffit).
- Contrat : `JobSource.compose` (3), `ComposeProjectSource { project, include_env_files }`, `JobDefinition.docker_consistency` (17), `DockerConsistency { project, max_stop_seconds }`. Le serveur n'envoie que des noms de projet ; le dossier vient du registre de l'agent, qui garde désormais aussi les projets (`DiscoveredProject`).
- Agent : `Docker/ComposeStopper` (refus locaux, `RunStoppedAsync`, redémarrage, marqueur) et `ComposeRecovery` (service hébergé enregistré avant le planificateur) ; `DockerCli` gagne `ProjectContainerIdsAsync`, `StopAsync`, `StartAsync` (2 min chacune) ; `BackupExecutor` gagne les sources Compose (`ComposeTarget`, `ComposeBackupArguments`) et l'ordre avec arrêt. Nouveaux échecs `DockerRefused` et `DockerStop`.
- Serveur : `ComposeProjectSource` et `DockerConsistency` dans le domaine, `EfBackupJobs` refuse un projet absent de la dernière découverte de l'agent, sans dossier ou hors racines pour une source (400 `compose_project_unknown`, `projects`). Le front renvoie les sources `database` et `compose` et le mode d'arrêt tels quels à l'enregistrement ; la saisie arrive en 06e.
- Tests : domaine (`ComposeSourceTests`), agent (`ComposeStopperTests`, `ComposeBackupTests`, `RealComposeTests` avec vrai Docker et vrai restic : `.env` présents ou absents du snapshot), serveur (`ComposeJobTests`), front (`JobsPage.test.tsx`).
- À valider à la main : arrêt d'un vrai projet Compose (`depends_on`, redémarrage dans l'ordre), Docker Desktop sous Windows 11 et macOS (chemin du dossier, exclusion des `.env` avec des chemins Windows).

### Notes de la sous-étape 6d

- Une seule sous-étape et une seule PR (validé le 2026-12-11). Décisions validées : D1 MongoDB en flux, mot de passe sur l'entrée standard des outils (`mongodump`, `mongorestore`, `mongosh` le lisent quand l'entrée n'est pas un terminal, vérifié sur `mongo:8.0`), l'agent copiant la sortie du dump dans `restic backup --stdin` (restic ne passe pas d'entrée à `--stdin-from-command`) ; D2 restauration MongoDB automatisée (`mongorestore --nsFrom/--nsTo`, `--drop` en écrasement) ; D3 Redis sauvegardé en un snapshot `_all` (`redis-cli --rdb -`, `REDISCLI_AUTH`), restauration manuelle ; D4 SQLite en mode local avec `filePath`, copie `sqlite3 .backup` en `0600`, un snapshot `main`, restauration manuelle (écrire un fichier sur l'hôte relève de la phase 07) ; D5 critère « restauration vers une nouvelle base » couvert pour Redis et SQLite par la procédure manuelle dans le test.
- Domaine : `DatabaseEngine.Sqlite`, `DatabaseInstance.FilePath` (migration `AddSqliteFilePath`), règles par moteur (SQLite local, chemin absolu, ni port ni identifiants ; Redis peut stocker un mot de passe sans utilisateur), `DatabaseNames.IsSavedWhole` et `CanRestore`. Serveur : `filePath` dans l'API des instances et dans `DatabaseSource.file_path` ; un job qui liste des bases d'une instance Redis ou SQLite est refusé (400, `errors.sources`) ; leur restauration répond 409 `restore_not_supported` (code renommé, ex-`engine_not_supported` de la restauration). La création depuis la découverte accepte désormais MongoDB et Redis.
- Agent : `DatabaseTarget` (règles par moteur, `NamedDatabases`, `IsFilePath`), `DumpCommands` (modèles MongoDB, Redis, SQLite ; `DatabaseCommand.Input`), `DatabaseTools` (5 clients de plus), `ContainerCredentials` (jeux MongoDB et Redis), `DatabaseDumper` (copie SQLite, `PurgeCopies`), `DumpCopyCleanup` (purge au démarrage), `BackupExecutor` (fichier SQLite contrôlé par `PathGuard`, `RunPipedDumpAsync`, `RunCopyAsync`), `RestoreCommands` / `DatabaseRestorer` (MongoDB, pas de `CREATE DATABASE`), `ChildProcessRunner` (`ChildProcessStart.Input`, flux d'entrée pour `RunAsync`, entrée du consommateur d'un tuyau).
- Écart : un dump MongoDB en échec est rapporté avec un code de sortie neutre, pour qu'un code 12 du client ne soit pas lu comme « mauvais mot de passe du dépôt ».
- Tests : domaine (`DatabaseInstanceTests`), agent (`MoreEnginesCommandsTests`, `MoreEnginesBackupTests` avec faux restic et faux clients, `RestoreCommandsTests`, `ChildProcessRunnerTests`), serveur (`DatabaseInstanceTests.SqliteAndRedis_AreSavedWhole_AndTheAgentGetsTheSqliteFile`), vrais moteurs (`RealMoreEnginesTests` : MongoDB 8.0 et Redis 7.4 par Testcontainers, `sqlite3` de l'hôte, vrai restic 0.20.0). La CI Linux installe `sqlite3` s'il manque. Images de test non distribuées : `mongo:8.0` (SSPL), `redis:7.4-alpine` (BSD-3, avant Redis 8).
- À valider à la main : clients MongoDB, Redis et `sqlite3` sur l'hôte sous Windows 11 et macOS (emplacements par défaut, `databases.tools`), chemins SQLite Windows, Redis managé (droit `SYNC`), MongoDB avec un utilisateur authentifié sur une autre base que `admin` (non pris en charge, à documenter si besoin).

### Notes de la sous-étape 6e

- Décisions validées le 2026-12-11 : instances sur une page `/databases` (entrée « Bases » de la barre) ; l'annulation d'une restauration (renvoyée à 06e par 6b) et la pastille « Bases » du tableau de bord sont faites dans cette sous-étape, au-delà des 3 fonctionnalités, à la demande du propriétaire. Aucun nouveau paquet.
- Serveur (petit) : `POST /api/v1/databases/restores/{restoreId}/cancel` (administrateur, `CancelRun` avec l'identifiant de la restauration, 202 une fois acquitté, 409 `restore_not_running`, audit `DatabaseRestoreCancelRequested`) ; `health.databases { total, online }` dans `GET /api/v1/dashboard` (instances des agents actifs). Tests : `DatabaseRestoreTests.Cancel_SendsCancelRun_ForARunningRestoreOnly_AndIsAudited`, `DashboardTests.TheKpis_AndTheHealth_AreExact`.
- Front : `src/docker/` (`dockerApi`, `DockerTab`), `src/databases/` (`databasesApi`, `engines`, `instanceDraft`, `InstanceDialog`, `DatabasesPage`, `RestoreDialog`, `ManualRestore`, `RestoreStatusBadge`), `src/jobs/` (`typedSources`, `TypedSourcesEditor`, prérempli par `?new=1&agent=&database=&compose=`). Détail dans `DATABASES.md`, « Interface (06e) ».
- Choix : la restauration par défaut va vers une **nouvelle base** ; l'écrasement n'est jamais préselectionné et le code TOTP est vidé après un refus ; les valeurs de variables d'environnement n'atteignent jamais l'écran ; les listes de bases d'une source se saisissent en texte (le serveur ne liste pas les bases d'une instance) ; les erreurs sont expliquées par leur `code`, jamais par le texte du serveur.
- Tests : vitest (`DockerTab.test`, `DatabasesPage.test`, `RestoreDialog.test`, `TypedSources.test`, tableau de bord), E2E (`docker and databases`, faux `docker`, faux restic et rclone ; découverte, job avec base, Compose et arrêt, deux restaurations dont un écrasement avec vrai TOTP, annulation, procédure Redis, audit).
- Reste hors périmètre : la légende Fichiers / Bases des prochaines exécutions du tableau de bord ; la liste des snapshots d'une base (phase 07).
- À valider à la main : l'ensemble avec un vrai Docker et de vrais moteurs (agent Linux), puis Windows 11 et macOS.

