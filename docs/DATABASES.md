# Sauvegarde des bases de données

Couvre F01, F02, F03, F04, F05 et F22.

## Principe

Une base n'est jamais copiée au niveau fichiers pendant qu'elle tourne. L'agent lance l'outil de dump officiel du moteur et **envoie sa sortie en flux directement dans Restic** :

```
restic backup --stdin-from-command --stdin-filename <moteur>/<instance>/<base>.sql -- <commande de dump>
```

- Aucun fichier temporaire sur disque.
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

Les sources `Database` produisent un snapshot par base, tagué `bh-job:<jobId>`, `bh-db:<instance>/<base>`, ce qui simplifie la restauration ciblée.

## Instances de bases

Une `DatabaseInstance` appartient à un agent et décrit **comment joindre** le moteur :

| Mode | Description | Outils nécessaires |
|---|---|---|
| `DockerContainer` | Le dump s'exécute **dans** le conteneur via `docker exec` | Aucun sur l'hôte, ceux de l'image |
| `Local` | Moteur installé sur l'hôte, socket ou localhost | Client du moteur sur l'hôte |
| `Remote` | Moteur joignable par le réseau depuis l'agent | Client du moteur sur l'hôte |

### Identifiants

Deux options, au choix par instance :

1. **Depuis le conteneur** (mode Docker, recommandé) : l'agent lit lui-même les variables d'environnement du conteneur (`MARIADB_ROOT_PASSWORD`, `MYSQL_ROOT_PASSWORD`, `POSTGRES_USER`, `POSTGRES_PASSWORD`...). **Le secret ne quitte jamais la machine** et n'est jamais stocké côté serveur.
2. **Stockés côté serveur** : utilisateur/mot de passe chiffrés comme les autres secrets, transmis via `GetJobSecrets`, passés au processus de dump par variable d'environnement (`MYSQL_PWD`, `PGPASSWORD`) ou fichier temporaire `0600` supprimé après usage, **jamais en argument**.

Recommandation affichée dans l'UI : utiliser un compte dédié en lecture seule pour les dumps.

## Commandes par moteur (construites par l'agent)

Le serveur n'envoie que des **paramètres validés** (moteur, mode, hôte, port, utilisateur, noms de bases conformes à une expression régulière stricte). L'agent assemble la commande à partir de modèles internes, non modifiables à distance.

| Moteur | Dump | Options clés |
|---|---|---|
| MariaDB | `mariadb-dump` | `--single-transaction --routines --triggers --events` |
| MySQL | `mysqldump` | `--single-transaction --routines --triggers --events` |
| PostgreSQL | `pg_dump` (une base) / `pg_dumpall --globals-only` (rôles) | format custom `-Fc` pour restauration sélective |
| MongoDB (F03) | `mongodump --archive` | `--gzip` désactivé (déduplication Restic) |
| Redis (F03) | `redis-cli --rdb -` | |
| SQLite (F03) | `sqlite3 <db> ".backup <tmp>"` puis lecture | copie cohérente via l'API de backup SQLite |
| SQL Server | `sqlcmd` + `BACKUP DATABASE ... TO URL`/fichier puis flux | **reporté après la v1** (décision du 2026-12-11, `FEATURES.md`) : fichier temporaire obligatoire |

L'ordre d'implémentation : MariaDB, MySQL, PostgreSQL d'abord ; F03 (MongoDB, Redis, SQLite) en fin de phase 06.

## Découverte automatique (F02)

Si `docker.enabled = true` dans `agent.json`, l'agent, à la demande d'un administrateur (`DiscoverDocker`, pas de découverte automatique) :

1. liste les conteneurs en cours d'exécution (`docker ps`), puis les décrit (`docker inspect` avec un modèle figé) : CLI `docker` lancée sans shell et avec un environnement vide, sous-commandes figées (`PROTOCOL.md`, « Découverte Docker ») ;
2. identifie les moteurs par l'image (dernier segment du dépôt : `mariadb` ; `mysql`, `mysql-server` ; `postgres`, `postgresql`, `postgis` ; `mongo`, `mongodb` ; `redis`), la version par le tag, et le port interne (celui du moteur s'il est exposé ou si rien ne l'est, sinon le plus petit port TCP exposé) ;
3. remonte au serveur : identifiant et nom du conteneur, image, projet Compose (label `com.docker.compose.project`), moteur, version, port, présence de variables d'identifiants exploitables (oui/non, jamais leur valeur), et la liste des projets Compose avec leur dossier (`com.docker.compose.project.working_dir`).

Seuls les **noms** des variables d'environnement sortent du processus `docker` (fonction `split` du modèle d'`inspect`) ; l'agent coupe en plus tout ce qui suit un `=`. « Identifiants exploitables » veut dire qu'un jeu complet est présent (une variante `_FILE` vaut la variable) :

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

## Configuration des stacks (F05)

Pour chaque projet Compose découvert : sauvegarde du dossier `working_dir` (compose, fichiers de config). Les fichiers `.env` sont **inclus par défaut** (les données sont chiffrées par Restic) avec une option pour les exclure.

## Restauration d'une base (F22)

1. Choix du snapshot (filtré par tag `bh-db:`).
2. Choix de la **cible** : même instance avec **nouveau nom de base** (défaut), autre instance du même agent, ou instance d'un autre agent (F25).
3. L'agent exécute `restic dump <snapshot> <fichier>` et envoie le flux vers `mariadb`, `mysql`, `pg_restore` ou l'outil équivalent.
4. L'écrasement d'une base existante exige une confirmation explicite avec saisie du nom de la base et ré-authentification 2FA. La base n'est pas vidée avant : PostgreSQL est restauré avec `pg_restore --clean --if-exists` ; pour MariaDB / MySQL, le dump recrée ses propres tables (`DROP TABLE` en tête de chacune) et les tables absentes du dump restent en place (décision du 2026-12-11).

## Critères de qualité

- Test d'intégration par moteur avec Testcontainers : création d'un jeu de données, sauvegarde, restauration vers une nouvelle base, comparaison.
- Aucun mot de passe dans `ps`, les logs ou les messages d'erreur (tests sur la sortie capturée).
