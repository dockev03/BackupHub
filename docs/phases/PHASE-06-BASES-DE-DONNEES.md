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
- Onglet « Docker » du détail agent, sélecteurs de sources typées dans l'éditeur de job, écran de restauration de base.

## Critères d'acceptation

- [ ] Pour chaque moteur : Testcontainers, jeu de données, sauvegarde, restauration vers une nouvelle base, contenu identique.
- [ ] Mode « identifiants du conteneur » : aucun mot de passe stocké côté serveur ni présent dans les logs (test).
- [ ] Un nom de base ou de conteneur malveillant (`; rm -rf /`, `$(...)`, guillemets) est rejeté et ne peut provoquer aucune injection (tests).
- [x] Intégration Docker désactivée : toute commande Docker reçue est refusée avec `ERROR_DISABLED` (06a-2 : `CommandDispatcherTests`, `DockerDiscovererTests.Disabled_IsRefused_WithoutRunningDocker`, aucun processus lancé ; `DiscoverDocker` est la seule commande Docker à ce stade, 06a-3 et 06c ajouteront leurs tests).
- [ ] Arrêt de projet : les conteneurs redémarrent après succès, échec et annulation (tests).
- [ ] Un dump qui échoue (mot de passe faux) marque le run en échec avec un message exploitable.
- [ ] Aucun fichier de dump temporaire écrit sur disque (sauf SQLite, documenté).

## Découpage en sous-étapes

| Sous-étape | Contenu |
|---|---|
| 06a-1 | Sources typées : domaine `JobSource`, colonne jsonb et migration des jobs existants, `JobDefinition.sources` typé (champ 16), API `sources: [{type, path}]`, contrôle restic ≥ 0.17 |
| 06a-2 | Module Docker de l'agent (CLI `docker` sans shell, sous-commandes figées), `DiscoverDocker`, `ERROR_DISABLED`, registre local des conteneurs découverts, stockage et API de la découverte (F02) |
| 06a-3 | `DatabaseInstance` (CRUD, identifiants du conteneur ou stockés chiffrés), sources `Database`, dumps MariaDB / MySQL / PostgreSQL en flux, un snapshot par base (F01) |
| 06b | `RestoreDatabase` : `restic dump` vers l'outil du moteur, nouvelle base par défaut, écrasement avec nom saisi + TOTP + audit (F22) |
| 06c | Arrêt du projet Compose pendant la sauvegarde avec redémarrage garanti (F04), source `ComposeProject` avec `.env` (F05) |
| 06d | MongoDB, Redis, SQLite (F03) |
| 06e | Front (onglet Docker, sources typées, instances, restauration, pastille Bases), E2E, tag `v0.6.0` |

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
