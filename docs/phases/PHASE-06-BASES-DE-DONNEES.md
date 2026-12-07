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
- Ordre : MariaDB, MySQL, PostgreSQL (rôles via `pg_dumpall --globals-only` + une base par `pg_dump -Fc`), puis MongoDB, Redis, SQLite, SQL Server.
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
- [ ] Intégration Docker désactivée : toute commande Docker reçue est refusée avec `ERROR_DISABLED`.
- [ ] Arrêt de projet : les conteneurs redémarrent après succès, échec et annulation (tests).
- [ ] Un dump qui échoue (mot de passe faux) marque le run en échec avec un message exploitable.
- [ ] Aucun fichier de dump temporaire écrit sur disque (sauf SQLite/SQL Server documentés).
