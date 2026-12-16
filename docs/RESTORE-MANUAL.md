# Restaurer sans BackupHub

Vos sauvegardes sont des dépôts **restic** stockés sur votre Google Drive, accédés par **rclone**. Elles se restaurent avec ces deux outils seuls, sans serveur ni agent BackupHub, tant que vous avez le **mot de passe du dépôt** et un accès au Drive. Cette page couvre les fichiers **et les bases de données**. Gardez-en une copie hors de la machine sauvegardée.

> **Ce qui a été vérifié (10d-2)** : toute la procédure a été déroulée sources détruites, avec restic 0.20.0 et rclone, sur un dépôt posé derrière un *remote* rclone **local** ; fichiers, PostgreSQL 18, MariaDB 11, MySQL 8.4, MongoDB 7 et SQLite restaurés à l'identique, et un fichier RDB rechargé par Redis 8. L'étape 2 (connexion à un **vrai Google Drive**) reste à valider à la main.

## Le kit à conserver hors du serveur

Sans ces éléments, aucune restauration n'est possible. Rangez-les **aujourd'hui** dans un gestionnaire de mots de passe ou un coffre, jamais dans un document partagé.

| Élément | Où le trouver tant que le serveur fonctionne |
|---|---|
| **Mot de passe de chaque dépôt** | Affiché **une seule fois** à la création du premier job d'un agent sur une destination. Ensuite, page Destinations, ligne du dépôt de la machine, bouton « Révéler le mot de passe » (administrateurs, code du second facteur exigé, action auditée). **Sans lui, les sauvegardes sont illisibles, sans recours.** |
| **Client OAuth Google** (ID et secret) | La console Google où vous l'avez créé. BackupHub ne le réaffiche jamais. |
| **Accès au compte Google** du Drive | Mot de passe et second facteur du compte. |
| Nom de la machine pour chaque identifiant d'agent | Page Agents. Facultatif : l'étape 3 retrouve l'information dans le dépôt. |

Le chemin d'un dépôt est `<dossier racine>/<identifiant de l'agent>`, par exemple `BackupHub/0192e0a4-...` ; il se retrouve à l'étape 3.

## 1. Installer les outils

Sur la machine de restauration (Linux, Windows ou macOS), téléchargez `restic` 0.20 ou plus (https://github.com/restic/restic/releases) et `rclone` 1.70 ou plus (https://rclone.org/downloads/), puis placez-les dans votre `PATH`. Aucun autre logiciel n'est nécessaire pour les fichiers ; une base demande en plus les outils de son moteur.

```bash
restic version
rclone version
```

## 2. Donner accès au Drive à rclone

Créez un *remote* rclone avec **le même client OAuth** que la destination et la portée `drive.file`. Avec cette portée, Google ne montre à une application que les fichiers qu'elle a créés : un autre client OAuth ne verrait **aucun** fichier du dépôt.

```bash
rclone config
```

Réponses attendues :

- `n` (nouveau remote), nom : `bhgdrive` (libre, il sert dans la suite) ;
- type de stockage : `drive` (Google Drive) ;
- `client_id` et `client_secret` : ceux de votre client OAuth ;
- `scope` : `drive.file` ;
- le reste par défaut, puis connexion dans le navigateur avec le compte Google qui porte le Drive.

Sur une machine sans navigateur, répondez non à la question sur la configuration automatique : `rclone config` affiche la commande `rclone authorize` à lancer sur un poste qui en a un, puis demande le jeton obtenu.

`rclone` garde le jeton dans son fichier de configuration (`rclone config file`) : supprimez ce remote (`rclone config delete bhgdrive`) après la restauration si la machine n'est pas la vôtre.

## 3. Trouver le bon dépôt

```bash
rclone lsf --dirs-only bhgdrive:
rclone lsf --dirs-only bhgdrive:BackupHub
```

La première commande montre le dossier racine de la destination (`BackupHub` par défaut), la seconde un dossier **par agent**, nommé par son identifiant.

Ne tapez jamais le mot de passe dans une commande : il resterait dans l'historique et dans la liste des processus.

Linux et macOS :

```bash
read -rs RESTIC_PASSWORD && export RESTIC_PASSWORD
export RESTIC_REPOSITORY='rclone:bhgdrive:BackupHub/<identifiant-de-l-agent>'
restic snapshots
```

Windows (PowerShell) :

```powershell
$saisie = Read-Host -AsSecureString "Mot de passe du dépôt"
$env:RESTIC_PASSWORD = [System.Net.NetworkCredential]::new('', $saisie).Password
$env:RESTIC_REPOSITORY = 'rclone:bhgdrive:BackupHub/<identifiant-de-l-agent>'
restic snapshots
```

La colonne `Host` donne le nom de la machine sauvegardée, `Paths` ce que contient le snapshot et `Tags` son origine :

| Étiquette | Contenu |
|---|---|
| `bh-job:<identifiant>` | Le job ; présente sur tous les snapshots |
| `bh-db:<instance>/<base>` | Une base de données |
| `bh-db:<instance>/_globals` | Les rôles d'un serveur PostgreSQL |
| `bh-db:<instance>/_all` | Une instance Redis entière |
| `bh-compose:<projet>` | Le dossier d'un projet Docker Compose |

Un snapshot sans étiquette `bh-db:` contient des fichiers.

## 4. Restaurer des fichiers

Toujours dans un dossier **vide**, jamais par-dessus des données à garder :

```bash
restic restore latest --path /srv/documents --target /reprise
```

`latest` seul désigne le dernier snapshot du dépôt, qui peut être celui d'une base : filtrez toujours avec `--path` (valeur de la colonne `Paths`) ou `--tag`, ou donnez l'identifiant d'un snapshot.

Un seul fichier ou dossier :

```bash
restic ls <identifiant-du-snapshot> /srv/documents
restic restore <identifiant-du-snapshot> --target /reprise --include /srv/documents/contrat.pdf
```

L'arborescence d'origine est recréée sous la cible (`/reprise/srv/documents/...`). Un chemin Windows `D:\Données` apparaît sous la forme `/D/Données` dans le snapshot. Lancée en root, la restauration rend aussi propriétaires et droits.

Pour parcourir le dépôt comme un dossier (Linux avec FUSE) : `restic mount /mnt/restic`.

## 5. Restaurer une base de données

Chaque base est un fichier dans son propre snapshot. Deux temps : extraire le fichier, puis le donner à l'outil du moteur.

### Extraire le fichier

```bash
restic snapshots --tag bh-db:<instance>/<base>
restic ls latest --tag bh-db:<instance>/<base>
restic dump --tag bh-db:<instance>/<base> --target /reprise/<fichier> latest <chemin-affiché-par-ls>
```

| Moteur | Chemin dans le snapshot |
|---|---|
| PostgreSQL | `/postgresql/<instance>/<base>.dump`, rôles dans `/postgresql/<instance>/_globals.sql` |
| MariaDB | `/mariadb/<instance>/<base>.sql` |
| MySQL | `/mysql/<instance>/<base>.sql` |
| MongoDB | `/mongodb/<instance>/<base>.archive` |
| Redis | `/redis/<instance>/_all.rdb` |
| SQLite | `/sqlite/<instance>/main.sqlite` |

Utilisez `--target` et non une redirection `>` : PowerShell 5.1 réencode la sortie et **corrompt** le fichier.

Restaurez sur un serveur de la **même version majeure ou plus récente**, et dans une base **nouvelle**. Avec Docker, copiez le fichier dans le conteneur (`docker cp`) et préfixez les commandes par `docker exec`. Les outils demandent le mot de passe ; ne le passez pas en argument.

### PostgreSQL

Les rôles d'abord, sur un serveur neuf seulement. Le superutilisateur y existe déjà : ses lignes sont retirées (remplacez `postgres` si le vôtre a un autre nom).

```bash
grep -vE '^(CREATE|ALTER) ROLE postgres\b' _globals.sql > roles.sql
psql -U postgres -v ON_ERROR_STOP=1 -f roles.sql
createdb -U postgres <base>
pg_restore -U postgres --dbname=<base> --single-transaction --exit-on-error <base>.dump
```

`roles.sql` contient les empreintes des mots de passe des rôles (sauf si l'utilisateur de sauvegarde n'avait pas le droit de les lire : il faut alors les redéfinir). Supprimez ces fichiers après usage.

### MariaDB et MySQL

```bash
mariadb -u root -p -e 'CREATE DATABASE <base>'
mariadb -u root -p --binary-mode <base> < <base>.sql
```

Pour MySQL, la même chose avec `mysql`. Sous Windows, lancez la seconde commande depuis `cmd.exe`, PowerShell n'ayant pas la redirection `<`. Les comptes utilisateurs du serveur **ne sont pas** dans le dump : recréez-les, avec leurs droits.

### MongoDB

```bash
mongorestore --archive=<base>.archive --stopOnError
```

Sur un serveur avec authentification, ajoutez `--username <utilisateur> --authenticationDatabase admin` : l'outil demande le mot de passe.

### Redis

Redis ne recharge pas un fichier à chaud. Arrêtez-le, remplacez `dump.rdb` dans son dossier de données (`dir` de sa configuration) par `_all.rdb`, rendez le fichier à l'utilisateur de Redis, puis redémarrez. Si l'AOF est activée, désactivez-la pour ce premier démarrage (sinon Redis ignore le RDB), puis réactivez-la avec `CONFIG SET appendonly yes`.

### SQLite

```bash
sqlite3 main.sqlite 'PRAGMA integrity_check;'
```

La réponse doit être `ok`. Arrêtez l'application, mettez son fichier d'origine de côté avec ses fichiers `-wal` et `-shm` éventuels, puis copiez le nouveau à sa place.

## 6. Vérifier

```bash
restic check
```

Pour relire aussi les données (télécharge tout le dépôt) : `restic check --read-data`. Pour une base, comptez les lignes des tables importantes avant de remettre l'application en service.

Terminez par `unset RESTIC_PASSWORD` (PowerShell : `Remove-Item Env:RESTIC_PASSWORD`).

## En cas de problème

| Symptôme | Cause et remède |
|---|---|
| `wrong password or no key found` | Mot de passe du dépôt erroné, ou mot de passe d'un autre agent. Il n'existe aucun moyen de le contourner. |
| `repository does not exist`, `unable to open config file` ou liste vide | Chemin du dépôt faux (il se termine par l'identifiant de l'agent), ou client OAuth différent de celui de la destination (portée `drive.file`). Reprenez l'étape 3. |
| `unable to create lock`, dépôt verrouillé | Une sauvegarde a été interrompue. Une fois sûr qu'aucune ne tourne : `restic unlock`. |
| `role "..." does not exist` (PostgreSQL) | Les rôles n'ont pas été restaurés : voir `_globals`, ou ajoutez `--no-owner --no-privileges` à `pg_restore`. |
| Erreurs 403 ou quota Google | Limite de l'API Drive pour votre client OAuth : réessayez plus tard ou réduisez le parallélisme (`-o rclone.connections=2`). |

## Voir aussi

- `OPERATIONS.md` : remettre le serveur en service après sa perte.
- Depuis l'interface, quand le serveur fonctionne, l'agent restaure dans un sous-dossier neuf de son `restoreDirectory` et n'écrase jamais rien.
