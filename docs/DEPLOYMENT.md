# Déploiement

Version courte, étape par étape : `INSTALLATION.md`. Vie courante (mises à jour, sauvegarde du serveur, rotations, pannes) : `OPERATIONS.md`.

Les valeurs entre chevrons (`<...>`) sont à définir au moment du déploiement. Les ports indiqués sont les **valeurs par défaut de BackupHub**, toutes configurables.

## Serveur central (VPS dédié, Docker)

### Flux réseau

L'interface est **directement accessible sur `http(s)://<IP-du-serveur>:<port>`**, sans reverse proxy obligatoire. Si l'administrateur en place un (NPM, Traefik, Caddy...), il le configure de son côté en pointant vers ces ports (ADR-0012).

| Flux | Port par défaut | Protocole | Exposition |
|---|---|---|---|
| UI + API | 8443 | HTTPS | Accès normal. Certificat auto-signé généré au premier démarrage, ou certificat fourni |
| UI + API | 8080 | HTTP | **Désactivable**. Par défaut redirige vers 8443. Mode HTTP pur possible (voir plus bas) |
| gRPC agents | 9443 | TLS + mTLS | Publié directement, ou via un proxy en **TCP passthrough** uniquement (un proxy qui termine TLS casse le mTLS). Ce port ne sert que le contrat gRPC : l'UI et l'API n'y répondent pas, et inversement |
| PostgreSQL | 5432 | | Réseau Docker interne uniquement |

### Modes d'accès à l'interface

| Mode | Configuration | Usage | Limites |
|---|---|---|---|
| **HTTPS auto-signé** (défaut) | Rien à faire | Accès par IP sur LAN, VPN ou Internet | Avertissement du navigateur à la première visite (empreinte affichée dans les logs pour vérification) |
| **HTTPS certificat fourni** | `BackupHub__Ui__Tls__CertificatePath` (+ `BackupHub__Ui__Tls__KeyPath` si la clé est dans un fichier séparé), format PEM | Domaine avec certificat existant | Seul cas où HSTS est envoyé (S18) |
| **Derrière un reverse proxy** | Proxy vers `https://<serveur>:8443` (ou `http://<serveur>:8080` en mode HTTP), `BackupHub__TrustedProxies` renseigné | Domaine public, Let's Encrypt géré par le proxy | Ne pas mettre en tampon `/api/v1/events` (Server-Sent Events) ni le couper avant 5 min d'inactivité apparente : le serveur envoie `X-Accel-Buffering: no` et un `ping` toutes les 15 s |
| **HTTP pur** | `BackupHub__Ui__AllowInsecureHttp=true` | Réseau de confiance uniquement, ou proxy qui termine TLS | Bandeau d'avertissement permanent ; passkeys indisponibles (contexte non sécurisé) ; le TOTP reste obligatoire |

Le flux OAuth Google intégré exige une URL de redirection **HTTPS sur un nom de domaine** : Google n'accepte ni une adresse IP ni un HTTP non local. En accès par IP, l'UI bascule automatiquement sur le mode « coller la sortie de `rclone authorize` », exécuté sur le poste de l'administrateur (voir phase 04).

### docker-compose.yml

Le fichier de référence est **`deploy/docker-compose.yml`** (serveur + PostgreSQL 18). Les données sont dans des **volumes Docker nommés** : aucun dossier à créer ni droit à ajuster sur l'hôte, alors que le serveur tourne en utilisateur non root (UID 1654).

| Volume | Monté sur | Contenu |
|---|---|---|
| `server-data` | `/app/data` | `tls/` (certificat UI, clé `0600`), `keys/` (trousseau Data Protection : cookies de session, jetons anti-forgery et clés de chiffrement des secrets stockés en base ; dossier `0700`, fichiers chiffrés par le certificat du trousseau), `ca/` (CA interne des agents : `ca.crt`, `ca.key` en `0600`, chiffrée par le certificat du trousseau), `agents-tls/` (certificat du canal agents, émis par la CA ; `server.key` chiffrée de même) |
| `db-data` | `/var/lib/postgresql` | Base PostgreSQL (chemin attendu par l'image `postgres:18`) |

Hors volumes, le fichier compose monte deux **secrets Docker** : le certificat du trousseau et son mot de passe (voir « Certificat du trousseau » ci-dessous). Ce sont des fichiers de l'hôte, `secrets/` à côté du fichier compose par défaut (`deploy/secrets/` dans le dépôt, ignoré par git).

Image : `ghcr.io/dockev03/backuphub/server:<version>` (amd64 et arm64), publiée par le workflow `release.yml` au push d'un tag `vX.Y.Z` (voir « Publication d'une release »). Les préversions (`-rc.N`, `-alpha.N`) ne déplacent ni `latest` ni `X.Y`. `docker-compose.yml` et le modèle `env.example` sont joints à chaque release : le dépôt n'est pas nécessaire pour installer le serveur.

Configuration par le fichier `deploy/.env` (modèle : `deploy/.env.example`, jamais versionné) :

| Variable `.env` | Clé serveur | Défaut | Rôle |
|---|---|---|---|
| `DB_PASSWORD` | `ConnectionStrings__Default` | **obligatoire** | Mot de passe PostgreSQL |
| `BACKUPHUB_PUBLIC_URL` | `BackupHub__PublicUrl` | vide | URL de l'UI vue par l'utilisateur ; son hôte est ajouté au certificat, son port sert de cible à la redirection HTTP ; transmise aux agents pour « Ouvrir la console » du client de bureau |
| `BACKUPHUB_TLS_NAMES` | `BackupHub__Ui__Tls__SubjectAltNames` | hôte de `PublicUrl`, sinon `localhost`, `127.0.0.1`, `::1` | IP et noms DNS du certificat auto-signé, séparés par des virgules |
| | `BackupHub__Ui__Tls__CertificatePath` / `KeyPath` | vide | Certificat fourni (PEM), à monter dans le conteneur |
| `BACKUPHUB_DATAPROTECTION_CERTIFICATE_FILE` | `BackupHub__DataProtection__CertificatePath` (`/run/secrets/dataprotection-certificate`) | `./secrets/dataprotection.pfx` | **Obligatoire.** Certificat PKCS#12 (clé RSA de 2048 bits au moins) qui chiffre le trousseau Data Protection |
| `BACKUPHUB_DATAPROTECTION_PASSWORD_FILE` | `BackupHub__DataProtection__CertificatePasswordFile` (`/run/secrets/dataprotection-certificate-password`) | `./secrets/dataprotection.password` | Fichier contenant le mot de passe du certificat (un saut de ligne final est ignoré). `BackupHub__DataProtection__CertificatePassword` le donne directement, à éviter |
| | `BackupHub__DataProtection__PreviousCertificatePath` / `PreviousCertificatePasswordFile` | vide | Ancien certificat, le temps d'une rotation (voir plus bas) |
| | `BackupHub__DataProtection__AllowUnprotectedKeys` | `false` | Trousseau en clair si aucun certificat n'est configuré. **Développement uniquement** : avertissement à chaque démarrage |
| `BACKUPHUB_HTTP_PORT` | `BackupHub__Ui__HttpPort` | `8080` | Vide : écouteur HTTP désactivé |
| `BACKUPHUB_ALLOW_INSECURE_HTTP` | `BackupHub__Ui__AllowInsecureHttp` | `false` | Mode HTTP pur |
| `BACKUPHUB_TRUSTED_PROXIES` | `BackupHub__TrustedProxies` | vide | IP ou réseaux CIDR des reverse proxies, séparés par des virgules |
| `BACKUPHUB_HTTPS_PUBLISHED_PORT` / `BACKUPHUB_HTTP_PUBLISHED_PORT` / `BACKUPHUB_AGENTS_PUBLISHED_PORT` | | `8443` / `8080` / `9443` | Ports publiés sur l'hôte (les ports du conteneur restent 8443, 8080 et 9443) |
| `BACKUPHUB_AGENTS_NAMES` | `BackupHub__Agents__SubjectAltNames` | hôte de `PublicUrl`, plus `localhost`, `127.0.0.1`, `::1` | IP et noms DNS par lesquels les agents joignent le serveur, séparés par des virgules (certificat du canal agents). **À renseigner** avec l'adresse utilisée dans la commande d'installation des agents |
| | `BackupHub__Agents__Port` | `9443` | Port du canal agents dans le conteneur |
| | `BackupHub__Agents__CertificateLifetime` | `90.00:00:00` | Validité des certificats agents (de 5 min à 365 jours) |
| `BACKUPHUB_ENROLLMENT_TOKEN_LIFETIME` | `BackupHub__Agents__EnrollmentTokenLifetime` | `01:00:00` | Validité d'un jeton d'enrôlement (de 1 min à 7 jours) |
| | `BackupHub__Agents__EnrollRateLimitPermitLimit` / `EnrollRateLimitWindow` | `10` / `00:01:00` | Tentatives d'enrôlement autorisées par IP et par fenêtre |
| | `BackupHub__Agents__CertificateRenewalWindow` | `30.00:00:00` | Les agents renouvellent leur certificat quand il leur reste moins que cette durée (d'une minute à 364 jours, plus courte que `CertificateLifetime`) |
| | `BackupHub__Agents__HeartbeatInterval` | `00:00:30` | Intervalle de heartbeat demandé aux agents (`Welcome`), de 5 s à 10 min |
| | `BackupHub__Agents__OfflineAfter` | `00:01:30` | Un agent sans message pendant cette durée est déconnecté et affiché hors ligne (de 6 s à 1 h, plus long que `HeartbeatInterval`) |
| | `BackupHub__Agents__CommandTimeout` | `00:00:10` | Attente maximale de la réponse d'un agent à une requête du serveur (navigateur de fichiers), de 1 s à 1 min ; au-delà, l'UI reçoit 504 |
| | `BackupHub__Agents__DestinationTestTimeout` | `00:01:00` | Attente maximale du test d'une destination par un agent (rclone, tué par l'agent après 45 s), de 50 s à 10 min ; au-delà, l'UI reçoit 504 |
| | `BackupHub__Agents__RepositoryStatsTimeout` | `00:25:00` | Attente maximale d'une mesure d'espace par un agent (`restic stats` et `rclone about`), de 1 min à 1 h |
| | `BackupHub__Agents__DockerDiscoveryTimeout` | `00:07:00` | Attente maximale d'une découverte Docker par un agent (F02), de 1 min à 30 min |
| | `BackupHub__Storage__StatsInterval` | `1.00:00:00` | Intervalle des mesures d'espace de chaque dépôt (de 1 h à 7 jours) ; une mesure suit aussi chaque prune |
| | `BackupHub__Storage__QuotaWarningPercent` | `85` | Remplissage du compte de destination au-delà duquel l'interface avertit (de 50 à 99) |
| | `BackupHub__Alerts__DispatchInterval` | `00:00:10` | Intervalle d'envoi de la file des notifications (tous canaux) |
| | `BackupHub__Alerts__LateCheckInterval` | `00:01:00` | Intervalle de la recherche des jobs en retard |
| | `BackupHub__Alerts__RetryDelays__0` ... | 1 min, 5 min, 30 min, 2 h, 6 h | Délais entre deux tentatives d'envoi d'une notification (10 au plus) ; une liste fournie remplace celle par défaut |
| | `BackupHub__Alerts__SmtpTimeout` | `00:00:20` | Délai maximal d'un échange avec le serveur SMTP |
| | `BackupHub__Alerts__HistoryRetention` | `30.00:00:00` | Durée de conservation des notifications envoyées ou abandonnées |
| | `BackupHub__Notifications__BlockPrivateNetworks` | `false` | Refuse les canaux HTTP vers une adresse privée, locale ou de bouclage (S12), vérifiée sur l'adresse connectée |
| | `BackupHub__Notifications__HttpTimeout` | `00:00:10` | Délai maximal d'un appel d'un canal HTTP (webhook, Discord, Slack, Telegram, ntfy, monitors) |
| | `BackupHub__Notifications__MaxResponseBytes` | `65536` | Taille maximale lue de la réponse d'un canal HTTP |
| | `BackupHub__Notifications__TelegramApiBaseUrl` | `https://api.telegram.org/` | Adresse de l'API des bots Telegram (une instance locale de l'API, par exemple) |
| | `BackupHub__Notifications__SweepInterval` | `00:01:00` | Intervalle de la surveillance des agents hors ligne, des certificats et de l'espace des comptes |
| | `BackupHub__Runs__LostAfter` | `00:10:00` | Un run sans nouvelles de son agent pendant cette durée est affiché perdu (de 2 min à 24 h) ; une nouvelle tardive le reprend |
| | `BackupHub__Destinations__Google__Scope` | `https://www.googleapis.com/auth/drive.file` | Portée OAuth demandée à Google (une seule portée, sans espace) |
| | `BackupHub__Destinations__Google__StateLifetime` | `00:10:00` | Délai laissé au navigateur entre le départ vers Google et le retour sur le callback (de 1 min à 1 h) |
| | `BackupHub__Destinations__Google__TokenRequestTimeout` | `00:00:10` | Délai de l'échange du code avec Google (de 1 s à 2 min) |
| | `BackupHub__Destinations__Google__AuthorizationEndpoint` / `TokenEndpoint` | points de terminaison de Google | À ne changer que pour un test ou un relais ; HTTPS obligatoire (HTTP seulement vers une adresse de bouclage) |

Le flux OAuth intégré de Google exige que `BACKUPHUB_PUBLIC_URL` soit en **HTTPS avec un nom DNS** (Google refuse HTTP, sauf `localhost`, et les adresses IP) et que l'URI de redirection `<PublicUrl>/api/v1/destinations/oauth/callback` soit déclarée dans le client OAuth. Sinon l'interface propose de coller la sortie de `rclone authorize`.
| | `BackupHub__Ui__EventsStreamLifetime` | `00:05:00` | Durée de vie d'un flux temps réel du navigateur (`/api/v1/events`) ; le navigateur le rouvre, ce qui revérifie la session (de 1 s à 1 h) |
| | `BackupHub__Ui__EventsStreamsPerUser` | `5` | Flux temps réel ouverts par utilisateur (onglets) ; au-delà, `429` |
| `BACKUPHUB_SESSION_LIFETIME` | `BackupHub__Auth__SessionLifetime` | `08:00:00` | Durée glissante de la session (de 5 min à 7 jours) |
| `BACKUPHUB_LOCKOUT_MAX_FAILED_ATTEMPTS` | `BackupHub__Auth__LockoutMaxFailedAttempts` | `5` | Échecs (mot de passe, code TOTP, passkey ou code de récupération) avant verrouillage du compte |
| `BACKUPHUB_LOCKOUT_DURATION` | `BackupHub__Auth__LockoutDuration` | `00:15:00` | Durée du verrouillage |
| `BACKUPHUB_AUTH_RATE_LIMIT` | `BackupHub__Auth__RateLimitPermitLimit` | `10` | Requêtes de connexion et d'initialisation autorisées par IP et par fenêtre |
| | `BackupHub__Auth__RateLimitWindow` | `00:01:00` | Fenêtre du rate limiting |
| | `BackupHub__Auth__Passkeys__ServerDomain` | (vide) | Domaine auquel les passkeys sont liées (ex. `backup.example.com`) ; vide : le nom d'hôte de chaque requête. Jamais une IP : les navigateurs refusent les passkeys sur une adresse IP (ADR-0018) |
| | `BackupHub__Auth__PasswordMinLength` | `12` | Longueur minimale des mots de passe (aucune règle de composition, NIST SP 800-63B) |
| | `BackupHub__Auth__ActivationLinkLifetime` | `2.00:00:00` | Validité d'un lien d'activation (création d'un compte, réinitialisation de la 2FA), de 1 h à 14 jours |

Le conteneur n'a ni shell ni `curl` : son healthcheck lance le serveur en mode `--health-probe`, qui appelle `/health/live` en épinglant le certificat du serveur. `/health/ready` vérifie en plus la base.

### Certificat du trousseau

Le trousseau Data Protection (`keys/` du volume `server-data`) contient les clés qui chiffrent les secrets stockés en base : clients OAuth et tokens Google, mots de passe Restic, mot de passe SMTP, secrets des canaux de notification et des bases de données. Le même certificat chiffre aussi la **clé privée de la CA des agents** (`ca/ca.key`) et celle du **certificat du canal agents** (`agents-tls/server.key`) : sans lui, une copie du volume ne permet ni d'émettre un certificat d'agent ni de se faire passer pour le serveur auprès des agents (`SECURITY.md` S3). Chaque clé y est **chiffrée par un certificat** fourni par l'opérateur et gardé **hors du volume** : une copie du volume et de la base ne suffit pas à déchiffrer les secrets (`SECURITY.md` S5). Sans certificat, le serveur **refuse de démarrer** (sauf `BackupHub__DataProtection__AllowUnprotectedKeys=true`, réservé au développement). Il refuse aussi un fichier illisible, un mauvais mot de passe, un certificat sans clé privée RSA ou une clé de moins de 2048 bits.

Création, dans le dossier du fichier compose (`deploy/` du dépôt, ou le dossier de la release), une fois :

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

Le serveur tourne en UID 1654 : les deux fichiers doivent lui appartenir (Docker Compose monte les secrets de fichier tels quels). Pour les placer ailleurs, renseigner `BACKUPHUB_DATAPROTECTION_CERTIFICATE_FILE` et `BACKUPHUB_DATAPROTECTION_PASSWORD_FILE` dans `.env`.

**Sauvegarder le certificat et son mot de passe à part**, hors de ce serveur et hors des sauvegardes du volume (gestionnaire de mots de passe, coffre). **Perdre le certificat, c'est perdre tous les secrets stockés** : il faut alors ressaisir chaque destination (client OAuth, autorisation Google), le SMTP, les canaux et les bases, et les mots de passe des dépôts Restic ne sont plus lisibles dans BackupHub (d'où leur sauvegarde hors BackupHub, plus bas). Les sessions ouvertes sont aussi perdues.

**Mise à jour d'une installation existante** (versions antérieures à ce correctif, trousseau en clair) : créer le certificat comme ci-dessus, mettre à jour `docker-compose.yml`, puis redémarrer. Au démarrage, le serveur chiffre sur place chaque clé encore en clair (le fichier n'est remplacé qu'après une vérification par déchiffrement) ; les secrets existants restent lisibles, rien n'est à ressaisir. Il chiffre de même `ca/ca.key` et `agents-tls/server.key` ; la CA ne change pas, les agents enrôlés continuent de se connecter sans ré-enrôlement. Les **anciennes sauvegardes du volume** contiennent toujours ces clés en clair : les détruire, ou les protéger comme la base elle-même. Si une copie a pu fuir, régénérer la CA (arrêter le serveur, supprimer `ca/` et `agents-tls/`, redémarrer) oblige à ré-enrôler tous les agents.

**Rotation du certificat** : créer le nouveau certificat, garder l'ancien en `BackupHub__DataProtection__PreviousCertificatePath` (et son mot de passe en `PreviousCertificatePasswordFile`), redémarrer : les clés chiffrées par l'ancien certificat sont rechiffrées par le nouveau. Après ce démarrage, l'ancien certificat peut être retiré de la configuration. Une clé chiffrée par un certificat qui n'est pas configuré est laissée telle quelle et signalée en erreur dans les logs (ses secrets sont illisibles tant que ce certificat manque). Les clés de la CA et du canal agents sont rechiffrées au même démarrage. En revanche, si l'une d'elles est chiffrée par un certificat absent de la configuration (ou si aucun certificat n'est configuré), le serveur **refuse de démarrer** plutôt que de régénérer la CA : remettre le bon certificat, en `CertificatePath` ou `PreviousCertificatePath`.

**Récupérer une clé de la CA avec openssl seul** (audit, migration hors BackupHub) : `ca.key` contient un bloc `ENCRYPTED PRIVATE KEY` (PKCS#8 standard) et un bloc `WRAPPED KEY PASSWORD` (1 octet de version, 32 octets d'empreinte SHA-256 du certificat, puis le mot de passe chiffré en RSA-OAEP-SHA256). Dans un dossier temporaire privé, avec une copie de `ca.key` :

```bash
openssl pkcs12 -in dataprotection.pfx -passin file:dataprotection.password -nocerts -nodes -out ring.key
sed -n '/BEGIN WRAPPED KEY PASSWORD/,/END WRAPPED KEY PASSWORD/p' ca.key | sed '1d;$d' | base64 -d | tail -c +34 > wrapped.bin
openssl pkeyutl -decrypt -inkey ring.key -in wrapped.bin -pkeyopt rsa_padding_mode:oaep \
  -pkeyopt rsa_oaep_md:sha256 -pkeyopt rsa_mgf1_md:sha256 -out ca.password
openssl pkcs8 -in ca.key -passin file:ca.password -out ca-clear.key
```

Supprimer ensuite `ring.key`, `ca.password` et `ca-clear.key`.

### Première installation

1. Depuis la page de la release (`https://github.com/<propriétaire>/<dépôt>/releases`), télécharger `docker-compose.yml`, `env.example` et `SHA256SUMS` dans un dossier dédié (par exemple `/opt/backuphub`), puis :

   ```bash
   sha256sum --check --ignore-missing SHA256SUMS
   cp env.example .env && chmod 600 .env
   # Renseigner DB_PASSWORD (openssl rand -base64 32), BACKUPHUB_VERSION=<version> et de préférence BACKUPHUB_PUBLIC_URL
   # Créer le certificat du trousseau dans ce même dossier (section précédente, sous-dossier secrets/)
   docker compose pull && docker compose up -d
   ```

   Depuis une copie du dépôt, la même chose se fait dans `deploy/` (`cp .env.example .env`). Les migrations de la base sont appliquées automatiquement au démarrage. Fixer `BACKUPHUB_VERSION` évite qu'un `docker compose pull` ultérieur change de version sans qu'on l'ait décidé (`latest` sinon, qui désigne la dernière version stable, jamais une préversion).
2. Récupérer dans les logs le jeton d'initialisation (affiché une seule fois) et l'empreinte du certificat HTTPS auto-signé : `docker compose logs server | grep -E "setup token|TLS fingerprint"`. L'empreinte de la CA des agents (`Agents CA fingerprint`) y figure aussi ; l'UI la fournit avec chaque jeton d'enrôlement. Tant qu'aucun compte n'existe, un nouveau jeton est généré à chaque démarrage ; il disparaît dès que l'administrateur est créé.
3. Ouvrir `https://<IP-du-serveur>:8443`, vérifier l'empreinte affichée par le navigateur, puis l'UI : l'assistant de premier démarrage (langue, compte Admin, TOTP, URL publiques, marque, première destination) s'ouvre avec ce jeton.

### Ce qu'il faut sauvegarder du serveur lui-même

| Élément | Pourquoi |
|---|---|
| Volume `server-data` : `ca/` | Sans la CA, tous les agents doivent être ré-enrôlés. `ca.key` est chiffrée : elle ne se relit qu'avec le certificat du trousseau |
| Volume `server-data` : `tls/` | Sinon nouveau certificat auto-signé, nouvel avertissement navigateur |
| Volume `server-data` : `keys/` | Trousseau Data Protection (chiffré). Sans lui, les sessions ouvertes sont perdues et tous les secrets stockés en base (clients OAuth et tokens Google, mots de passe Restic, SMTP, canaux, bases) sont **illisibles** ; les `state` OAuth en cours sont aussi invalidés |
| Certificat du trousseau et son mot de passe (`deploy/secrets/`), **à part** du volume | Sans eux, `keys/` est indéchiffrable : mêmes conséquences. Les garder séparés des sauvegardes du volume et de la base, sinon une seule copie suffit à tout déchiffrer |
| Base PostgreSQL (`pg_dump`) | Configuration, jobs, historique |
| Mots de passe des dépôts Restic, **hors BackupHub** | Seule garantie de restauration si tout le serveur est perdu |

L'export chiffré de la configuration (F45, Administration) complète ces sauvegardes sans les remplacer : il reprend la configuration (destinations, jobs, dépôts avec leurs mots de passe s'il inclut les secrets, notifications, marque) mais ni la CA, ni les comptes, ni les agents, ni l'historique. Après un import sur une nouvelle instance, les agents doivent être enrôlés à nouveau puis associés à ceux du fichier lors de l'aperçu. Un export avec secrets se conserve comme une sauvegarde de la base, avec une phrase de passe longue gardée à part (ADR-0017).

Le serveur central doit donc être lui-même sauvegardé, idéalement par un mécanisme indépendant de BackupHub. Exemple pour le volume de données (serveur arrêté) :

```bash
docker run --rm -v backuphub_server-data:/data:ro -v "$PWD":/backup alpine tar czf /backup/server-data.tgz -C /data .
```

## Agent Linux

Mode recommandé : **service systemd** (accès complet au système de fichiers, hooks pouvant appeler `docker exec` pour les dumps de bases).

Le paquet de l'agent est une archive autonome par plateforme (`<binaire>-<version>-<rid>.tar.gz`) : le binaire de l'agent, `install.sh` et l'unité systemd, rendus pour la marque de construction. Seuls `restic` et `rclone` sont téléchargés à l'installation, à des versions épinglées dont la somme SHA-256 est vérifiée. L'archive et `SHA256SUMS` se téléchargent sur la page de la release ; à défaut, elle se construit avec `deploy/agent/package.sh <rid> <dossier> --version <X.Y.Z>`.

```bash
# Vérifier l'archive avec SHA256SUMS, l'extraire, puis installer (le jeton arrive sur l'entrée standard)
sha256sum --check --ignore-missing SHA256SUMS
tar -xzf backuphub-agent-<version>-linux-x64.tar.gz && cd backuphub-agent-<version>-linux-x64
echo '<jeton-enrolement>' | sudo ./install.sh --server https://<ip-ou-domaine>:9443 --ca-fingerprint <empreinte-CA> --allowed-root /srv --token-stdin
```

Le jeton ne passe **jamais en argument** (visible dans `ps`) : `--token` est refusé ; il est lu sur l'entrée standard (`--token-stdin`) ou dans la variable `AGENT_ENROLL_TOKEN`. Le script :
1. Valide ses entrées et vérifie les SHA-256 de `restic` et `rclone` **avant** de rien installer (somme erronée : arrêt, rien n'est modifié).
2. Installe le binaire agent, `restic` et `rclone` dans `/opt/backuphub-agent/` (`0755`).
3. Crée `/etc/backuphub-agent/agent.json` (root:root, `0600`) avec `serverUrl`, `caFingerprint`, `dataDirectory`, `allowedRoots` (`--allowed-root`, répétable ; aucune par défaut, donc rien de navigable tant qu'on n'en ajoute pas ; chemins absolus et canoniques, sur un lecteur local sous Windows), `restoreDirectory`, `resticPath` et `rclonePath`.
4. Crée le dossier de données `/var/lib/backuphub-agent/` (`0700`) et lance `enroll` (le jeton est transmis à l'agent par son entrée standard).
5. Installe et active `backuphub-agent.service`, puis le démarre si l'agent est enrôlé.

Prérequis sur la machine : root, `sha256sum`, `bunzip2`, `unzip`, `curl` ou `wget` (sauf `--tools-dir`). Options utiles : `--no-enroll`, `--no-service`, `--tools-dir <dossier>` (installation hors ligne : archives restic et rclone posées dans ce dossier, SHA-256 vérifié quand même). Relancer le script met à jour les binaires sans toucher à `agent.json` ni à l'identité. `sudo ./install.sh --uninstall` retire le service et les binaires et garde configuration et identité ; `--purge` supprime tout.

**Unité systemd** : `Type=notify`, `Restart=on-failure` (5 s), `RestartPreventExitStatus=4` (identité refusée par le serveur : agent révoqué ou inconnu, un redémarrage n'y changerait rien, l'unité reste en échec jusqu'au ré-enrôlement) et un durcissement minimal (`NoNewPrivileges`, `PrivateTmp`, `ProtectKernel*`, `ProtectControlGroups`, `RestrictSUIDSGID`, `LockPersonality`). Ni `ProtectSystem` ni `ProtectHome` : l'agent lit tout ce qu'on lui demande de sauvegarder et restaure où on le lui demande.

**Proxy sortant** : `restic` et `rclone` sont lancés avec un environnement construit de zéro (`SECURITY.md` S5). Seules les variables `HTTPS_PROXY`, `HTTP_PROXY`, `NO_PROXY` (et leurs minuscules), `SSL_CERT_FILE` et `SSL_CERT_DIR` du service leur sont transmises : pour passer par un proxy, les définir dans l'environnement du service (`systemctl edit backuphub-agent`, section `[Service]`, `Environment=HTTPS_PROXY=...`). Leurs fichiers temporaires vont dans `<dataDirectory>/tmp`.

### Plateformes des binaires agent

`linux-x64`, `linux-arm64`, `win-x64`, publiés en binaire autonome (fichier unique, sans runtime .NET à installer). Les noms de service, binaires et dossiers ci-dessous sont ceux de la marque par défaut ; ils changent avec la marque de construction (W04, `branding/<marque>/agent-brand.json`, voir `WHITE-LABEL.md`).

### agent.json (exemple)

```json
{
  "serverUrl": "https://<ip-ou-domaine>:9443",
  "consoleUrl": "https://<ip-ou-domaine>:8443",
  "caFingerprint": "<empreinte SHA-256 de la CA, fournie par l'assistant « Ajouter un agent »>",
  "dataDirectory": "/var/lib/backuphub-agent",
  "allowedRoots": [
    "/var/lib/docker/volumes",
    "/srv",
    "/etc"
  ],
  "restoreDirectory": "/var/lib/backuphub-agent/restore",
  "resticPath": "/opt/backuphub-agent/restic",
  "rclonePath": "/opt/backuphub-agent/rclone",
  "hooks": {
    "pre-maintenance": {
      "command": "/usr/local/sbin/pre-backup.sh",
      "timeoutSeconds": 600
    }
  },
  "docker": {
    "enabled": false,
    "path": "/usr/bin/docker",
    "allowExec": false,
    "allowStopContainers": false
  },
  "databases": {
    "tools": {
      "pg_dump": "/usr/lib/postgresql/17/bin/pg_dump"
    }
  },
  "tray": {
    "allowRunNow": "admins"
  },
  "updates": {
    "allowRemoteUpdate": true,
    "allowDowngrade": false,
    "rollbackAfterMinutes": 10
  }
}
```

`consoleUrl` est optionnelle : c'est l'adresse que le client de bureau ouvre avec « Ouvrir la console ». Sans elle, l'agent reprend `BACKUPHUB_PUBLIC_URL` du serveur, reçue à chaque connexion ; sans l'une ni l'autre, l'entrée est grisée (`serverUrl` est le canal des agents, il ne sert pas l'interface). Les racines ci-dessus sont des exemples ; adapter à chaque machine (64 racines et 64 hooks au plus). Un hook est lancé tel que déclaré (`command` : un exécutable, sans argument ni shell ajouté), avec un `PATH` fixe (`/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin` sous Linux et macOS, dossiers système sous Windows) et les variables `BACKUPHUB_JOB_ID`, `BACKUPHUB_RUN_ID` et, pour un post-hook, `BACKUPHUB_RUN_STATUS` (`succeeded`, `failed`, `cancelled`) ; aucun secret ne lui est transmis. Un code de sortie non nul ou un dépassement de `timeoutSeconds` est un échec : la fin de sa sortie d'erreur apparaît dans le message du run. `resticPath` et `rclonePath` sont optionnels : par défaut, l'agent prend les binaires posés à côté de son exécutable, jamais ceux du `PATH`. Le jeton d'enrôlement est passé à l'installation et n'est jamais écrit dans `agent.json`. Les bases de données se sauvegardent nativement (voir `DATABASES.md`) : un hook de dump n'est plus nécessaire dans la plupart des cas.

L'intégration Docker (`docker`) est **désactivée par défaut** : tant que `enabled` est faux, l'agent refuse toute commande Docker du serveur (`ERROR_DISABLED`) sans rien lancer. Activée, elle passe par la CLI `docker` (pas de bibliothèque cliente) : `path` est optionnel et, par défaut, l'agent essaie `/usr/bin/docker` puis `/usr/local/bin/docker` sous Linux, `/usr/local/bin/docker`, `/opt/homebrew/bin/docker` puis `/Applications/Docker.app/Contents/Resources/bin/docker` sous macOS, `C:\Program Files\Docker\Docker\resources\bin\docker.exe` sous Windows, jamais le `PATH`. La CLI est lancée avec un environnement vide : elle parle au démon local par défaut (socket `/var/run/docker.sock` ou tube nommé sous Windows) ; un démon distant ou rootless (`DOCKER_HOST`) n'est pas pris en charge. L'utilisateur du service doit pouvoir joindre le démon (root, ou membre du groupe `docker`, ce qui équivaut à des droits root sur l'hôte). `allowExec` et `allowStopContainers` servent aux dumps en conteneur (06a-3) et à l'arrêt de projet (06c). Avec `allowStopContainers`, un job peut arrêter les conteneurs d'un projet Compose découvert pendant sa sauvegarde (coupure de service volontaire) ; ils sont redémarrés à la fin du run, et au démarrage suivant de l'agent si celui-ci a été tué entre-temps (`docker-stopped.json`). Une source Compose (dossier du projet) exige seulement `enabled`. Un dump en conteneur exige `enabled` et `allowExec` : sans eux, le run échoue avant toute demande de secrets.

La section `tray` ne concerne que le client de barre des tâches (service Windows ; macOS en phase 11). `allowRunNow` (`none`, `admins` par défaut, `everyone`) décide qui peut lancer ou arrêter une sauvegarde depuis l'icône ; `logPath` (optionnel, chemin absolu) est le dossier de journaux que montre « Ouvrir les journaux » aux administrateurs ; les installeurs ne le renseignent pas (l'agent journalise dans le journal système, voir « Agent Windows 11 »). Aucun réglage ni aucune requête locale ne permet d'arrêter l'agent depuis le client (`WINDOWS-CLIENT.md`).

Les clients des moteurs de bases (`databases.tools`, optionnel) ne servent qu'aux instances locales et distantes : en conteneur, ce sont ceux de l'image. Clés acceptées : `mariadb-dump`, `mariadb`, `mysqldump`, `mysql`, `pg_dump`, `pg_dumpall`, `psql` ; valeur : chemin absolu de l'exécutable. Un client non listé est cherché dans une liste fixe d'emplacements (`DATABASES.md`, « Mise en oeuvre (06a-3) »), jamais dans le `PATH`. Utile quand plusieurs versions coexistent : `pg_dump` doit être au moins de la version du serveur PostgreSQL.

### Enrôlement et démarrage de l'agent

L'agent a trois commandes : `enroll`, `run` et `init` (écrit un premier `agent.json`, utilisée par le MSI). `update-guard` est interne, lancée par l'agent pendant une mise à jour. Le jeton d'enrôlement ne passe jamais en argument (visible dans `ps`) : il est lu dans la variable `AGENT_ENROLL_TOKEN` ou sur l'entrée standard.

```bash
# Une seule fois, après la création de agent.json (fait par le script d'installation)
sudo AGENT_ENROLL_TOKEN='<jeton>' /opt/backuphub-agent/backuphub-agent enroll --config /etc/backuphub-agent/agent.json
```

```bash
# Service
/opt/backuphub-agent/backuphub-agent run --config /etc/backuphub-agent/agent.json
```

`enroll` vérifie l'empreinte de la CA (`caFingerprint`) avant d'envoyer le jeton, puis enregistre l'identité dans `<dataDirectory>/identity` (clé `0600` sous Linux, chiffrée par DPAPI machine sous Windows). Codes de sortie : `0` succès, `1` échec, `2` usage, `3` agent déjà enrôlé. `run` refuse de démarrer tant que l'agent n'est pas enrôlé ; il se reconnecte seul après une coupure (backoff de 1 s à 60 s) et sort avec le code `4` si le serveur refuse son identité (agent révoqué ou inconnu) : un redémarrage n'y changerait rien, il faut ré-enrôler l'agent.

### Variante Docker (optionnelle)

Possible pour les hôtes où l'on ne veut rien installer : montage de `/` en lecture seule sur `/host`, racines exprimées sous `/host/...`. Limite : les hooks nécessitant `docker exec` imposent de monter le socket Docker, ce qui équivaut à des droits root sur l'hôte. À documenter et réserver aux cas justifiés.

## Agent Windows 11

- Installation via **MSI** (service agent, client de barre des tâches, `restic` et `rclone`), voir `WINDOWS-CLIENT.md`. Les MSI (`fr-FR`, `en-US`) et le paquet `<binaire>-<version>-win-x64.zip` (agent + `install.ps1`, pour les installations scriptées sans MSI) se téléchargent sur la page de la release, avec `SHA256SUMS` (`Get-FileHash <fichier> -Algorithm SHA256` sous PowerShell, à comparer à la ligne du fichier).
- Binaire et outils dans `C:\Program Files\BackupHub Agent\`, configuration (`agent.json`) et données (`data\`) dans `C:\ProgramData\BackupHub\` (ACL : SYSTEM et Administrateurs uniquement). Les noms viennent de `windowsProductName` et `windowsCompany` de la marque.
- Service Windows exécuté en `LocalSystem`, démarrage automatique différé, redémarrage 60 s après un arrêt en erreur (pas de boucle serrée pour un agent dont l'identité est refusée, code de sortie `4`).
- Restic est lancé avec `--use-fs-snapshot` (VSS) pour sauvegarder les fichiers ouverts.
- Racines d'exemple : `C:\Users\<utilisateur>\Documents`, `D:\Data`.
- Journaux de l'agent : journal des événements Windows (Observateur d'événements, journal Application, source = nom du binaire de l'agent). L'agent n'écrit aucun fichier de journal ; `tray.logPath` n'est donc pas renseigné par l'installeur et « Ouvrir les journaux » n'apparaît pas dans le menu du client (décision 09c).

### MSI (09c)

Un MSI par langue d'interface (`<binaire>-<version>-win-x64-fr-FR.msi` et `-en-US.msi`, même produit : l'un met l'autre à niveau). Installation silencieuse, depuis une **invite de commandes administrateur** (la commande est donnée par l'assistant « Ajouter un agent ») :

```bat
msiexec /i "<package>.msi" /qn SERVER_URL=https://<ip-ou-domaine>:9443 CA_FINGERPRINT=<empreinte-CA> ALLOWED_ROOTS="D:\Data|C:\Users\<utilisateur>\Documents" ENROLL_TOKEN=<jeton-enrolement> /l*v install.log
```

| Propriété | Rôle |
|---|---|
| `SERVER_URL` | Adresse du canal agents (`https://hôte:port`, sans chemin). Requise à la première installation |
| `CA_FINGERPRINT` | Empreinte SHA-256 de la CA (64 chiffres hexadécimaux, deux-points acceptés). Requise à la première installation |
| `ALLOWED_ROOTS` | Racines navigables, séparées par `\|` (caractère interdit dans un chemin Windows). Facultatif : aucune racine = rien de navigable |
| `ENROLL_TOKEN` | Jeton d'enrôlement. Facultatif : sans lui, l'agent est installé mais ni enrôlé ni démarré |
| `REMOVE_DATA` | À la désinstallation, `1` supprime aussi configuration, identité et données locales (défaut : conservées) |

- **Jeton** : propriété cachée (`Hidden`, action différée `HideTarget`), jamais écrite dans le journal MSI (`/l*v`) ni dans `agent.json` ; l'action personnalisée le transmet à `enroll` sur l'entrée standard. **Écart assumé** avec la règle de `install.ps1` (jeton hors ligne de commande) : une propriété MSI se passe sur la ligne de commande de `msiexec`. Celle-ci n'est lisible que par une session administrateur (le processus est élevé), le jeton est à usage unique, valable 60 min par défaut et consommé en quelques secondes. Il reste dans l'historique de l'invite de commandes jusqu'à sa fermeture.
- **Première installation** : `agent init` écrit `agent.json` (valeurs validées comme au démarrage de l'agent), puis `enroll` si un jeton est donné, puis le service démarre. Un enrôlement en échec (jeton expiré, serveur injoignable, empreinte fausse) **annule toute l'installation** (code 1603, raison dans le journal MSI) : rien n'est laissé, la commande peut être relancée avec un nouveau jeton.
- **Mise à niveau** (MSI d'une version plus récente, même commande ou double clic) : `agent.json` et l'identité ne sont pas des fichiers du MSI, ils sont conservés ; aucun ré-enrôlement (un jeton donné est ignoré si l'agent est déjà enrôlé).
- **Désinstallation** (Paramètres > Applications, ou `msiexec /x "<package>.msi" /qn`) : service et programmes supprimés, configuration et identité **conservées** ; `REMOVE_DATA=1`, ou la case du dialogue de suppression (relancer le MSI puis « Supprimer »), supprime aussi `C:\ProgramData\<windowsCompany>`. Jamais pendant une mise à niveau.
- **Installation interactive** (double clic) : un écran « Connexion au serveur » demande les mêmes valeurs (jeton masqué, un dossier par ligne).
- **Construction** (Windows uniquement, WiX a besoin de `msi.dll`) : `installer\windows\build-msi.ps1 -Version x.y.z -OutputDir <dossier> [-BrandFile <agent-brand.json>] [-CertificateThumbprint <sha1>] [-TimestampUrl <url>]`. Le script publie l'agent et le client à la marque, télécharge `restic` et `rclone` aux versions épinglées (SHA-256 vérifié, `-ToolsDirectory` pour une construction hors ligne), signe puis construit les deux MSI. La marque doit déclarer `msiUpgradeCode`.

### Script PowerShell (sans MSI)

```powershell
# PowerShell administrateur, depuis le dossier extrait du zip. Le jeton est lu dans AGENT_ENROLL_TOKEN
# (ou sur l'entrée standard avec -TokenStdin, ou saisi masqué), jamais en paramètre.
Unblock-File .\install.ps1   # si le zip vient d'Internet (marque de provenance)
$env:AGENT_ENROLL_TOKEN = '<jeton-enrolement>'
.\install.ps1 -Server https://<ip-ou-domaine>:9443 -CaFingerprint <empreinte-CA> -AllowedRoot 'D:\Data','C:\Users\<utilisateur>\Documents'
```

Le script vérifie les SHA-256 de `restic` et `rclone` (versions épinglées) avant d'installer quoi que ce soit, écrit `agent.json`, lance l'enrôlement, enregistre le service et le démarre. Relancé, il met à jour les binaires sans toucher à la configuration. `.\install.ps1 -Uninstall` retire le service et les binaires (`-Purge` supprime aussi configuration et identité). Options : `-NoEnroll`, `-NoService`, `-ToolsDirectory <dossier>` (hors ligne). Il n'installe pas le client de barre des tâches.

### Signature Authenticode

L'agent, le client, l'action personnalisée et les MSI sont signés quand un certificat de signature de code de la marque est fourni (sinon SmartScreen avertit à l'installation). En CI, deux secrets du dépôt : `WINDOWS_SIGNING_PFX` (PFX en base64) et `WINDOWS_SIGNING_PASSWORD`, plus la variable `WINDOWS_SIGNING_TIMESTAMP_URL` (serveur d'horodatage RFC 3161 de l'autorité, facultatif mais recommandé : sans horodatage, la signature expire avec le certificat). Le PFX est importé dans le magasin de l'utilisateur du runner et `signtool` signe par empreinte : aucun mot de passe sur une ligne de commande. Sans secret, la CI signe avec un certificat autosigné éphémère pour vérifier l'étape à chaque build ; ces MSI ne sont pas distribuables.

## Clé de signature des mises à jour d'agent

Les mises à jour à distance (F41) n'installent qu'un paquet signé par la clé **hors ligne** de la marque (ADR-0011, `SECURITY.md` S11). Sur une machine hors ligne, avec `minisign` 0.11 ou plus récent :

1. `minisign -G -p <marque>.pub -s <marque>.key` : la clé secrète, protégée par mot de passe, ne quitte jamais cette machine (en garder une copie hors ligne : sa perte impose de redistribuer les agents à la main).
2. Recopier la deuxième ligne de `<marque>.pub` (`RW...`) dans `updatePublicKey` de `branding/<marque>/agent-brand.json`, puis construire les agents. Un agent construit sans clé refuse toute mise à jour à distance (cas de la marque par défaut jusqu'à sa première release signée).
3. Pour chaque paquet : `deploy/agent/sign-package.sh <paquet> <rid> <X.Y.Z> --brand <marque> --key <marque>.key` écrit `<paquet>.minisig` avec le commentaire de confiance `product=<serviceName> version=X.Y.Z rid=<rid>` et affiche la SHA-256 du paquet. La version est une version de release (`X.Y.Z`, sans suffixe) : l'agent refuse un paquet qui n'est pas strictement plus récent que lui, sauf `updates.allowDowngrade`.

### Mise à jour à distance d'un agent

1. Par l'API (`POST /api/v1/agent-updates/packages`, voir `PROTOCOL.md` ; ou depuis l'écran Paramètres > Mises à jour des agents, onglet Paquets), envoyer le paquet et son `.minisig`, pris sur la page de la release : le binaire seul `<binaire>-<version>-<rid>` pour Linux (pas l'archive), un MSI de l'agent pour Windows. Le serveur les garde dans `<DataDirectory>/updates` (option `BackupHub:Updates:PackageDirectory`) ; 512 Mio au plus.
2. Demander la mise à jour d'un agent en ligne, avec un code TOTP. L'agent télécharge le paquet sur son canal mTLS, le vérifie, puis une copie de son exécutable (la garde) installe la nouvelle version et redémarre le service.
3. Si la nouvelle version ne se reconnecte pas dans `updates.rollbackAfterMinutes` (10 min par défaut, de 2 à 60), la garde remet l'exécutable précédent et redémarre le service ; la mise à jour passe `rolledBack` avec la raison. Une mise à jour sans aucune nouvelle pendant 2 h (`BackupHub:Updates:StaleAfter`) passe `failed` (`timed_out`).

Section `updates` de `agent.json` : `allowRemoteUpdate` (vrai par défaut ; faux : l'agent refuse toute mise à jour à distance), `allowDowngrade` (faux par défaut), `rollbackAfterMinutes`. Conditions : sous Linux, l'agent doit tourner sous systemd (`systemd-run` et `systemctl` présents) ; sous Windows, en service installé par le MSI. Le travail se fait dans `<dataDirectory>/updates` (supprimé après validation) et l'état dans `<dataDirectory>/update-state.json`. **Écart Windows** : le retour arrière remet seulement l'exécutable de l'agent, la base MSI affiche alors la nouvelle version ; relancer une mise à jour ou réparer avec le MSI d'origine la remet en cohérence.

Rotation : générer une nouvelle paire, la déclarer dans `updatePublicKeyNext`, distribuer une version signée par l'ancienne clé, puis signer avec la nouvelle et la passer dans `updatePublicKey` (procédure complète dans `OPERATIONS.md`).

## Publication d'une release

Réservé au propriétaire de la marque (le dépôt et sa clé de signature). Le workflow `release.yml` construit tout ; seule la signature des paquets de mise à jour se fait à la main, sur la machine hors ligne de la clé.

1. Sur `main`, attendre que la CI du commit soit **verte**, puis poser un tag annoté et le pousser : `git tag -a v<X.Y.Z> -m "v<X.Y.Z>" && git push origin v<X.Y.Z>`. Un tag poussé avant la fin de la CI fait échouer le workflow : le relancer une fois la CI verte. **Ne pas créer le tag en publiant une release dans l'interface de GitHub** : la release serait déjà publiée quand le workflow veut créer son brouillon, et sa dernière étape échouerait. Une préversion (`v<X.Y.Z>-rc.<N>`) suit le même chemin, est marquée « préversion » et ne déplace pas `latest`.
2. Le workflow vérifie la version, la marque et la CI, publie l'image serveur multi-arch sur GHCR (après un scan Trivy sans vulnérabilité haute ou critique corrigeable), construit les paquets agents et les MSI, puis crée une **release en brouillon** avec : archives `linux-x64`, `linux-arm64`, `win-x64`, binaires Linux seuls, MSI `fr-FR` et `en-US`, `docker-compose.yml`, `env.example`, `SHA256SUMS` et les notes de version (tirées des commits depuis la release précédente, `deploy/release/release-notes.sh`).
3. Télécharger le brouillon sur la machine hors ligne, vérifier `SHA256SUMS`, puis signer (voir « Clé de signature des mises à jour d'agent ») :

   ```bash
   for rid in linux-x64 linux-arm64; do deploy/agent/sign-package.sh <binaire>-<X.Y.Z>-$rid $rid <X.Y.Z> --brand <marque> --key <marque>.key; done
   for msi in <binaire>-<X.Y.Z>-win-x64-*.msi; do deploy/agent/sign-package.sh "$msi" win-x64 <X.Y.Z> --brand <marque> --key <marque>.key; done
   minisign -S -s <marque>.key -m SHA256SUMS
   ```

   Une préversion ne se signe pas pour la mise à jour à distance (l'agent n'accepte qu'une version `X.Y.Z`) ; `SHA256SUMS` peut l'être quand même.
4. Joindre les fichiers `.minisig` au brouillon, relire les notes, puis **publier** la release. Le workflow ne modifie jamais une release publiée ; relancé, il remplace les fichiers d'un brouillon.

**Marque** : le workflow construit les agents et les MSI de la marque désignée par la variable du dépôt `RELEASE_BRAND` (un dossier de `branding/`, `default` si elle est absente) ; l'image serveur est la même pour toutes les marques, qui se règlent au premier démarrage (`WHITE-LABEL.md`). La marque doit déclarer `msiUpgradeCode`. Lancé à la main (Actions > Release > Run workflow, avec une version et une marque), le workflow construit seulement les fichiers des agents et les dépose en artefact du run, sans image ni release : utile pour vérifier une marque.

**Authenticode** : avec les secrets `WINDOWS_SIGNING_PFX` et `WINDOWS_SIGNING_PASSWORD` (voir « Signature Authenticode »), les MSI et les programmes qu'ils contiennent sont signés et la signature est vérifiée avant publication. Sans eux, les MSI sont publiés **non signés** (SmartScreen avertit) et les notes de version le signalent ; aucun certificat autosigné n'est utilisé pour une release.

## Vérifications après déploiement

- [ ] UI accessible sur `https://<IP>:8443`, 2FA exigée ; le port 8080 redirige vers HTTPS (ou est désactivé).
- [ ] Si un reverse proxy est utilisé : en-têtes `X-Forwarded-*` acceptés uniquement depuis son adresse.
- [ ] Connexion gRPC sans certificat client refusée sur tout RPC sauf `Enroll`.
- [ ] Agent visible « en ligne » dans l'UI après enrôlement.
- [ ] Un jeton d'enrôlement déjà consommé est refusé.
- [ ] Sauvegarde manuelle réussie, puis **restauration testée** avec `restic` en ligne de commande, sans BackupHub.
