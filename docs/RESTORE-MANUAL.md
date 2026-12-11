# Restaurer sans BackupHub

Vos sauvegardes sont des dépôts **restic** stockés sur votre Google Drive, accédés par **rclone**. Elles se restaurent avec ces deux outils seuls, sans serveur ni agent BackupHub, tant que vous avez le **mot de passe du dépôt** et un accès au Drive. Cette page décrit la procédure, à garder hors de la machine sauvegardée.

> Cette procédure suit exactement ce que fait l'agent (dépôt `rclone:<remote>:<chemin>`, étiquette `bh-job:<identifiant du job>`). Elle reste à **valider à la main** sur un vrai Google Drive (critère de la phase 04) : la CI n'utilise que de faux `restic` et `rclone`.

## Ce qu'il faut réunir

| Élément | Où le trouver |
|---|---|
| **Mot de passe du dépôt** | Affiché **une seule fois** à la création du premier job d'un agent sur une destination. Sinon, page Destinations, dépôt de l'agent, « Révéler le mot de passe du dépôt » (code de votre second facteur exigé, action auditée). **Sans lui, les sauvegardes sont illisibles.** |
| **Chemin du dépôt** | Page Destinations (dépôts associés) ou à la création du job : `<dossier racine>/<identifiant de l'agent>`, par exemple `BackupHub/0192e0a4-...`. |
| **Client OAuth Google** (ID et secret) | Celui que vous avez créé dans la console Google pour la destination. Les secrets ne sont jamais réaffichés par BackupHub : conservez-les dans votre gestionnaire de mots de passe. |
| **Un jeton d'accès au Drive** | Il se refait avec rclone (voir étape 2). Le jeton enregistré dans BackupHub n'est jamais exporté. |
| **`restic` et `rclone`** | Binaires officiels, versions récentes (restic 0.20 ou plus, rclone 1.70 ou plus). Aucun autre logiciel n'est nécessaire. |

## 1. Installer les outils

Sur la machine de restauration (n'importe quel Linux, Windows, macOS) : téléchargez `restic` (https://github.com/restic/restic/releases) et `rclone` (https://rclone.org/downloads/), puis placez-les dans votre `PATH`.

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

- `n` (nouveau remote), nom : `bhgdrive` (le nom est libre, il sert dans la suite) ;
- type de stockage : `drive` (Google Drive) ;
- `client_id` et `client_secret` : ceux de votre client OAuth ;
- `scope` : `drive.file` ;
- laissez le reste par défaut, acceptez l'ouverture du navigateur pour vous connecter au compte Google qui porte le Drive.

Sur une machine sans navigateur, exécutez `rclone authorize "drive" "<ID client>" "<secret client>"` sur un poste qui en a un, puis collez le jeton affiché quand `rclone config` le demande.

Vérifiez que le dossier racine est visible :

```bash
rclone lsd bhgdrive:
```

Vous devez voir le dossier racine de la destination (par défaut `BackupHub`).

## 3. Lister les sauvegardes

Ne tapez jamais le mot de passe dans une commande (il resterait dans l'historique et dans la liste des processus). Mettez-le dans un fichier lisible par vous seul, ou laissez restic le demander.

Linux et macOS :

```bash
read -rs RESTIC_PASSWORD && export RESTIC_PASSWORD
export RESTIC_REPOSITORY='rclone:bhgdrive:BackupHub/<identifiant de l agent>'
restic snapshots
```

Windows (PowerShell) :

```powershell
$env:RESTIC_PASSWORD = Read-Host -MaskInput "Mot de passe du dépôt"
$env:RESTIC_REPOSITORY = 'rclone:bhgdrive:BackupHub/<identifiant de l agent>'
restic snapshots
```

Chaque snapshot porte l'étiquette `bh-job:<identifiant du job>` : l'identifiant du job est visible dans l'adresse de la page Jobs de BackupHub et dans le détail d'une exécution (identifiant du snapshot). Pour ne voir qu'un job :

```bash
restic snapshots --tag bh-job:<identifiant du job>
```

## 4. Restaurer

Restaurer le dernier snapshot d'un job dans un dossier vide (jamais par-dessus des données à garder) :

```bash
restic restore latest --tag bh-job:<identifiant du job> --target /chemin/de/restauration
```

Un snapshot précis, ou seulement une partie de son contenu :

```bash
restic restore <identifiant du snapshot> --target /chemin/de/restauration
restic restore <identifiant du snapshot> --target /chemin/de/restauration --include /srv/documents/contrat.pdf
```

Parcourir un snapshot avant de restaurer, ou monter le dépôt (Linux, FUSE) :

```bash
restic ls <identifiant du snapshot> /srv/documents
restic mount /mnt/restic
```

Depuis l'interface (07a-2), l'agent restaure toujours dans un sous-dossier neuf de son `restoreDirectory` (`agent.json`), nommé `<aaaaMMjj-HHmmss UTC>-<8 caractères de l'identifiant de la restauration>`, avec l'arborescence d'origine en dessous ; il n'écrase jamais rien. La commande manuelle équivalente est la deuxième ci-dessus.

Les chemins sont ceux des sources du job (chemins absolus de la machine d'origine). Sous Windows, un chemin `D:\Données` apparaît sous la forme `/D/Données` dans le snapshot.

## 5. Vérifier

```bash
restic check
```

Pour relire aussi les données (plus long, télécharge tout le dépôt) : `restic check --read-data`.

## En cas de problème

| Symptôme | Cause et remède |
|---|---|
| `wrong password or no key found` | Mot de passe du dépôt erroné. Révélez-le de nouveau dans BackupHub. Il n'existe aucun moyen de le contourner. |
| `repository does not exist` ou liste vide | Chemin du dépôt faux, ou client OAuth différent de celui de la destination (portée `drive.file`). Vérifiez `rclone lsd bhgdrive:` puis `rclone lsd bhgdrive:BackupHub`. |
| `unable to create lock` / dépôt verrouillé | Un run a été interrompu. Une fois sûr qu'aucune sauvegarde ne tourne : `restic unlock`. |
| `Fatal: unable to open config file` | Le dépôt est vide ou le chemin n'est pas celui du dépôt (il se termine par l'identifiant de l'agent). |
| Erreurs 403 ou quota Google | Limite de l'API Drive pour votre client OAuth : réessayez plus tard ou réduisez le parallélisme (`-o rclone.connections=2`). |

## Ce que cette procédure ne fait pas

- Elle ne restaure pas les **bases de données** au format logique (phase 06) : ces dumps sont restaurés par la fonction de restauration de BackupHub ou à la main avec l'outil de la base.
- Elle ne contient aucun secret : n'écrivez jamais le mot de passe du dépôt, le secret client ni un jeton dans un document partagé.
