# Déploiement

Les valeurs entre chevrons (`<...>`) sont à définir au moment du déploiement. Les ports indiqués sont les **valeurs par défaut de BackupHub**, toutes configurables.

## Serveur central (VPS dédié, Docker)

### Flux réseau

L'interface est **directement accessible sur `http(s)://<IP-du-serveur>:<port>`**, sans reverse proxy obligatoire. Si l'administrateur en place un (NPM, Traefik, Caddy...), il le configure de son côté en pointant vers ces ports (ADR-0012).

| Flux | Port par défaut | Protocole | Exposition |
|---|---|---|---|
| UI + API | 8443 | HTTPS | Accès normal. Certificat auto-signé généré au premier démarrage, ou certificat fourni |
| UI + API | 8080 | HTTP | **Désactivable**. Par défaut redirige vers 8443. Mode HTTP pur possible (voir plus bas) |
| gRPC agents | 9443 | TLS + mTLS | Publié directement, ou via un proxy en **TCP passthrough** uniquement (un proxy qui termine TLS casse le mTLS) |
| PostgreSQL | 5432 | | Réseau Docker interne uniquement |

### Modes d'accès à l'interface

| Mode | Configuration | Usage | Limites |
|---|---|---|---|
| **HTTPS auto-signé** (défaut) | Rien à faire | Accès par IP sur LAN, VPN ou Internet | Avertissement du navigateur à la première visite (empreinte affichée dans les logs pour vérification) |
| **HTTPS certificat fourni** | `BackupHub__Ui__Certificate__Path` + mot de passe | Domaine avec certificat existant | |
| **Derrière un reverse proxy** | Proxy vers `https://<serveur>:8443` (ou `http://<serveur>:8080` en mode HTTP), `BackupHub__TrustedProxies` renseigné | Domaine public, Let's Encrypt géré par le proxy | |
| **HTTP pur** | `BackupHub__Ui__AllowInsecureHttp=true` | Réseau de confiance uniquement, ou proxy qui termine TLS | Bandeau d'avertissement permanent ; passkeys indisponibles (contexte non sécurisé) ; le TOTP reste obligatoire |

Le flux OAuth Google intégré exige une URL de redirection **HTTPS sur un nom de domaine** : Google n'accepte ni une adresse IP ni un HTTP non local. En accès par IP, l'UI bascule automatiquement sur le mode « coller la sortie de `rclone authorize` », exécuté sur le poste de l'administrateur (voir phase 04).

### docker-compose.yml (cible)

```yaml
services:
  server:
    image: backuphub/server:<version>
    restart: unless-stopped
    environment:
      ConnectionStrings__Default: "Host=db;Database=backuphub;Username=backuphub;Password=${DB_PASSWORD}"
      BackupHub__PublicUrl: "https://<ip-ou-domaine>:8443"     # URL utilisée dans les e-mails et liens
      BackupHub__Ui__HttpsPort: "8443"
      BackupHub__Ui__HttpPort: "8080"                         # vide pour désactiver
      BackupHub__Ui__AllowInsecureHttp: "false"
      BackupHub__AgentEndpoint__Port: "9443"
      BackupHub__AgentEndpoint__PublicHost: "<ip-ou-domaine>"
      BackupHub__TrustedProxies: ""                           # IP du reverse proxy si utilisé
      BackupHub__DataProtection__CertificatePassword: "${DP_CERT_PASSWORD}"
    volumes:
      - ./data/ca:/app/data/ca              # CA interne : clé privée, 0600
      - ./data/keys:/app/data/keys          # trousseau Data Protection
      - ./data/tls:/app/data/tls            # certificat UI (auto-signé généré ou fourni)
      - ./branding:/app/branding:ro         # facultatif : marque personnalisée (voir WHITE-LABEL.md)
    ports:
      - "8443:8443"
      - "8080:8080"
      - "9443:9443"
    depends_on:
      db:
        condition: service_healthy

  db:
    image: postgres:17
    restart: unless-stopped
    environment:
      POSTGRES_DB: backuphub
      POSTGRES_USER: backuphub
      POSTGRES_PASSWORD: ${DB_PASSWORD}
    volumes:
      - ./data/postgres:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U backuphub"]
      interval: 10s
      retries: 5
```

Secrets dans un `.env` hors dépôt Git (ou secrets Docker).

L'image serveur est publiée en **linux/amd64** et **linux/arm64** : elle tourne sur un VPS, un Raspberry Pi 4/5 ou un NAS compatible Docker. Aucun élément de l'image ne dépend d'une infrastructure particulière ; le reverse proxy est au choix (NPM, Traefik, Caddy) ou absent.

### Première installation

1. `docker compose up -d`.
2. Récupérer dans les logs le jeton d'initialisation (affiché une seule fois) et l'empreinte du certificat HTTPS auto-signé : `docker compose logs server | grep -E "Setup token|TLS fingerprint"`.
3. Ouvrir `https://<IP-du-serveur>:8443`, vérifier l'empreinte affichée par le navigateur, puis l'UI : l'assistant de premier démarrage (langue, compte Admin, TOTP, URL publiques, marque, première destination) s'ouvre avec ce jeton.

### Ce qu'il faut sauvegarder du serveur lui-même

| Élément | Pourquoi |
|---|---|
| `data/ca` | Sans la CA, tous les agents doivent être ré-enrôlés |
| `data/tls` | Sinon nouveau certificat auto-signé, nouvel avertissement navigateur |
| `data/keys` + mot de passe du certificat Data Protection | Sans eux, tokens Google et mots de passe Restic stockés sont **illisibles** |
| Base PostgreSQL (`pg_dump`) | Configuration, jobs, historique |
| Mots de passe des dépôts Restic, **hors BackupHub** | Seule garantie de restauration si tout le serveur est perdu |

Le serveur central doit donc être lui-même sauvegardé, idéalement par un mécanisme indépendant de BackupHub.

## Agent Linux

Mode recommandé : **service systemd** (accès complet au système de fichiers, hooks pouvant appeler `docker exec` pour les dumps de bases).

```bash
# Phase 2+ : script d'installation fourni dans deploy/agent/install.sh
sudo ./install.sh --server https://<ip-ou-domaine>:9443 --token <jeton-enrolement> --ca-fingerprint <empreinte-CA>
```

Le script :
1. Installe le binaire agent dans `/opt/backuphub-agent/`, plus `restic` et `rclone` aux versions épinglées (somme SHA-256 vérifiée).
2. Crée `/etc/backuphub-agent/agent.json` (root:root, `0600`).
3. Crée le dossier de données `/var/lib/backuphub-agent/` (`0700`).
4. Installe et active `backuphub-agent.service`.

### Plateformes des binaires agent

`linux-x64`, `linux-arm64`, `win-x64`. Les noms de service, binaires et dossiers ci-dessous sont ceux de la marque par défaut ; ils changent avec la marque de construction (W04).

### agent.json (exemple)

```json
{
  "serverUrl": "https://<ip-ou-domaine>:9443",
  "caFingerprint": "<empreinte SHA-256 de la CA, fournie par l'assistant « Ajouter un agent »>",
  "dataDirectory": "/var/lib/backuphub-agent",
  "allowedRoots": [
    "/var/lib/docker/volumes",
    "/srv",
    "/etc"
  ],
  "restoreDirectory": "/var/lib/backuphub-agent/restore",
  "hooks": {
    "pre-maintenance": {
      "command": "/usr/local/sbin/pre-backup.sh",
      "timeoutSeconds": 600
    }
  },
  "docker": {
    "enabled": false,
    "allowExec": false,
    "allowStopContainers": false
  },
  "tray": {
    "allowRunNow": "admins"
  },
  "updates": {
    "allowRemoteUpdate": true,
    "allowDowngrade": false
  }
}
```

Les racines ci-dessus sont des exemples ; adapter à chaque machine. Le jeton d'enrôlement est passé à l'installation et n'est jamais écrit dans `agent.json`. Les bases de données se sauvegardent nativement (voir `DATABASES.md`) : un hook de dump n'est plus nécessaire dans la plupart des cas.

### Variante Docker (optionnelle)

Possible pour les hôtes où l'on ne veut rien installer : montage de `/` en lecture seule sur `/host`, racines exprimées sous `/host/...`. Limite : les hooks nécessitant `docker exec` imposent de monter le socket Docker, ce qui équivaut à des droits root sur l'hôte. À documenter et réserver aux cas justifiés.

## Agent Windows 11

- Installation via **MSI** (service agent + client de barre des tâches), voir `WINDOWS-CLIENT.md`. Le script PowerShell `deploy/agent/install.ps1` reste disponible pour les phases antérieures à la phase 09.
- Binaire et outils dans `C:\Program Files\BackupHub Agent\`, configuration et données dans `C:\ProgramData\BackupHub\` (ACL : SYSTEM et Administrateurs uniquement).
- Service Windows exécuté en `LocalSystem`.
- Restic est lancé avec `--use-fs-snapshot` (VSS) pour sauvegarder les fichiers ouverts.
- Racines d'exemple : `C:\Users\<utilisateur>\Documents`, `D:\Data`.

```powershell
msiexec /i BackupHub-Agent-x64.msi /qn SERVER_URL="https://<ip-ou-domaine>:9443" ENROLL_TOKEN="<jeton-enrolement>" CA_FINGERPRINT="<empreinte-CA>"
```

## Vérifications après déploiement

- [ ] UI accessible sur `https://<IP>:8443`, 2FA exigée ; le port 8080 redirige vers HTTPS (ou est désactivé).
- [ ] Si un reverse proxy est utilisé : en-têtes `X-Forwarded-*` acceptés uniquement depuis son adresse.
- [ ] Connexion gRPC sans certificat client refusée sur tout RPC sauf `Enroll`.
- [ ] Agent visible « en ligne » dans l'UI après enrôlement.
- [ ] Un jeton d'enrôlement déjà consommé est refusé.
- [ ] Sauvegarde manuelle réussie, puis **restauration testée** avec `restic` en ligne de commande, sans BackupHub.
