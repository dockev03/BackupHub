# Exploitation

Vie courante d'une instance : mises à jour, sauvegarde du serveur, rotations et pannes. L'installation est dans `DEPLOYMENT.md`, la restauration des données sans BackupHub dans `RESTORE-MANUAL.md`.

Les commandes du serveur se lancent dans le dossier de `docker-compose.yml` (par exemple `/opt/backuphub`). Les noms `backuphub`, `backuphub-agent` et leurs dossiers sont ceux de la marque par défaut : adaptez-les à la vôtre.

> **Ce qui a été vérifié (10d-2)**, sur une instance Docker jetable avec un agent Linux x64 : sauvegarde puis perte complète du serveur et reconstruction, rotation du certificat du trousseau, régénération de la CA et ré-enrôlement. Ce qui ne l'a pas été est signalé dans la section concernée.

## Quoi faire selon la situation

| Situation | Section |
|---|---|
| Nouvelle version du serveur ou des agents | [Mettre à jour](#mettre-à-jour) |
| Rien n'est encore sauvegardé du serveur | [Sauvegarder le serveur](#sauvegarder-le-serveur) |
| Le serveur est perdu | [Perte du serveur](#perte-du-serveur) |
| Une machine sauvegardée est perdue ou volée | [Perte d'un agent](#perte-dun-agent) |
| Le certificat du trousseau ou son mot de passe a pu fuir | [Certificat du trousseau](#certificat-du-trousseau) |
| La CA des agents a pu fuir | [CA des agents](#ca-des-agents) |
| La clé de mise à jour doit changer, a fui ou est perdue | [Clé de signature des mises à jour](#clé-de-signature-des-mises-à-jour) |

## Contrôles réguliers

- **Chaque semaine** : le tableau de bord ne montre ni échec, ni retard, ni agent hors ligne inattendu. Configurez plutôt les alertes (`NOTIFICATIONS.md`).
- **Chaque mois** : une restauration d'essai depuis l'interface, et une sauvegarde récente du serveur présente hors du serveur.
- **Chaque année**, et après tout changement de destination : `RESTORE-MANUAL.md` déroulé en entier sur une autre machine, avec le seul kit conservé hors du serveur.

## Mettre à jour

### Serveur

Lisez les notes de version, en particulier « Ruptures », puis :

1. [Sauvegardez le serveur](#sauvegarder-le-serveur). C'est le seul chemin de retour : les migrations de la base sont appliquées au démarrage et **ne se défont pas**.
2. Si les notes le demandent, remplacez `docker-compose.yml` par celui de la release. Vos réglages restent dans `.env` et `docker-compose.override.yml`.
3. Fixez la version dans `.env` (`BACKUPHUB_VERSION=<version>`), puis :

```bash
docker compose pull
docker compose up -d --wait
docker compose logs --since 5m server
```

Les agents se reconnectent seuls. Une sauvegarde en cours continue pendant la coupure, les données ne passant jamais par le serveur.

**Revenir en arrière** : remettez l'ancienne version dans `.env` **et** restaurez la sauvegarde de l'étape 1 ([Perte du serveur](#perte-du-serveur), après `docker compose down -v`). Remettre seulement l'ancienne image sur une base déjà migrée n'est pas pris en charge.

**PostgreSQL** : les versions correctives suivent l'image du fichier compose. Une version **majeure** ne relit pas les fichiers de la précédente : sauvegardez, supprimez le volume de la base, puis restaurez le dump.

### Agents

Mettez le serveur à jour d'abord.

- **À distance** : Paramètres > Mises à jour des agents. Déposez le paquet et son `.minisig`, essayez sur une machine, puis déployez par groupe. L'agent vérifie la signature et revient seul à la version précédente s'il ne se reconnecte pas (`DEPLOYMENT.md`, « Mise à jour à distance d'un agent »). Un agent construit **sans clé de mise à jour** refuse tout paquet.
- **À la main, Linux** : extrayez la nouvelle archive et relancez `sudo ./install.sh`. Configuration et identité sont conservées.
- **À la main, Windows** : lancez le MSI de la nouvelle version.

## Sauvegarder le serveur

Le serveur ne contient aucune donnée sauvegardée, mais il porte la configuration, l'historique, la CA des agents et les secrets. Il faut trois éléments, **cohérents entre eux** :

| Élément | Contenu | Où le ranger |
|---|---|---|
| Dump PostgreSQL | Configuration, comptes, historique, secrets chiffrés | Hors du serveur |
| Archive du volume `server-data` | Trousseau, CA, certificats, paquets de mise à jour | Hors du serveur |
| `secrets/`, `.env`, `docker-compose*.yml`, `branding/` | Certificat du trousseau et son mot de passe, réglages | Hors du serveur, **séparément** des deux autres |

Réunis, ces éléments donnent accès à **toutes** les sauvegardes et au Drive. Séparés, aucun ne suffit.

```bash
umask 077 && mkdir -p kit
docker compose stop server
docker compose exec -T db pg_dump -U backuphub --format=custom backuphub > kit/db.dump
docker run --rm -v backuphub_server-data:/data:ro -v "$PWD/kit":/backup alpine tar czf /backup/server-data.tgz -C /data .
docker compose start server
```

Les noms `backuphub` (utilisateur, base, préfixe du volume) sont ceux du `docker-compose.yml` livré ; `docker volume ls` donne le nom exact du volume. Contrôlez que les deux fichiers ne sont pas vides, puis copiez-les ailleurs. N'utilisez pas BackupHub comme **seul** moyen de les sauvegarder : il faudrait le serveur pour retrouver le serveur.

En complément, l'export chiffré avec secrets (Administration > Configuration) contient destinations, jobs et dépôts **avec leurs mots de passe**, protégés par une phrase de passe. Il ne contient ni la CA, ni les comptes, ni les agents, ni l'historique.

## Perte du serveur

**Les sauvegardes sur Google Drive sont intactes** et les agents gardent leur planification en cache. Pour récupérer des données sans attendre : `RESTORE-MANUAL.md`.

### Avec une sauvegarde du serveur

Sur une machine neuve avec Docker, joignable à la **même adresse** que l'ancienne (les agents gardent cette adresse dans `agent.json`) :

1. Recréez le dossier avec `docker-compose.yml`, l'éventuel `docker-compose.override.yml`, `.env`, `secrets/` et `branding/`, plus `kit/` avec les deux archives. Gardez la **même `BACKUPHUB_VERSION`** ; la mise à jour viendra après.
2. Rendez le certificat au serveur :

```bash
sudo chown 1654:1654 secrets/dataprotection.pfx secrets/dataprotection.password
sudo chmod 400 secrets/dataprotection.pfx secrets/dataprotection.password
```

3. Restaurez la base, puis le volume, **avant** le premier démarrage du serveur :

```bash
docker compose up -d --wait db
docker compose exec -T db pg_restore -U backuphub --dbname=backuphub --single-transaction --exit-on-error < kit/db.dump
docker compose create server
docker run --rm -v backuphub_server-data:/data -v "$PWD/kit":/backup:ro alpine tar xzf /backup/server-data.tgz -C /data
docker compose up -d --wait
```

4. Contrôlez :

- [ ] `docker compose logs server | grep -i fingerprint` : l'empreinte de la CA est **inchangée**.
- [ ] Connexion avec l'ancien mot de passe et l'ancien second facteur.
- [ ] Les agents repassent « en ligne » en quelques minutes, sans ré-enrôlement.
- [ ] Une destination se teste avec succès : le trousseau est donc lisible.

Si le serveur refuse de démarrer, le certificat de `secrets/` n'est pas celui de la sauvegarde. **Ne supprimez pas `ca/`** pour passer outre : retrouvez le bon certificat.

Si l'adresse change, mettez à jour `BACKUPHUB_AGENTS_NAMES` et `BACKUPHUB_TLS_NAMES` dans `.env`, puis l'adresse du serveur dans l'`agent.json` de chaque machine. Un nom DNS plutôt qu'une IP évite ce travail.

### Sans sauvegarde, mais avec un export de configuration

1. Installez une instance neuve (`DEPLOYMENT.md`).
2. [Ré-enrôlez](#ré-enrôler-un-agent) chaque agent : il reçoit un **nouvel identifiant**.
3. Administration > Configuration > Importer : donnez le fichier et sa phrase de passe, puis associez chaque agent du fichier à son nouvel agent dans l'aperçu.

Chaque dépôt garde son chemin et son mot de passe : l'agent continue l'ancien dépôt. Comptes et historique sont perdus. Ce parcours est couvert par les tests automatisés de l'import, pas par un exercice avec un vrai Drive.

### Sans sauvegarde ni export

Installez une instance neuve, ré-enrôlez les agents et recréez destinations et jobs. De **nouveaux** dépôts sont créés ; les anciens restent lisibles avec `RESTORE-MANUAL.md` si vous avez leur mot de passe. Ne les supprimez du Drive qu'une fois leur historique devenu inutile.

## Perte d'un agent

### Machine volée ou compromise

1. **Révoquez l'agent tout de suite** (page Agents). Il ne peut plus se connecter ni recevoir de secret.
2. Considérez comme exposés le mot de passe de son dépôt et l'accès au Drive, que l'agent reçoit à chaque exécution. Un administrateur de la machine a pu les lire. Révoquez l'accès de l'application dans le compte Google, puis reconnectez la destination.
3. Le mot de passe d'un dépôt ne se change pas depuis BackupHub. Repartez sur un nouveau dépôt, et gardez l'ancien tant que vous en avez besoin.

### Machine à remplacer

1. **Avant de révoquer l'ancien agent**, exportez la configuration avec secrets (Administration > Configuration).
2. Installez l'agent sur la nouvelle machine, avec un nouveau jeton : c'est un nouvel agent.
3. Récupérez les données avec `RESTORE-MANUAL.md` (le dépôt porte l'identifiant de l'**ancien** agent).
4. Pour continuer l'ancien dépôt, importez le fichier en mode **fusion** en associant l'ancien agent au nouveau, avant de créer tout job sur la même destination (un agent n'a qu'un dépôt par destination). Relisez l'aperçu : les jobs sont créés pour le nouvel agent. Sinon, créez simplement de nouveaux jobs.
5. Désactivez ou supprimez les jobs de l'ancien agent, puis révoquez-le. **Deux machines ne doivent jamais sauvegarder dans le même dépôt.**

L'étape 4 sur une même instance n'a pas fait l'objet d'un exercice : contrôlez la première sauvegarde et ses snapshots.

### Ré-enrôler un agent

Nécessaire après une régénération de la CA, une réinstallation du serveur ou une révocation. L'agent refuse `enroll` (« already enrolled ») tant que son ancienne identité est en place. Créez un jeton (Agents > Ajouter un agent), qui vient avec l'empreinte de la CA, puis :

Linux :

```bash
sudo systemctl stop backuphub-agent
sudoedit /etc/backuphub-agent/agent.json    # caFingerprint : nouvelle empreinte ; adresse du serveur si elle a changé
sudo mv /var/lib/backuphub-agent/identity /var/lib/backuphub-agent/identity.ancienne
read -rs JETON && printf '%s\n' "$JETON" | sudo /opt/backuphub-agent/backuphub-agent enroll --config /etc/backuphub-agent/agent.json --token-stdin ; unset JETON
sudo systemctl start backuphub-agent
```

Windows (PowerShell administrateur ; même principe, non vérifié en exercice) :

```powershell
Stop-Service backuphub-agent
notepad C:\ProgramData\BackupHub\agent.json
Rename-Item C:\ProgramData\BackupHub\data\identity identity.ancienne
$saisie = Read-Host -AsSecureString "Jeton d'enrôlement"
$env:AGENT_ENROLL_TOKEN = [System.Net.NetworkCredential]::new('', $saisie).Password
& 'C:\Program Files\BackupHub Agent\backuphub-agent.exe' enroll --config C:\ProgramData\BackupHub\agent.json
Remove-Item Env:AGENT_ENROLL_TOKEN
Start-Service backuphub-agent
```

Racines, hooks et réglages Docker sont conservés. Supprimez ensuite le dossier `identity.ancienne`.

**L'agent revient sous un nouvel identifiant** : ses jobs, ses instances de bases et son dépôt restent attachés à l'ancien. Rattachez-les par un export puis un import, comme pour une [machine à remplacer](#machine-à-remplacer).

## Rotations

| Élément | Durée | Renouvellement |
|---|---|---|
| Certificat d'un agent | 90 jours | Automatique |
| Certificat du canal agents | 730 jours | Automatique |
| CA des agents | 10 ans | Manuel, ré-enrôlement de tous les agents |
| Certificat du trousseau | 10 ans avec les commandes de `DEPLOYMENT.md` | Manuel, les agents se reconnectent seuls |
| Clé de signature des mises à jour | Sans limite | Manuel, en deux versions |

### Certificat du trousseau

À faire s'il a pu fuir, ou selon votre politique. Sauvegardez d'abord le serveur.

1. Mettez l'ancien de côté et créez le nouveau :

```bash
sudo mkdir -p secrets/ancien
sudo mv secrets/dataprotection.pfx secrets/dataprotection.password secrets/ancien/
```

   Reprenez ensuite les commandes de création de `DEPLOYMENT.md`, « Certificat du trousseau ».

2. Déclarez l'ancien dans `docker-compose.override.yml`, à côté de `docker-compose.yml` :

```yaml
services:
  server:
    environment:
      BackupHub__DataProtection__PreviousCertificatePath: /run/secrets/previous-certificate
      BackupHub__DataProtection__PreviousCertificatePasswordFile: /run/secrets/previous-certificate-password
    secrets:
      - dataprotection-certificate
      - dataprotection-certificate-password
      - previous-certificate
      - previous-certificate-password
secrets:
  previous-certificate:
    file: ./secrets/ancien/dataprotection.pfx
  previous-certificate-password:
    file: ./secrets/ancien/dataprotection.password
```

3. Redémarrez et lisez le compte rendu :

```bash
docker compose up -d --force-recreate --wait server
docker compose logs server | grep -i "re-encrypted"
```

   Une ligne par clé du trousseau est attendue, plus `ca.key` et `server.key`.

4. Retirez ces lignes de `docker-compose.override.yml` et redémarrez de la même façon. Si le serveur démarre et qu'une destination se teste, la rotation est finie.
5. Sauvegardez le serveur et le nouveau certificat. **Gardez l'ancien certificat tant que vous gardez d'anciennes sauvegardes du serveur** : elles ne se lisent qu'avec lui.

Si l'ancien certificat **et** une copie du volume et de la base ont pu fuir ensemble, la rotation ne suffit pas : les secrets eux-mêmes sont exposés. Changez le client OAuth, les mots de passe SMTP et des bases, les URL des canaux, régénérez la CA et repartez sur de nouveaux dépôts.

### CA des agents

**À risque : tous les agents sont déconnectés** jusqu'à leur ré-enrôlement, un par un. À ne faire qu'en cas de fuite, de perte, ou à l'approche des 10 ans. Il n'existe pas de rotation progressive.

D'ici là, un agent ne sauvegarde que s'il a les secrets du job dans son cache hors ligne (`PROTOCOL.md`, « Exécution hors ligne ») : prévoyez une interruption des sauvegardes.

1. Sauvegardez le serveur **et** exportez la configuration avec secrets.
2. Écartez l'ancienne CA et redémarrez, une nouvelle est créée :

```bash
docker compose stop server
docker run --rm -v backuphub_server-data:/data alpine sh -c 'mv /data/ca /data/ca.ancienne && mv /data/agents-tls /data/agents-tls.ancien'
docker compose up -d --wait server
docker compose logs server | grep -i "CA fingerprint"
```

3. [Ré-enrôlez](#ré-enrôler-un-agent) chaque agent avec la nouvelle empreinte. Les agents affichent jusque-là une erreur de certificat dans leurs journaux, c'est attendu.
4. Importez la configuration en associant chaque ancien agent au nouveau, puis révoquez les anciens.
5. Supprimez les dossiers écartés :

```bash
docker run --rm -v backuphub_server-data:/data alpine rm -rf /data/ca.ancienne /data/agents-tls.ancien
```

Pour annuler avant l'étape 3 : arrêtez le serveur, supprimez les nouveaux `ca/` et `agents-tls/`, remettez les anciens.

### Clé de signature des mises à jour

La clé privée `minisign` reste **hors ligne**, chez le propriétaire de la marque. Création : `DEPLOYMENT.md`, « Clé de signature des mises à jour d'agent ».

**Rotation normale**, en deux versions :

1. Créez la nouvelle paire hors ligne. Ajoutez sa clé publique dans `updatePublicKeyNext` de `agent-brand.json`, en gardant l'ancienne dans `updatePublicKey`.
2. Publiez une version **signée par l'ancienne clé** et déployez-la **partout**. Contrôlez les versions sur la page Agents.
3. Passez la nouvelle clé dans `updatePublicKey`, retirez `updatePublicKeyNext`, et publiez la version suivante **signée par la nouvelle**.
4. Détruisez l'ancienne clé privée.

Un agent resté sur une version antérieure à l'étape 2 refuse les nouveaux paquets : mettez-le à jour à la main.

**Clé perdue** : plus aucune mise à jour à distance n'est possible. Créez une paire, construisez une version avec la nouvelle clé publique, et installez-la **à la main** sur chaque machine. Les sauvegardes ne sont pas touchées.

**Clé volée** : même procédure, en urgence. En attendant, mettez `updates.allowRemoteUpdate` à `false` dans l'`agent.json` des machines sensibles. Un voleur doit aussi passer par votre serveur pour envoyer un paquet : contrôlez les comptes administrateurs et le journal d'audit.

La rotation est couverte par les tests automatisés du vérificateur de paquets, pas par un exercice entre deux versions publiées.
