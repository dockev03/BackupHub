# Sauvegarde des bases de données

Couvre F01, F02, F03, F04, F05 et F22.

## Principe

Une base n'est jamais copiée au niveau fichiers pendant qu'elle tourne. L'agent lance l'outil de dump officiel du moteur et **envoie sa sortie en flux directement dans Restic** :

```
restic backup --stdin-from-command --stdin-filename <moteur>/<instance>/<base>.sql -- <commande de dump>
```

- Aucun fichier temporaire sur disque (seule exception : SQLite, voir « Mise en oeuvre (06d, F03) »).
- Le flux est chiffré et dédupliqué par Restic comme le reste.
- Restic considère la sauvegarde en échec si la commande de dump sort avec un code non nul.
- Fonction disponible depuis Restic 0.17 : la version épinglée doit être ≥ 0.17.

## Types de source d'un job

Un job contient une liste de sources typées :

| Type | Contenu |
|---|---|
| `Path` | Chemins de fichiers/dossiers (existant) |
| `Database` | Référence à une instance de base + liste de bases (ou « toutes ») |
| `ComposeProject` | Configuration d'un projet Docker Compose (F05) |

Les sources `Database` produisent un snapshot par base, tagué `bh-job:<jobId>`, `bh-db:<instance>/<base>`, ce qui simplifie la restauration ciblée. Les sources `ComposeProject` produisent un snapshot par projet, tagué `bh-job:<jobId>`, `bh-compose:<projet>` (06c).

## Instances de bases

Une `DatabaseInstance` appartient à un agent et décrit **comment joindre** le moteur :

| Mode | Description | Outils nécessaires |
|---|---|---|
| `DockerContainer` | Le dump s'exécute **dans** le conteneur via `docker exec` | Aucun sur l'hôte, ceux de l'image |
| `Local` | Moteur installé sur l'hôte, socket ou localhost | Client du moteur sur l'hôte |
| `Remote` | Moteur joignable par le réseau depuis l'agent | Client du moteur sur l'hôte |

### Identifiants

Deux options, au choix par instance :

1. **Depuis le conteneur** (mode Docker, recommandé) : au moment du dump, l'agent lit lui-même la valeur d'une liste fermée de variables du conteneur (modèle d'`inspect` figé), choisit un jeu complet et passe le mot de passe à `docker exec --env MYSQL_PWD` (ou `PGPASSWORD`) sans valeur sur la ligne de commande. **Le secret ne quitte jamais la machine** et n'est jamais stocké côté serveur. Ordre des jeux : utilisateur et mot de passe d'abord, administrateur ensuite :

   | Moteur | Jeux, dans l'ordre |
   |---|---|
   | MariaDB | `MARIADB_USER` + `MARIADB_PASSWORD` ; `MYSQL_USER` + `MYSQL_PASSWORD` ; `root` + `MARIADB_ROOT_PASSWORD` ; `root` + `MYSQL_ROOT_PASSWORD` |
   | MySQL | `MYSQL_USER` + `MYSQL_PASSWORD` ; `root` + `MYSQL_ROOT_PASSWORD` |
   | PostgreSQL | `POSTGRES_USER` (défaut `postgres`) + `POSTGRES_PASSWORD` ; `POSTGRESQL_USERNAME` + `POSTGRESQL_PASSWORD` ; `postgres` + `POSTGRESQL_POSTGRES_PASSWORD` |
   | MongoDB (06d) | `MONGO_INITDB_ROOT_USERNAME` + `MONGO_INITDB_ROOT_PASSWORD` ; `MONGODB_ROOT_USER` (défaut `root`) + `MONGODB_ROOT_PASSWORD` (Bitnami) |
   | Redis (06d) | `default` + `REDIS_PASSWORD` (Bitnami) |

   Un utilisateur saisi sur l'instance est prioritaire : il désigne le jeu de cet utilisateur, et l'exécution échoue s'il n'y en a pas. Les variantes `_FILE` (secret Docker monté dans le conteneur) ne sont pas lues : le run échoue avec un message qui invite à stocker les identifiants côté serveur.
2. **Stockés côté serveur** : utilisateur/mot de passe chiffrés comme les autres secrets (clé du tenant), transmis via `GetJobSecrets` (`database_passwords`, par instance), passés au processus de dump par variable d'environnement (`MYSQL_PWD`, `PGPASSWORD`, `REDISCLI_AUTH`) ou, pour MongoDB, sur l'entrée standard de l'outil (06d), **jamais en argument**. Un mot de passe stocké exige son utilisateur, sauf pour Redis (`requirepass`, utilisateur `default`). SQLite n'a pas d'identifiants. Sans mot de passe ni identifiants du conteneur, l'agent se connecte avec l'utilisateur saisi ou l'administrateur du moteur (`root`, `postgres`), sans mot de passe (authentification par socket par exemple).

Recommandation affichée dans l'UI : utiliser un compte dédié en lecture seule pour les dumps.

## Commandes par moteur (construites par l'agent)

Le serveur n'envoie que des **paramètres validés** (moteur, mode, hôte, port, utilisateur, noms de bases conformes à une expression régulière stricte). L'agent assemble la commande à partir de modèles internes, non modifiables à distance.

| Moteur | Dump | Options clés |
|---|---|---|
| MariaDB | `mariadb-dump` | `--single-transaction --routines --triggers --events --no-tablespaces` |
| MySQL | `mysqldump` | `--single-transaction --routines --triggers --events --no-tablespaces --set-gtid-purged=OFF` |
| PostgreSQL | `pg_dump` (une base) / `pg_dumpall --globals-only` (rôles) | format custom `-Fc` pour restauration sélective |
| MongoDB (F03) | `mongodump --archive --db=<base>` | `--gzip` désactivé (déduplication Restic) ; mot de passe sur l'entrée standard (06d) |
| Redis (F03) | `redis-cli --rdb -` | toute l'instance (toutes les bases numérotées) en un fichier RDB |
| SQLite (F03) | `sqlite3 -batch -bail <fichier> ".backup '<copie>'"` puis lecture | copie cohérente via l'API de backup SQLite, **seul dump écrit sur disque** (06d) |
| SQL Server | `sqlcmd` + `BACKUP DATABASE ... TO URL`/fichier puis flux | **reporté après la v1** (décision du 2026-12-11, `FEATURES.md`) : fichier temporaire obligatoire |

L'ordre d'implémentation : MariaDB, MySQL, PostgreSQL d'abord ; F03 (MongoDB, Redis, SQLite) en fin de phase 06.

### Mise en oeuvre (06a-3)

- **Une base par snapshot.** Chaque base devient un `restic backup --stdin-from-command` tagué `bh-job:<job>` et `bh-db:<instance>/<base>`, fichier `<moteur>/<instance>/<base>.sql` (`.dump` pour le format custom de PostgreSQL). Les chemins d'un job passent en premier, puis chaque base ; le résumé du run additionne les compteurs et garde l'identifiant du snapshot des chemins (sinon celui de la dernière base).
- **« Toutes les bases ».** L'agent liste les bases avec une requête figée (`SHOW DATABASES`, ou `pg_database` sans les modèles ni les bases fermées aux connexions). MariaDB et MySQL excluent `information_schema`, `performance_schema`, `sys` et `mysql`. Un nom hors règle est ignoré avec un avertissement dans le run.
- **Rôles PostgreSQL.** Un snapshot à part, tagué `bh-db:<instance>/_globals`, fichier `postgresql/<instance>/_globals.sql` (`pg_dumpall --globals-only`). Si l'utilisateur ne peut pas lire les mots de passe des rôles, l'agent recommence avec `--no-role-passwords` et le run porte un avertissement. Un nom de base ne peut pas commencer par `_`.
- **Échec.** Un dump en échec fait échouer le run, avec un message sans secret ; les snapshots déjà faits restent, la rétention attend un run complet.
- **Rétention.** `restic forget` regroupe par tags (`--group-by=tags`) : les snapshots des chemins forment un groupe, chaque base le sien, et chacun garde ses `--keep-*`.
- **Clients sur l'hôte** (modes local et distant) : chemin absolu dans `databases.tools` d'`agent.json`, sinon liste fixe d'emplacements par système (`/usr/bin`, `/usr/local/bin` ; Homebrew et `libpq` sous macOS ; `C:\Program Files\PostgreSQL\<version>\bin`, `MariaDB <version>\bin`, `MySQL\MySQL Server <version>\bin` sous Windows), jamais le `PATH`. Un client absent fait échouer le run avant la demande des secrets.
- **Connexion.** En conteneur : socket du serveur (`--port` ajouté pour PostgreSQL si le port n'est pas 5432). Local : socket, ou `127.0.0.1` et le port s'il est saisi. Distant : hôte et port (défaut du moteur).
- **Environnement.** restic transmet son environnement à la commande de dump : le mot de passe du dépôt et les jetons rclone y sont visibles, comme pour un hook (`SECURITY.md` S9).

### Mise en oeuvre (06d, F03)

- **MongoDB.** Une base par snapshot, fichier `mongodb/<instance>/<base>.archive` (`mongodump --quiet --archive --db=<base>`). Les outils MongoDB ne lisent aucune variable de mot de passe et `--password` serait un argument : avec un mot de passe, l'agent passe `--username=<u> --authenticationDatabase=admin` et écrit le mot de passe suivi d'un retour à la ligne sur l'entrée standard de l'outil (vérifié avec `mongodump`, `mongorestore` et `mongosh` de l'image `mongo:8.0`). restic ne transmet pas d'entrée à une commande `--stdin-from-command` : l'agent lance donc lui-même `mongodump` et copie sa sortie dans `restic backup --stdin` (toujours sans fichier). Si le dump échoue, restic est tué avant la fin de son entrée et ne crée aucun snapshot ; le dump ne reçoit que son propre environnement, pas celui de restic. « Toutes les bases » : `mongosh --quiet --norc --eval <script figé listDatabases>`, sans `admin`, `config` ni `local`. Un nom de base MongoDB ne contient pas de `$` (interdit par MongoDB, et marque de variable de `--nsFrom`). Les utilisateurs sont authentifiés sur la base `admin`.
- **Redis.** Un seul snapshot par instance, tagué `bh-db:<instance>/_all`, fichier `redis/<instance>/_all.rdb` (`redis-cli --rdb -`, par `--stdin-from-command`) : le fichier RDB contient toutes les bases numérotées. Une source Redis ne liste aucune base (400 sinon). Mot de passe dans `REDISCLI_AUTH` ; `--user` seulement pour un utilisateur ACL nommé. `--rdb` exige le droit de réplication (`SYNC`), que certains Redis managés refusent.
- **SQLite.** Instance en mode local avec `filePath` (chemin absolu du fichier sur l'hôte de l'agent), sans port, utilisateur ni mot de passe. L'agent contrôle le fichier comme une source chemin (racines et exclusions, liens résolus, `SECURITY.md` S4), avant toute demande de secrets. Un seul snapshot par instance, tagué `bh-db:<instance>/main`, fichier `sqlite/<instance>/main.sqlite`. `sqlite3 -batch -bail <fichier> ".backup '<copie>'"` (API de sauvegarde en ligne de SQLite, copie cohérente même en mode WAL) écrit dans `<data>/dumps/sqlite-<uuid>.db`, créé vide en `0600` dans un dossier `0700` (dossier de données de l'agent, jamais navigable ni sauvegardé), puis l'agent lit la copie dans `restic backup --stdin` et la supprime dans un `finally` (succès, échec, annulation). Les copies laissées par un agent tué sont supprimées au démarrage et avant chaque sauvegarde SQLite. Il faut prévoir la place d'une copie de la plus grosse base. Sous Windows, `sqlite3` n'a pas d'emplacement habituel : le déclarer dans `databases.tools`.
- **Clients sur l'hôte.** `mongodump`, `mongorestore`, `mongosh`, `redis-cli`, `sqlite3` : `databases.tools`, sinon `/usr/bin`, `/usr/local/bin` (Linux), Homebrew (macOS, `/usr/bin/sqlite3` livré avec le système), `C:\Program Files\MongoDB\Tools\<version>\bin`, `C:\Program Files\mongosh`, `C:\Program Files\Redis` (Windows). En conteneur, ceux de l'image (`docker exec`, `--interactive` pour un outil qui lit son entrée).
- **Restauration.** MongoDB est restauré par l'agent (F22, ci-dessous). Redis et SQLite se restaurent à la main (le serveur répond 409 `restore_not_supported`, l'agent refuse aussi) : Redis ne recharge pas un RDB à chaud, et restaurer un fichier SQLite écrirait sur l'hôte. Commandes ci-dessous et dans `RESTORE-MANUAL.md`.
  - Redis : `restic -r <dépôt> dump --tag bh-db:<instance>/_all --target dump.rdb latest /redis/<instance>/_all.rdb`, arrêter Redis, remplacer le `dump.rdb` de son dossier de données (`dir` de la configuration) et relancer ; avec l'AOF activée, la désactiver le temps du premier démarrage puis la réactiver (`CONFIG SET appendonly yes`).
  - SQLite : `restic -r <dépôt> dump --tag bh-db:<instance>/main --target <nouveau fichier> latest /sqlite/<instance>/main.sqlite`, puis `sqlite3 <nouveau fichier> "PRAGMA integrity_check;"`. Remplacer le fichier d'origine seulement application arrêtée (et supprimer ses fichiers `-wal` et `-shm`).

## Découverte automatique (F02)

Si `docker.enabled = true` dans `agent.json`, l'agent, à la demande d'un administrateur (`DiscoverDocker`, pas de découverte automatique) :

1. liste les conteneurs en cours d'exécution (`docker ps`), puis les décrit (`docker inspect` avec un modèle figé) : CLI `docker` lancée sans shell et avec un environnement vide, sous-commandes figées (`PROTOCOL.md`, « Découverte Docker ») ;
2. identifie les moteurs par l'image (dernier segment du dépôt : `mariadb` ; `mysql`, `mysql-server` ; `postgres`, `postgresql`, `postgis` ; `mongo`, `mongodb` ; `redis`), la version par le tag, et le port interne (celui du moteur s'il est exposé ou si rien ne l'est, sinon le plus petit port TCP exposé) ;
3. remonte au serveur : identifiant et nom du conteneur, image, projet Compose (label `com.docker.compose.project`), moteur, version, port, présence de variables d'identifiants exploitables (oui/non, jamais leur valeur), et la liste des projets Compose avec leur dossier (`com.docker.compose.project.working_dir`).

Seuls les **noms** des variables d'environnement sortent du processus `docker` (fonction `split` du modèle d'`inspect`) ; l'agent coupe en plus tout ce qui suit un `=`. « Identifiants exploitables » veut dire qu'un jeu complet est présent. Une variante `_FILE` ne compte pas (06a-3) : l'agent ne lit pas les fichiers du conteneur.

| Moteur | Jeux reconnus |
|---|---|
| MariaDB | `MARIADB_ROOT_PASSWORD` ; `MYSQL_ROOT_PASSWORD` ; `MARIADB_USER` + `MARIADB_PASSWORD` ; `MYSQL_USER` + `MYSQL_PASSWORD` |
| MySQL | `MYSQL_ROOT_PASSWORD` ; `MYSQL_USER` + `MYSQL_PASSWORD` |
| PostgreSQL | `POSTGRES_PASSWORD` ; `POSTGRESQL_POSTGRES_PASSWORD` ; `POSTGRESQL_USERNAME` + `POSTGRESQL_PASSWORD` (Bitnami) |
| MongoDB | `MONGO_INITDB_ROOT_USERNAME` + `MONGO_INITDB_ROOT_PASSWORD` ; `MONGODB_ROOT_PASSWORD` (Bitnami) |
| Redis | `REDIS_PASSWORD` (Bitnami ; l'image officielle n'a pas de mot de passe par défaut) |

L'agent garde les conteneurs trouvés dans un **registre local** (`docker-containers.json`), remplacé à chaque découverte : une base « en conteneur » ne pourra viser qu'un conteneur de ce registre (`SECURITY.md` S10). Le serveur garde la dernière découverte de chaque agent (`DockerDiscovery`) et l'API la sert (`GET /api/v1/agents/{id}/docker`). L'UI propose alors « Sauvegarder cette base » en un clic (onglet « Docker », 06e).

## Mode cohérence Docker (F04)

Option d'un job portant sur les volumes d'un projet Compose : arrêter les conteneurs du projet (`docker compose stop` via le label `working_dir` ou `docker stop` des conteneurs du projet), sauvegarder, redémarrer **dans tous les cas**, y compris en cas d'échec ou d'annulation.

- Disponible uniquement si `docker.allowStopContainers = true` localement.
- Durée maximale d'arrêt configurable ; au-delà, redémarrage forcé et run en échec.
- Une sauvegarde de base en flux est toujours préférable quand elle suffit ; l'UI le rappelle.

### Mise en oeuvre (06c)

- **Réglage du job.** `dockerConsistency: { "project": "shop", "maxStopSeconds": 1800 }` (absent ou `null` : rien n'est arrêté). Le projet doit figurer dans la dernière découverte de l'agent (400 `compose_project_unknown`, `projects`) ; `maxStopSeconds` va de 60 à 21 600 (défaut 1 800). Le serveur n'envoie que le nom du projet (`JobDefinition.docker_consistency`).
- **Contrôles de l'agent avant les secrets.** `docker.enabled` et `docker.allowStopContainers` dans `agent.json`, nom de projet valide, projet présent dans le registre local de la dernière découverte (`docker-containers.json`), durée dans les bornes. Tout refus fait échouer le run sans rien lancer.
- **Arrêt.** `docker ps --quiet --no-trunc --filter label=com.docker.compose.project=<projet>` liste les conteneurs **en cours d'exécution** du projet, puis `docker stop -t 10 <ids>`. Pas de `docker compose stop` (décision 06c) : le plugin Compose peut manquer et il lirait les fichiers du projet ; seuls les conteneurs arrêtés par l'agent sont redémarrés. Un projet sans conteneur en cours d'exécution n'est ni arrêté ni redémarré.
- **Ordre du run.** pré-hook, dumps des bases (les conteneurs tournent encore), arrêt, sauvegarde des chemins et des sources Compose, redémarrage, rétention, post-hook. Sans arrêt, l'ordre reste : chemins, sources Compose, bases.
- **Redémarrage garanti.** `docker start <ids>` dans un `finally`, du plus ancien au plus récent (approximation de l'ordre `depends_on`, qui n'est pas respecté exactement), deux tentatives, sans dépendre de l'annulation du run : après un succès, un échec, une annulation ou l'arrêt de l'agent (qui annule le run). Un redémarrage qui échoue fait échouer le run, son message en tête, et est journalisé en erreur.
- **Agent tué pendant l'arrêt.** Les identifiants sont écrits dans `docker-stopped.json` (dossier de données) **avant** l'arrêt et effacés après le redémarrage ; au démarrage suivant, l'agent redémarre les conteneurs listés avant tout run. Le fichier est relu avec les mêmes contrôles (identifiants complets, nom de projet) : il ne peut que redémarrer des conteneurs.
- **Durée maximale.** Comptée depuis l'arrêt ; au-delà, restic est arrêté, les conteneurs redémarrent et le run échoue (« stayed stopped longer than N s »).

## Configuration des stacks (F05)

Pour chaque projet Compose découvert : sauvegarde du dossier `working_dir` (compose, fichiers de config). Les fichiers `.env` sont **inclus par défaut** (les données sont chiffrées par Restic) avec une option pour les exclure.

### Mise en oeuvre (06c)

- **Source.** `{ "type": "compose", "project": "shop", "includeEnvFiles": true }` (`includeEnvFiles` absent : vrai), un projet par source. Le serveur exige le projet dans la dernière découverte de l'agent, avec un dossier connu, canonique et dans les racines de l'agent (400 `compose_project_unknown`) ; l'agent reçoit le **nom** seulement.
- **Agent.** `docker.enabled` exigé (aucune commande Docker n'est lancée pour une source seule) ; le dossier vient du registre local de la dernière découverte, jamais du serveur, et passe par les mêmes contrôles qu'une source chemin (racines, exclusions, liens résolus). Tout refus a lieu avant les secrets.
- **Snapshot.** Un par projet : `restic backup --tag bh-job:<job> --tag bh-compose:<projet> --exclude=<données de l'agent> [--limit-upload=N] [exclusions du job] [--exclude=<dossier>/**/.env --exclude=<dossier>/**/.env.*] -- <dossier>`. Les exclusions `.env` visent ce dossier seulement (fichiers `.env` et `.env.*` à toute profondeur ; `app.env` reste). Un dossier qui contient `*`, `?`, `[` (ou `\` hors Windows) ne peut pas exclure ses `.env` : le run est refusé plutôt que de produire un motif faux.
- **Registre.** `docker-containers.json` garde aussi les projets (nom, dossier) depuis 06c ; un registre plus ancien n'en a pas : refaire une découverte.

## Restauration d'une base (F22)

1. Choix du snapshot (filtré par tag `bh-db:`).
2. Choix de la **cible** : même instance avec **nouveau nom de base** (défaut), ou autre instance du même agent et du même moteur. La restauration vers un autre agent (F25) ne concerne que les fichiers.
3. L'agent exécute `restic dump <snapshot> <fichier>` et envoie le flux vers `mariadb`, `mysql`, `pg_restore` ou l'outil équivalent.
4. L'écrasement d'une base existante exige une confirmation explicite avec saisie du nom de la base et ré-authentification 2FA. La base n'est pas vidée avant : PostgreSQL est restauré avec `pg_restore --clean --if-exists` ; pour MariaDB / MySQL, le dump recrée ses propres tables (`DROP TABLE` en tête de chacune) et les tables absentes du dump restent en place (décision du 2026-12-11).

### Mise en oeuvre (06b)

- **API.** `POST /api/v1/databases/{id}/restore` (administrateur, limitation de débit de l'authentification), `{id}` étant l'instance **source**. Corps : `jobId` (le job dont le dépôt porte le snapshot ; il doit sauvegarder cette base de cette instance, sinon 409 `database_not_backed_up`), `database`, `snapshot` (absent : `latest` ; sinon un identifiant de 8 à 64 chiffres hexadécimaux minuscules), `targetInstanceId` (absent : la source), `targetDatabase` (absent : `<base>_restore_<AAAAMMJJ>`, date UTC, base tronquée pour tenir en 64 caractères), `overwrite`, `confirmDatabase`, `code`. Réponse 202 avec la restauration (`status` `pending`), puis `GET /api/v1/databases/restores/{restoreId}` et `GET /api/v1/databases/restores?instanceId=&limit=` (lecteur).
- **Choix du snapshot.** `latest` est le dernier snapshot tagué `bh-db:<source>/<base>` ; la liste des snapshots d'une base se lit depuis 07a-1 par `GET /api/v1/jobs/{id}/snapshots?kind=database&instanceId=<source>&database=<base>` (`PROTOCOL.md`, « Snapshots ») et est proposée dans le dialogue de restauration depuis 07a-3. Un identifiant qui ne contient pas le fichier fait échouer la restauration (message de restic).
- **Cible.** Une instance du **même agent** et du même moteur que la source (404 `restore_target_not_found`, 409 `restore_engine_mismatch`). Vers un autre agent : non pris en charge en v1 pour les bases (passer par `RESTORE-MANUAL.md`). Vers la base source elle-même sans `overwrite` : 409 `overwrite_required`.
- **Écrasement.** `overwrite` exige `targetDatabase`, `confirmDatabase` identique et le code TOTP courant ; un mauvais code compte comme un échec de connexion (verrouillage du compte, `SECURITY.md` S1) et est audité (`invalid_code`, `locked_out`). L'agent vérifie aussi : une base existante sans `overwrite` fait échouer la restauration sans rien écrire.
- **Agent.** Après les contrôles locaux (mêmes règles que pour une sauvegarde, clients présents, Docker autorisé) et seulement ensuite les secrets (`GetRestoreSecrets`) : liste des bases de la cible par la requête figée, `CREATE DATABASE` figé si la base est absente, puis `restic dump [--tag bh-db:<source>/<base>] -- <snapshot> /<moteur>/<source>/<base>.<sql|dump>` dont la sortie est copiée dans l'entrée du client, sans shell ni fichier temporaire. Si restic échoue, le client est tué au lieu de recevoir une fin de flux.
- **Clients.** MariaDB / MySQL : `mariadb` ou `mysql` avec `--binary-mode --database=<cible>` (le dump ne contient ni `USE` ni `CREATE DATABASE`). MongoDB (06d) : `mongorestore --quiet --archive --stopOnError --nsInclude=<base>.* --nsFrom=<base>.* --nsTo=<cible>.*`, plus `--drop` en écrasement (chaque collection de l'archive est supprimée avant d'être restaurée, les autres collections de la cible restent) ; pas de `CREATE DATABASE` (une base MongoDB existe dès qu'elle a une collection) ; le mot de passe passe sur l'entrée, avant l'archive. PostgreSQL : `pg_restore --dbname=<cible> --single-transaction --exit-on-error`, plus `--clean --if-exists` en écrasement, plus `--no-owner --no-privileges` vers une autre instance (ses rôles peuvent manquer). En conteneur : `docker exec --interactive`, mot de passe par `--env` sans valeur.
- **Échec partiel.** PostgreSQL restaure en une transaction : rien n'est gardé en cas d'erreur. MariaDB / MySQL appliquent le dump au fil de l'eau : un échec peut laisser une base partiellement restaurée ; le message le signale, et précise quand la base a été créée par la restauration.
- **Rôles PostgreSQL (`_globals`).** Jamais restaurés automatiquement (décision 06b) : sur la même instance les rôles existent déjà et les propriétaires sont gardés ; vers une autre instance, ils sont omis. Pour recréer les rôles à la main, lire le snapshot puis l'appliquer avec un compte administrateur, après relecture (il peut contenir des empreintes de mots de passe) : `restic -r <dépôt> dump --tag bh-db:<instance>/_globals latest /postgresql/<instance>/_globals.sql > globals.sql`, puis `psql --username=postgres --file=globals.sql` (les rôles déjà présents produisent des erreurs sans conséquence).
- **Suivi.** La restauration occupe le créneau de run de l'agent (un run ou une restauration à la fois, sinon 409 `run_in_progress` et la restauration passe `failed`). Elle remonte par `JobEvent` avec le déclencheur `DATABASE_RESTORE` ; sans nouvelles pendant le délai des runs, elle passe `lost`. L'agent accepte `CancelRun` avec l'identifiant de la restauration ; l'API l'expose depuis 06e : `POST /api/v1/databases/restores/{restoreId}/cancel` (administrateur, 202 une fois l'agent acquitté, la restauration passe ensuite `cancelled` par son événement ; 409 `restore_not_running` si elle est terminée ou inconnue de l'agent ; audit `DatabaseRestoreCancelRequested`).

### Interface (06e)

- **Onglet Docker** du détail d'un agent (`/agents/:id?tab=docker`, masqué sur mobile) : dernière découverte (version de Docker, ancienneté), conteneurs de bases (moteur, version, projet Compose, port, identifiants détectés ou non) et projets Compose (dossier, conteneurs actifs). Le bouton « Lancer la découverte » (administrateurs) appelle `POST /api/v1/agents/{id}/docker/discover` ; les refus sont expliqués selon leur `code` (`docker_disabled`, `agent_offline`, `agent_timeout`, `agent_busy`, `docker_error`). « Sauvegarder cette base » crée l'instance d'un clic (`POST /api/v1/databases/from-discovery`, identifiants du conteneur, aucun mot de passe stocké) puis ouvre l'éditeur de job prérempli ; « Sauvegarder ce projet » ouvre l'éditeur avec la source Compose.
- **Éditeur de job** : trois familles de sources (chemins, bases, projets Compose) et la section « Cohérence Docker » (projet à arrêter, durée maximale de 60 s à 6 h, défaut 30 min, avec le rappel qu'un dump en flux est préférable quand il suffit). Une source `database` liste ses bases en texte (vide : toutes) ; Redis et SQLite, sauvegardés en entier, n'en ont pas. Changer d'agent à la création vide ces sources (instances et projets appartiennent à un agent).
- **Page Bases** (`/databases`, entrée « Bases » de la barre) : instances de tous les agents (accès, identifiants, dernière restauration), création et modification (le mot de passe n'est jamais réaffiché : un nouveau le remplace, une case le supprime), suppression (409 `database_instance_in_use` expliqué), historique des restaurations avec annulation.
- **Restauration** : job du dépôt, base, instance cible (même agent et même moteur), **nouvelle base par défaut** (`<base>_restore_<AAAAMMJJ>` proposé). L'écrasement est un choix explicite : nom retapé et code TOTP (six chiffres, vidé après un refus), le serveur vérifie, audite et compte un mauvais code comme une connexion échouée. Suivi par interrogation toutes les 2 s, bouton « Annuler la restauration ». Pour Redis et SQLite, le dialogue affiche la procédure manuelle ci-dessus à la place du formulaire (aussi quand le serveur répond 409 `restore_not_supported`).
- **Tableau de bord** : la pastille « Bases » de la carte Santé compte les instances des agents actifs (en ligne sur total, `health.databases`) et renvoie vers la page Bases.

## Critères de qualité

- Test d'intégration par moteur avec Testcontainers : création d'un jeu de données, sauvegarde, restauration vers une nouvelle base, comparaison.
- Aucun mot de passe dans `ps`, les logs ou les messages d'erreur (tests sur la sortie capturée).
