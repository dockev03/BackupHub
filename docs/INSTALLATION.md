# Guide d'installation rapide

Version courte pour mettre en service le serveur et les agents. Le détail (toutes les variables, sécurité, désinstallation, signature) est dans `DEPLOYMENT.md` ; les bases de données dans `DATABASES.md`.

Les noms utilisés ici (`backuphub-agent`, dossiers, service) sont ceux de la marque par défaut : ils changent avec la marque de construction (`WHITE-LABEL.md`).

## 0. Avant de commencer

**Ports par défaut** du serveur, tous modifiables :

| Port | Rôle | Qui doit y accéder |
|---|---|---|
| 8443 | Interface web et API (HTTPS) | Les navigateurs |
| 8080 | Redirection vers 8443 (désactivable) | Les navigateurs |
| 9443 | Canal des agents (gRPC mTLS) | **Toutes les machines à sauvegarder** |

**Où trouver les paquets** : sur la page de chaque release GitHub (`https://github.com/dockev03/backuphub/releases`), avec `SHA256SUMS` pour les vérifier (`sha256sum --check --ignore-missing SHA256SUMS`).

| Paquet | Fichier de la release |
|---|---|
| Serveur | `docker-compose.yml` et `env.example` ; l'image `ghcr.io/dockev03/backuphub/server:<version>` est tirée par Docker |
| Agent Linux | `<binaire>-<version>-linux-x64.tar.gz` ou `-linux-arm64.tar.gz` |
| Agent Windows | `<binaire>-<version>-win-x64-fr-FR.msi` (ou `en-US`) ; `<binaire>-<version>-win-x64.zip` pour une installation scriptée sans MSI |

Sans release (version de développement), les mêmes fichiers se construisent avec `deploy/agent/package.sh <rid> <dossier> --version <x.y.z>` et, sous Windows, `installer\windows\build-msi.ps1 -Version <x.y.z> -OutputDir <dossier>`.

## 1. Serveur central (hôte Docker)

Prérequis : Docker avec le plugin Compose, les ports 8443 et 9443 ouverts sur le pare-feu.

Dans un dossier dédié (par exemple `/opt/backuphub`), avec `docker-compose.yml`, `env.example` et `SHA256SUMS` de la release :

```bash
sha256sum --check --ignore-missing SHA256SUMS
cp env.example .env && chmod 600 .env
```

Dans `.env`, renseigner au minimum :

```ini
DB_PASSWORD=<mot-de-passe-long>
BACKUPHUB_VERSION=<version, par exemple 1.0.0>
# Adresse que les agents utiliseront (IP et/ou nom DNS), séparées par des virgules
BACKUPHUB_AGENTS_NAMES=<IP-du-serveur>,<nom-dns-éventuel>
# Noms du certificat HTTPS de l'interface
BACKUPHUB_TLS_NAMES=<IP-du-serveur>,<nom-dns-éventuel>
```

Créer ensuite le certificat qui chiffre les clés du serveur (obligatoire, le serveur refuse de démarrer sans lui) :

```bash
mkdir -p secrets
openssl rand -base64 32 | tr -d '\n' > secrets/dataprotection.password
openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes -subj "/CN=key ring" \
  -keyout secrets/dataprotection.key -out secrets/dataprotection.crt
openssl pkcs12 -export -inkey secrets/dataprotection.key -in secrets/dataprotection.crt \
  -passout file:secrets/dataprotection.password -out secrets/dataprotection.pfx
rm secrets/dataprotection.key secrets/dataprotection.crt
sudo chown 1654:1654 secrets/dataprotection.pfx secrets/dataprotection.password
sudo chmod 400 secrets/dataprotection.pfx secrets/dataprotection.password
```

Copier `secrets/dataprotection.pfx` et `secrets/dataprotection.password` **hors du serveur** (coffre, gestionnaire de mots de passe) : les perdre rend illisibles tous les secrets enregistrés (`DEPLOYMENT.md`, « Certificat du trousseau »).

```bash
docker compose pull && docker compose up -d
docker compose logs server | grep -E "setup token|TLS fingerprint"
```

Si le paquet GHCR est privé, faire d'abord `docker login ghcr.io` avec un jeton GitHub ayant le droit `read:packages`.

Puis ouvrir `https://<IP-du-serveur>:8443`, vérifier que l'empreinte affichée par le navigateur correspond à `TLS fingerprint`, et suivre l'assistant avec le `setup token` : langue, compte administrateur, TOTP, URL publiques, marque, première destination Google Drive.

**À sauvegarder hors de BackupHub** : le volume `backuphub_server-data` (CA des agents, clés de chiffrement), le certificat du trousseau et son mot de passe (à part du volume), la base PostgreSQL et les mots de passe des dépôts Restic (voir `DEPLOYMENT.md`, « Ce qu'il faut sauvegarder du serveur lui-même »).

## 2. Postes et serveurs Linux

Prérequis : root, `systemd`, `sha256sum`, `bunzip2`, `unzip`, `curl` ou `wget`. Architectures : x64 et arm64 (Raspberry Pi 64 bits).

1. Dans l'interface : **Agents > Ajouter un agent**. L'assistant fournit un **jeton d'enrôlement** (usage unique, valable 1 h) et l'**empreinte de la CA**.
2. Sur la machine, avec l'archive `backuphub-agent-<version>-linux-<x64|arm64>.tar.gz` :

```bash
sha256sum --check --ignore-missing SHA256SUMS
tar -xzf backuphub-agent-<version>-linux-x64.tar.gz && cd backuphub-agent-<version>-linux-x64
echo '<jeton>' | sudo ./install.sh --server https://<IP-du-serveur>:9443 --ca-fingerprint <empreinte-CA> --allowed-root /home --allowed-root /etc --token-stdin
```

3. Vérifier : l'agent passe « en ligne » dans l'interface en quelques secondes.

```bash
systemctl status backuphub-agent
journalctl -u backuphub-agent -f
```

- `--allowed-root` (répétable) fixe les dossiers visibles dans le navigateur de fichiers ; sans racine, rien n'est navigable. Les racines se modifient ensuite dans `/etc/backuphub-agent/agent.json`, puis `sudo systemctl restart backuphub-agent`.
- Le script installe aussi `restic` et `rclone` (versions épinglées, sommes vérifiées) dans `/opt/backuphub-agent/`.
- Relancer `install.sh` avec une nouvelle archive met l'agent à jour sans toucher à sa configuration.

## 3. Serveurs Docker et stacks Compose

Installer l'agent **directement sur l'hôte** comme au point 2 (pas dans un conteneur) : il tourne en root et peut joindre le démon Docker local. Ajouter les racines utiles, par exemple `--allowed-root /var/lib/docker/volumes --allowed-root /srv` (dossier des projets Compose).

L'intégration Docker est **désactivée par défaut**. L'activer localement dans `/etc/backuphub-agent/agent.json` :

```json
"docker": {
  "enabled": true,
  "allowExec": true,
  "allowStopContainers": false
}
```

| Réglage | Permet |
|---|---|
| `enabled` | Découverte des conteneurs et des projets Compose, sauvegarde du dossier d'un projet (fichiers compose, `.env`) |
| `allowExec` | Dump des bases **dans** leur conteneur (`docker exec`) : MariaDB, MySQL, PostgreSQL, MongoDB, Redis |
| `allowStopContainers` | Mode cohérence : arrêt des conteneurs d'un projet pendant la sauvegarde de ses volumes, redémarrage garanti ensuite (coupure de service volontaire) |

```bash
sudo systemctl restart backuphub-agent
```

Puis dans l'interface :
1. **Agents > (l'agent) > onglet Docker > Lancer la découverte**.
2. Sur une base détectée : **Sauvegarder cette base** (instance créée avec les identifiants du conteneur, aucun mot de passe stocké), puis compléter le job (destination, planning, rétention).
3. Sur un projet Compose : **Sauvegarder ce projet** (sauvegarde de sa configuration). Pour ses volumes, ajouter le chemin `/var/lib/docker/volumes/<projet>_...` en source, avec ou sans cohérence Docker.

Un dump en flux suffit pour une base : l'arrêt du projet n'est utile que pour des volumes applicatifs qui ne supportent pas une copie à chaud.

## 4. Windows 11

1. Dans l'interface : **Agents > Ajouter un agent**, plateforme Windows. L'assistant donne la commande `msiexec` complète.
2. Dans une **invite de commandes administrateur** :

```bat
msiexec /i "backuphub-agent-<version>-win-x64-fr-FR.msi" /qn SERVER_URL=https://<IP-du-serveur>:9443 CA_FINGERPRINT=<empreinte-CA> ALLOWED_ROOTS="C:\Users\<utilisateur>\Documents|D:\Data" ENROLL_TOKEN=<jeton> /l*v install.log
```

Ou double clic sur le MSI : un écran « Connexion au serveur » demande les mêmes valeurs.

3. Vérifier : l'agent passe « en ligne » dans l'interface et l'icône apparaît dans la barre des tâches (bouton « Sauvegarder maintenant » selon `tray.allowRunNow`).

- Le MSI installe le service (LocalSystem, démarrage automatique différé), le client de barre des tâches, `restic` et `rclone`. Configuration dans `C:\ProgramData\BackupHub\agent.json`, accessible aux administrateurs seulement ; redémarrer le service après une modification.
- Un enrôlement en échec (jeton expiré, serveur injoignable) annule toute l'installation : relancer avec un nouveau jeton, la raison est dans `install.log`.
- Journaux : Observateur d'événements, journal **Application**.
- Mise à jour : lancer le MSI d'une version plus récente, configuration et identité sont conservées.
- Sans MSI (déploiement scripté, sans client de barre des tâches) : `install.ps1` du zip `win-x64`, voir `DEPLOYMENT.md`, « Script PowerShell ».

## 5. Après l'installation

- [ ] Agent « en ligne » dans l'interface.
- [ ] Une destination Google Drive testée (**Destinations > Tester**).
- [ ] Un job créé et une sauvegarde manuelle réussie.
- [ ] Une **restauration testée** (onglet Snapshots du job), et une fois avec `restic` seul (`RESTORE-MANUAL.md`).
- [ ] Les mots de passe des dépôts Restic conservés hors de BackupHub.
