# Sécurité

BackupHub donne au serveur central un pouvoir important sur chaque machine : lire son arborescence et déclencher des sauvegardes avec des droits élevés. **La compromission du serveur ne doit pas se transformer en compromission totale des machines.** Ce document est prioritaire sur tous les autres.

## Actifs à protéger

| Actif | Où | Impact si compromis |
|---|---|---|
| Accès aux machines (via agents) | Serveur, canal gRPC | Fuite d'informations, déclenchement d'actions |
| Token OAuth Google Drive | Base serveur (chiffré), mémoire agent | Lecture/suppression des sauvegardes |
| Mots de passe des dépôts Restic | Base serveur (chiffré), cache agent | Déchiffrement des sauvegardes |
| Clés de la CA interne | Volume serveur | Usurpation d'agents |
| Clés privées des agents | Disque de chaque agent | Usurpation de cet agent |
| Comptes UI | Base serveur | Contrôle total de la plateforme |
| Cloisonnement entre tenants | Base serveur, couche d'accès aux données | Fuite ou altération des données d'un autre tenant |

## Menaces considérées

1. Attaquant Internet sur l'UI (brute force, vol de session, CSRF, XSS).
2. Attaquant Internet sur l'endpoint gRPC (agent non enrôlé, rejeu de jeton, DoS).
3. Serveur central compromis cherchant à exécuter du code ou lire des fichiers sur les agents.
4. Agent compromis cherchant à usurper un autre agent ou accéder à ses secrets.
5. Accès en lecture au compte Google Drive (fuite du token ou compte Google compromis).
6. Fuite de secrets via logs, messages d'erreur, dumps ou dépôt Git.
7. Utilisateur ou agent d'un tenant cherchant à accéder aux données d'un autre tenant.

## Exigences

### S1. Authentification de l'interface

- ASP.NET Core Identity, mots de passe hachés (algorithme par défaut d'Identity, PBKDF2 avec itérations élevées ou supérieur).
- **Second facteur obligatoire** pour tous les comptes : TOTP (RFC 6238) au minimum, passkeys/WebAuthn en option. Un compte sans 2FA configurée ne peut accéder qu'à la page d'enrôlement 2FA.
- Passkeys (10c-1, ADR-0018) : second facteur seulement, après le mot de passe et à la place du code TOTP, jamais sans mot de passe. Ajout et suppression avec le code TOTP du moment (un faux code compte pour le verrouillage), puis fermeture des autres sessions ; état de cérémonie à usage unique, lié à l'utilisateur, 5 min ; une clé d'un autre compte, une signature ou une origine fausse est refusée et compte pour le verrouillage ; disponibles seulement en HTTPS (ou `localhost`) sur un nom d'hôte, jamais sur une adresse IP. Audit `PasskeyAdded`, `PasskeyRemoved`, `LoginSucceeded`/`LoginFailed` avec la méthode `passkey`.
- Codes de récupération à usage unique, générés à l'activation, stockés hachés.
- Verrouillage temporaire du compte après des échecs répétés (Identity lockout : 5 échecs, 15 minutes par défaut, configurables) et limitation de débit sur `/api/v1/auth/*`.
- Cookie de session : `HttpOnly`, `Secure`, `SameSite=Strict`, durée glissante courte (ex. 8 h), invalidation à la déconnexion et au changement de mot de passe/2FA. Le flag `Secure` n'est retiré **que** si le mode HTTP pur est explicitement activé (S18).
- Protection CSRF sur toutes les requêtes mutantes (anti-forgery token).
- Pas d'inscription publique : premier compte créé par l'assistant de première installation, protégé par un jeton d'initialisation affiché dans les logs au premier démarrage.
- Rôles v1 : `Admin` (tout) et `Viewer` (lecture seule). Contrôle d'autorisation côté serveur sur chaque endpoint.
- Gestion des comptes (10c-2) : un administrateur crée un compte par un **lien d'activation** (32 octets aléatoires, seule leur empreinte SHA-256 est stockée, affiché une fois, à usage unique, 48 h par défaut) ; la personne choisit elle-même son mot de passe puis enrôle sa 2FA, l'administrateur ne le connaît jamais. Le jeton voyage dans le fragment de l'adresse (`/activate#...`), jamais envoyé au serveur par le navigateur ni dans un `Referer`. Un lien inconnu, utilisé, expiré ou d'un compte désactivé reçoit la même réponse 404. Changer un rôle ferme les sessions du compte. **Désactiver** un compte ferme ses sessions et refuse toute étape de connexion (mot de passe, TOTP, code de récupération, passkey), y compris une étape en cours ; seul le bon mot de passe apprend que le compte est désactivé. **Réinitialiser la 2FA** supprime la clé TOTP, les codes de récupération, les passkeys **et le mot de passe**, ferme les sessions et produit un nouveau lien d'activation : qui ne connaît que l'ancien mot de passe ne peut pas enrôler son propre authentificateur entre-temps. Un administrateur n'agit jamais sur son propre compte par ces écrans (`409 self`), si bien que le tenant garde toujours l'administrateur actif qui agit.
- **Ré-authentification 2FA des actions critiques** (10c-2) : un seul service serveur (`SecondFactorVerifier`) et un seul champ côté interface. Le code TOTP du moment est redemandé pour révéler le mot de passe d'un dépôt, révoquer un agent, supprimer une destination, demander la suppression de snapshots ou changer la protection, restaurer une base en écrasement, restaurer vers un autre agent, mettre à jour des agents, exporter avec les secrets, importer, ajouter ou supprimer une passkey, et pour toute action sur les comptes. Un code faux compte pour le verrouillage et chaque refus est audité (`reason` = `invalid_code` ou `locked_out`, jamais le code). Pas de fenêtre de grâce : chaque action redemande le code.

### S2. En-têtes et durcissement web

- CSP stricte (`default-src 'self'`, pas de `unsafe-inline` pour les scripts), `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, `frame-ancestors 'none'`, HSTS dans les conditions de S18.
- Le front n'utilise jamais `dangerouslySetInnerHTML`.
- Toute réponse de l'API porte `Cache-Control: no-store` par défaut (10c-3) : secrets montrés une fois (clé TOTP, codes de récupération, liens, mots de passe) jamais gardés par un cache ; seul un endpoint qui le décide explicitement s'en écarte (marque publique : `no-cache`).
- `ForwardedHeaders` configuré uniquement pour le proxy de confiance (liste explicite, pas `KnownProxies` vide avec acceptation globale).

### S3. Canal agents

- Endpoint gRPC sur port Kestrel dédié, **TLS 1.2 minimum, idéalement 1.3**.
- **Pas de confiance aveugle à la première connexion** : le certificat TLS du canal agents est émis par la CA interne (avec SAN IP et/ou DNS configurés) ; l'empreinte SHA-256 de la CA est fournie à l'agent avec le jeton (commande d'installation, QR code mobile) et vérifiée avant tout envoi.
- RPC `Enroll` : seul RPC accessible sans certificat client. Jeton d'enrôlement aléatoire (≥ 128 bits), **usage unique**, TTL court (défaut 60 min), stocké haché, limitation de débit.
- Après enrôlement : **mTLS obligatoire**. L'identité de l'agent est déduite du certificat (empreinte ou CN = `agentId`), jamais d'un champ du message.
- Certificats agents à durée limitée (défaut 90 jours), renouvellement automatique via RPC dédié avant expiration, **révocation** depuis l'UI (liste de révocation vérifiée à chaque connexion).
- Clé privée de la CA (`ca/ca.key`) et clé du certificat du canal agents (`agents-tls/server.key`) stockées sur le volume de données, fichiers en `0600`, jamais dans la base ni dans le dépôt Git, et **chiffrées par le certificat du trousseau** (S5), gardé hors du volume : PKCS#8 chiffré (PBES2, AES-256-CBC) dont le mot de passe aléatoire est chiffré en RSA-OAEP-SHA256 par ce certificat, dans le même fichier (remplacé atomiquement). Lire le volume ne suffit donc plus à émettre un certificat d'agent valide ni à se faire passer pour le serveur. Une clé trouvée en clair (installation antérieure) est chiffrée sur place au démarrage, après vérification, sans changer la CA (aucun ré-enrôlement) ; une clé chiffrée par le certificat précédent (rotation) est rechiffrée. Une clé chiffrée qui ne peut pas être déchiffrée (certificat absent, inconnu, fichier abîmé) **empêche le démarrage** : elle n'est jamais remplacée. Sans certificat (`AllowUnprotectedKeys`, développement seulement), ces clés restent en clair avec un avertissement. Risque résiduel : les sauvegardes du volume antérieures au chiffrement contiennent ces clés en clair.
- Taille maximale des messages gRPC bornée ; timeout sur chaque requête serveur -> agent.

### S4. Ce que l'agent accepte (principe du moindre privilège)

- **Jeu de commandes fermé** (voir `PROTOCOL.md`). Toute commande inconnue est rejetée et journalisée.
- **Aucune exécution de commande arbitraire**, aucun champ « script » ou « commande » envoyé par le serveur.
- **Racines navigables** définies dans `agent.json` local. Chaque chemin demandé est normalisé (`Path.GetFullPath`), les liens symboliques/jonctions sont résolus, puis vérifiés contre les racines. Rejet de tout chemin hors racine. Racines sur un lecteur local uniquement sous Windows (UNC, `\\?\` et `\\.\` refusés dans `agent.json` comme dans les requêtes). Règles détaillées : `PROTOCOL.md`, « Navigateur de fichiers ».
- **Exclusions de navigation par défaut** non désactivables à distance : par exemple `/etc/shadow`, `/root/.ssh`, `/home/*/.ssh`, `C:\Windows\System32\config`, dossier de données de l'agent lui-même. Liste complète dans `PROTOCOL.md` ; un chemin exclu est refusé qu'il existe ou non, et les entrées exclues n'apparaissent pas dans les listes.
- **Sources de sauvegarde** également contraintes aux racines autorisées.
- **Hooks** : déclarés localement par nom (`"dump-mariadb": { "command": "...", "timeoutSeconds": 300 }`). Le serveur ne peut que référencer un nom existant. Le contenu d'un hook n'est jamais transmis par le serveur.
- Le navigateur de fichiers ne renvoie **que des métadonnées** (nom, type, taille, date de modification). Pas de lecture de contenu, pas de téléchargement de fichier via le canal. Aucun fichier n'est ouvert en lecture pour lister un dossier ; un test du descripteur protobuf vérifie qu'aucune commande du serveur ne porte ou ne demande de contenu. Risque résiduel accepté : un lien remplacé entre la vérification et le listage ne donne accès qu'à des métadonnées.
- La restauration se fait **uniquement vers un dossier de restauration** déclaré localement, jamais en écrasement d'un chemin arbitraire en v1. Restauration de fichiers (07a-2) : le serveur n'envoie aucun dossier cible ; l'agent crée un sous-dossier neuf et horodaté de `restoreDirectory` (`0700` sous Unix), refuse un dossier existant, n'utilise jamais `--overwrite` et n'accepte que des chemins de l'arbre du snapshot sans motif restic (`* ? [ ] \`). Sans `restoreDirectory`, la restauration est désactivée ; `restoreDirectory` ne peut être ni le dossier de données de l'agent ni un dossier qui le contient. Restaurer vers un autre agent du tenant (F25) exige un administrateur et le code TOTP courant (un code faux compte pour le verrouillage, S1).
- La lecture des snapshots (07a-1 : liste, dossier d'un snapshot, comparaison) ne renvoie que des métadonnées et des chemins, jamais de contenu ; l'agent construit lui-même les tags restic et n'accepte qu'un snapshot portant le tag du job demandé.

### S5. Secrets

- Chiffrement au repos côté serveur avec **ASP.NET Core Data Protection** ; le trousseau de clés est persisté sur le volume de données (`keys/`, `0700`) et **chaque clé y est chiffrée par un certificat RSA** (PKCS#12, 2048 bits au moins) fourni par l'opérateur **hors du volume**, avec son mot de passe, par secret Docker (`BackupHub:DataProtection:CertificatePath` et `CertificatePasswordFile`). Lire le volume et la base ne suffit donc pas à déchiffrer les secrets. Sans certificat utilisable, le serveur refuse de démarrer ; seul `AllowUnprotectedKeys=true`, explicite et réservé au développement, garde le trousseau en clair (avertissement à chaque démarrage). Au démarrage, les clés encore en clair (installation antérieure) et celles chiffrées par le certificat précédent (rotation, `PreviousCertificatePath`) sont chiffrées sur place par le certificat courant, après vérification par déchiffrement ; les identifiants de clés ne changent pas, les secrets existants restent lisibles. Perte du certificat = secrets illisibles (documenté dans `DEPLOYMENT.md`, « Certificat du trousseau »). Le même certificat chiffre les clés privées de la CA des agents et du canal agents (S3). Risque résiduel : les sauvegardes du volume antérieures au chiffrement contiennent les clés en clair.
- Secrets transmis à l'agent uniquement via `GetJobSecrets` (ou `GetDestinationSecrets` pour un test de destination), en mTLS, au moment de l'exécution ; passés à `restic`/`rclone` **par variables d'environnement du sous-processus**, jamais en argument de ligne de commande (visible dans `ps`).
- `GetJobSecrets` n'est accordé que pour un job de l'agent identifié par le certificat (même tenant), sans demande en attente car les runs planifiés partent de l'agent seul ; un job inconnu, d'un autre agent ou d'un autre tenant est refusé sans distinction. Chaque appel est audité.
- `GetRestoreSecrets` (06b, 07a-2) n'est accordé qu'à l'agent cible d'une restauration en attente ou en cours. Pour une restauration de fichiers, **une seule fois**, avec le dépôt du job source (éventuellement d'un autre agent, même révoqué) et sans aucun mot de passe de base ; l'agent ne met jamais ces secrets en cache ni sur disque. Chaque appel est audité.
- `GetDestinationSecrets` n'est accordé que pour un `TestDestination` envoyé à cet agent pour cette destination et encore en attente, **une seule fois** (`PROTOCOL.md`, « Test d'une destination ») : un agent ne peut pas obtenir de lui-même les secrets d'une destination. Chaque appel est audité.
- L'environnement d'un sous-processus est **construit de zéro** (rien n'est hérité du service, sauf une liste fermée : proxys, certificats, et `SystemRoot`/`windir` sous Windows) ; l'agent n'accepte du serveur que des variables `RCLONE_CONFIG_<NOM>_*` du remote utilisé, jamais `LD_PRELOAD`, `PATH` ou autre (S4 : pas de commande arbitraire par ce biais). rclone garde sa configuration en mémoire (`--config` vers le périphérique nul) : aucun token n'est écrit sur le disque de l'agent.
- Un message d'erreur d'outil renvoyé au serveur est expurgé de chaque valeur secrète reçue (`***`) et borné.
- Cache local agent (exécution hors ligne) : chiffré avec **DPAPI (machine)** sous Windows ; sous Linux, fichier `0600` appartenant au compte du service (root en production), chiffré en AES-256-GCM avec une clé aléatoire propre à l'agent (`secrets.key`, `0600`, même dossier : elle protège une copie isolée du cache, pas contre root). Le job est lié à son entrée (données associées). Utilisé seulement si le serveur est injoignable, jamais contre un refus du serveur ; purgé au retrait du job et à la révocation reçue. Le dossier de données est toujours exclu des sauvegardes et de la navigation. Détails : `PROTOCOL.md`, « Exécution hors ligne ». Risque résiduel accepté dans ADR-0005.
- Le mot de passe de chaque dépôt Restic est **affichable une fois** dans l'UI à la création, avec invitation à le conserver hors BackupHub (gestionnaire de mots de passe). Sans lui, les sauvegardes sont irrécupérables si le serveur est perdu. Ensuite, il ne s'affiche que par « Révéler », avec le code TOTP courant ; un code faux compte pour le verrouillage du compte (S1) et chaque tentative est auditée.
- Redaction systématique : un type `Secret` (ou équivalent) dont `ToString()` renvoie `***`, utilisé partout ; tests vérifiant qu'aucun secret n'apparaît dans les logs.
- `.gitignore` couvre tout fichier de clé, certificat, `.env`, `agent.json` local.

### S6. Google Drive

- Utiliser **un client OAuth Google dédié** (créé par l'utilisateur dans Google Cloud Console), pas l'identifiant partagé par défaut de rclone.
- Portée la plus restreinte compatible avec rclone (`drive.file` si utilisable, sinon `drive`) : `drive.file` par défaut (`BackupHub:Destinations:Google:Scope`), à valider avec un vrai Drive et Restic (sous-étape 04b ou suivantes) ; à défaut, `drive` et un ADR.
- Le client OAuth (`client_id`, `client_secret`) et le token sont chiffrés ensemble au repos (Data Protection, sous-clé du tenant) ; aucune API ne renvoie le secret client ni le token, et aucun log ne les contient (le code d'autorisation non plus).
- Le callback OAuth (`GET /api/v1/destinations/oauth/callback`) est anonyme, car le cookie `SameSite=Strict` n'accompagne pas la redirection de Google : il est authentifié par le `state` (jeton Data Protection, 10 minutes, nonce à usage unique). ADR-0016.
- Les appels vers Google (échange du code) ne suivent aucune redirection, ont un délai et une taille de réponse bornés, et n'acceptent que HTTPS (HTTP seulement vers une adresse de bouclage, pour les tests).
- Les données sont **chiffrées par Restic avant envoi** : un accès en lecture au Drive ne révèle pas le contenu sans le mot de passe du dépôt.
- Risque résiduel : un token Drive volé permet de **supprimer** les sauvegardes. Atténuation documentée : seconde destination future, ou copie hors ligne périodique.

### S7. Audit et journalisation

- Événements audités : connexion (succès/échec), activation/désactivation 2FA, création/révocation d'agent, création de jeton d'enrôlement, création/modification/suppression de job ou de destination (`DestinationCreated`, `DestinationUpdated`, `DestinationDeleted`), autorisation d'une destination (`DestinationAuthorized`, `Details.method` = `oauth` ou `paste`, jamais le token) et son échec (`DestinationAuthorizationFailed`, `Details.reason` = code stable), création/modification/suppression de job (`JobCreated`, `JobUpdated`, `JobDeleted`), création d'un dépôt (`RepositoryCreated`), révélation de son mot de passe (`RepositoryPasswordRevealed`, réussie ou non), secrets remis à un agent (`DestinationSecretsIssued`, `JobSecretsIssued`, accordés ou refusés), exécution manuelle, restauration, consultation du mot de passe d'un dépôt, navigation de fichiers (agent + chemin, y compris les refus de l'agent ; agrégée à une entrée par minute par utilisateur, agent, chemin et résultat, pour ne pas inonder le journal : voir `PROTOCOL.md`), consultation d'un dossier d'un snapshot (`SnapshotBrowsed`, agrégée de même) et comparaison de deux snapshots (`SnapshotsCompared`, 07a-1), restauration de fichiers (`FileRestoreRequested`, acceptée ou refusée, avec agents source et cible et `crossAgent` mais sans les chemins ni le code ; `RestoreSecretsIssued` avec `kind=file` ; `FileRestoreFinished` ; `FileRestoreCancelRequested`, 07a-2), création, modification, suppression et application d'un modèle de job (`JobTemplateCreated`, `JobTemplateUpdated`, `JobTemplateDeleted`, `JobTemplateApplied`, 10a-1 ; l'application écrit aussi un `JobCreated` par job), export, aperçu d'import et import de la configuration (`ConfigurationExported`, `ConfigurationImportPreviewed`, `ConfigurationImported`, 10a-2, réussis ou non, avec des compteurs et un code de raison, jamais la phrase de passe, un nom ni un contenu), comptes utilisateurs (`UserInvited`, `UserActivated`, `UserActivationRenewed`, `UserRoleChanged`, `UserDisabled`, `UserEnabled`, `UserTwoFactorReset`, 10c-2, réussis ou refusés, jamais le lien ni le code), refus de révocation d'agent ou de suppression de destination faute de bon code (`AgentRevoked`, `DestinationDeleted` en échec avec `reason`).
- Audit append-only (pas d'endpoint de suppression), avec utilisateur, IP source, horodatage UTC, cible, résultat.
- Les logs applicatifs ne contiennent aucun secret, aucun token, aucun mot de passe.

### S8. Chaîne d'approvisionnement

- Versions de `restic` et `rclone` **épinglées** avec vérification de somme SHA-256 au téléchargement/packaging.
- Images Docker basées sur des images officielles Microsoft, utilisateur non root pour le serveur.
- Scan Trivy en CI, échec sur vulnérabilités hautes ou critiques corrigeables.
- Dependabot (ou Renovate) activé.

### S9. Bases de données

- Le serveur transmet des **paramètres**, jamais une commande : moteur (énumération), mode, hôte, port, utilisateur, noms de bases validés par expression régulière stricte (`^[A-Za-z0-9$][A-Za-z0-9_$-]{0,63}$`, avec des règles supplémentaires par moteur).
- L'agent construit la commande depuis des modèles internes et la lance **sans shell** (`ProcessStartInfo.ArgumentList`), pour empêcher toute injection.
- Mots de passe par variable d'environnement du sous-processus (`MYSQL_PWD`, `PGPASSWORD`, `REDISCLI_AUTH`), sur l'entrée standard de l'outil (MongoDB, 06d : ses outils ne lisent aucune variable) ou fichier temporaire `0600` supprimé dans un `finally`, jamais en argument.
- Mode « identifiants du conteneur » : l'agent lit lui-même les variables du conteneur ; la valeur ne quitte jamais la machine et n'est jamais remontée.
- L'agent revérifie chaque paramètre reçu avant de lancer quoi que ce soit (moteur, mode, identifiant de conteneur, hôte, port, utilisateur, noms de bases) ; une source hors règle fait échouer l'exécution **avant** la demande des secrets. Un nom de base listé par le moteur hors règle est ignoré avec un avertissement.
- Les clients des moteurs sur l'hôte (modes local et distant) viennent de `databases.tools` dans `agent.json` ou d'une liste fixe d'emplacements, jamais du `PATH`.
- SQLite (06d) : le fichier désigné par le serveur est contrôlé comme une source chemin (racines, exclusions, liens résolus, S4) avant toute demande de secrets. C'est le seul dump écrit sur disque : une copie `0600` dans `<data>/dumps` (dossier `0700`), supprimée dans un `finally` et purgée au démarrage de l'agent. MongoDB (06d) : l'agent copie lui-même la sortie de `mongodump` dans `restic backup --stdin` (sans fichier) ; un dump en échec fait tuer restic avant la fin de son entrée, sans snapshot. Redis et SQLite ne sont jamais restaurés par l'agent.
- Le dump est lu par `restic --stdin-from-command` sans passer par le disque. restic transmet son propre environnement à la commande de dump : le mot de passe du dépôt et les jetons rclone y sont visibles, comme pour un hook. Le client de dump tourne sous le même compte que l'agent ; c'est un binaire choisi localement, jamais une commande du serveur.
- Restauration en écrasement : confirmation par saisie du nom + ré-authentification 2FA + audit.
- Restauration (06b) : la requête `RestoreDatabase` porte des paramètres revérifiés par l'agent avant les secrets (identifiants, cible, noms de bases, snapshot `latest` ou hexadécimal) ; le nom du fichier lu dans le snapshot est dérivé par l'agent, jamais reçu. `GetRestoreSecrets` n'est accordé qu'à l'agent de la restauration, tant qu'elle est en attente ou en cours, avec le mot de passe de la **seule** instance cible (l'agent refuse toute autre entrée) ; chaque appel est audité. Le seul ordre SQL construit par l'agent est un `CREATE DATABASE` figé, sur un nom validé et cité selon le moteur. Le flux de `restic dump` passe dans l'entrée du client sans shell ni fichier temporaire ; le client ne reçoit que son mot de passe, pas l'environnement de restic.

### S10. Intégration Docker de l'agent

- Désactivée par défaut. Activation locale uniquement : `docker.enabled`, `docker.allowExec`, `docker.allowStopContainers`.
- Le serveur ne peut cibler qu'un conteneur **découvert** par l'agent, référencé par son identifiant ; jamais de commande `docker` libre.
- Intégration désactivée : toute commande Docker du serveur est refusée (`ERROR_DISABLED`) sans qu'aucun processus ne soit lancé.
- CLI `docker` lancée sans shell, environnement vide, chemin fixe (`docker.path` ou liste fixe, jamais le `PATH`) ; sous-commandes figées ; seul un identifiant complet de conteneur (`^[0-9a-f]{64}$`) venu de `docker ps` peut devenir un argument. Noms, images et projets remontés sont validés par l'agent puis par le serveur ; un conteneur hors règle est écarté.
- La découverte ne lit que les **noms** des variables d'environnement des conteneurs (modèle d'`inspect` figé), jamais leur valeur. Une variante `_FILE` ne compte pas comme identifiant : son contenu est dans le conteneur, que l'agent ne lit pas.
- Au moment d'un dump en mode « identifiants du conteneur » seulement (06a-3), un second modèle d'`inspect` figé lit la **valeur** d'une liste fermée de variables du moteur (par exemple `MARIADB_USER`, `MARIADB_PASSWORD`, `POSTGRES_PASSWORD`). La valeur n'est ni journalisée ni envoyée au serveur ; elle passe à `docker exec --env MYSQL_PWD` (ou `PGPASSWORD`) **sans valeur** sur la ligne de commande, par l'environnement du processus `docker`. Les variantes `_FILE` sont refusées avec un message clair.
- Un conteneur n'est ciblé que s'il figure dans le registre local de la dernière découverte, avec le même moteur, et seulement si `docker.enabled` et `docker.allowExec` sont activés.
- `docker exec` limité aux binaires de dump et de restauration des moteurs connus : `mariadb-dump`, `mariadb`, `mysqldump`, `mysql`, `pg_dump`, `pg_dumpall`, `psql`, `pg_restore` (06b), `mongodump`, `mongorestore`, `mongosh`, `redis-cli` (06d). `--interactive` n'est ajouté que pour un client qui lit son entrée : le flux d'une restauration, ou le mot de passe des outils MongoDB.
- Arrêt de stack (06c) : seulement si `docker.enabled` et `docker.allowStopContainers` sont activés localement, pour un projet du registre de la dernière découverte, dont seuls les conteneurs en cours d'exécution portant son label sont arrêtés (`docker stop`) puis redémarrés (`docker start`) ; redémarrage garanti dans un `finally` (succès, échec, annulation, arrêt de l'agent), et au démarrage de l'agent s'il a été tué entre-temps (`docker-stopped.json`, relu avec les mêmes contrôles) ; durée d'arrêt maximale bornée (60 s à 6 h), au-delà redémarrage forcé et run en échec.
- Source `ComposeProject` (06c) : le serveur n'envoie que le nom du projet ; le dossier vient du registre local de l'agent et reste soumis aux racines et exclusions (S4).

### S11. Mise à jour des agents

- Paquets signés (signature Ed25519 ou minisign) par une **clé hors ligne** du propriétaire de la marque ; clé publique embarquée dans l'agent à la construction.
- L'agent vérifie signature, version (pas de retour arrière sauf autorisation locale) et somme avant installation.
- Format (10b-1) : signature minisign pré-hachée (Ed25519 de l'empreinte BLAKE2b-512 du paquet, algorithme `ED`) ; l'ancien format qui signe le fichier entier (`Ed`) est refusé. Le commentaire de confiance, couvert par la signature globale, vaut exactement `product=<serviceName> version=X.Y.Z rid=<rid>` : l'agent refuse un autre produit, une autre plateforme, et une version qui n'est pas strictement plus récente (sauf `updates.allowDowngrade` local). Un serveur compromis ne peut donc ni rejouer un ancien paquet signé ni envoyer celui d'une autre plateforme. Les contrôles bon marché (format, clé connue, signature du commentaire, produit, plateforme, version) passent avant la lecture du paquet ; la SHA-256 annoncée par le serveur et la signature sont ensuite vérifiées en une seule lecture. Deux clés au plus sont embarquées (`updatePublicKey`, `updatePublicKeyNext` pour la rotation) ; un agent construit sans clé refuse tout. Chaque refus a un code stable (`no_trusted_key`, `malformed_signature`, `unsupported_algorithm`, `unknown_key`, `invalid_comment_signature`, `malformed_comment`, `wrong_product`, `wrong_platform`, `not_newer`, `checksum_mismatch`, `invalid_signature`).
- Mise à jour déclenchée uniquement par un Admin (ré-authentification 2FA), auditée ; retour automatique à la version précédente si l'agent ne se reconnecte pas.
- Mise en oeuvre (10b-2) : `UpdateAgent` ne porte **ni URL ni commande**, seulement l'identifiant de la mise à jour, la version, la taille, la SHA-256 et la signature. L'agent télécharge le paquet par `DownloadUpdate` sur son canal mTLS ; le serveur ne le sert qu'à l'agent concerné, tant que la mise à jour attend. L'agent vérifie taille, signature, commentaire signé, version annoncée et en-tête du fichier (ELF ou MSI) avant toute écriture hors de `<dataDirectory>/updates`. L'installation et le retour arrière sont faits par une copie de l'exécutable en cours (la garde), lancée hors du service (`systemd-run` sous Linux, processus détaché sous Windows) avec un environnement fixe, sans shell ; aucun argument ne vient du serveur. `updates.allowRemoteUpdate` (vrai par défaut) permet de refuser toute mise à jour à distance localement. Le serveur ne vérifie pas la signature (il ne détient aucune clé) : il ne lit que la forme du commentaire signé pour classer le paquet. Codes TOTP faux comptés pour le verrouillage du compte ; envoi, suppression, demande et fin auditées, jamais le code.

### S12. Notifications

- Secrets des canaux (SMTP, tokens Telegram/Discord, URL de webhook) chiffrés comme les autres secrets.
- Webhooks : délai, taille de réponse et redirections bornés (fait en 08a : 10 s, 64 Kio lus au plus, aucune redirection suivie, ni cookie). Les destinations en adresses privées sont autorisées (usage homelab) mais l'option `BackupHub:Notifications:BlockPrivateNetworks` permet de les interdire ; elle est vérifiée sur l'adresse effectivement connectée (un nom qui se résout autrement ensuite ne la contourne pas).
- Les URL des canaux ne sont jamais journalisées ni renvoyées par l'API (seulement leur hôte) : elles portent souvent un jeton (webhook Discord ou Slack, bot Telegram, monitor).
- Aucune donnée sensible dans les messages : pas de chemin complet de secret, pas d'identifiant, pas de message d'erreur brut non filtré. Fait en 08a : les messages d'erreur sont nettoyés avant l'envoi (caractères de contrôle retirés, identifiants d'URL, valeurs de `password=`, `token=`, `secret=`, en-têtes `Authorization` et longues suites ressemblant à des clés masqués, longueur bornée).

### S13. Éléments de marque

- SVG affichés uniquement via `<img>` et servis avec `Content-Security-Policy: sandbox` ; taille bornée.
- Textes de marque et modèles d'e-mails échappés ; moteur Fluid sans accès hors du modèle fourni. Fait en 08b-1 (`TemplateSandbox`) : seuls les types du modèle de données sont lisibles, balises `include`, `render`, `capture` et `liquid` retirées, plages `(a..b)` et filtre `raw` refusés, filtres inconnus en erreur, étapes (20 000), résultat d'un filtre (64 Kio) et message (256 Kio) bornés ; un modèle personnalisé en échec à l'envoi cède la place au modèle par défaut (`docs/NOTIFICATIONS.md`).

### S14. Client Windows

- ACL du named pipe restreinte (SYSTEM et Administrateurs en contrôle total, utilisateurs authentifiés en lecture/écriture, sessions réseau refusées, première instance exclusive), vérification de l'identité de l'appelant par son jeton pour les requêtes privilégiées (voir `WINDOWS-CLIENT.md`).
- **Jeu fermé de requêtes locales** (09a) : `GetStatus`, `SubscribeEvents`, `RunJobNow`, `CancelRun`, `GetLogPath`. Aucune ne peut arrêter, mettre en pause ou quitter l'agent, désactiver un job, modifier la configuration, lire un secret ou naviguer dans les fichiers : on ne désactive pas la protection depuis l'icône, par erreur ou par malveillance. Un test de contrat fige la liste.
- `RunJobNow` et `CancelRun` suivent `tray.allowRunNow` (`admins` par défaut) ; `RunJobNow` ne prend qu'un identifiant de job déjà planifié sur la machine. Une sauvegarde lancée du client est auditée côté serveur (`LocalRunStarted`).
- Le client n'a accès à aucun secret ni certificat.
- `ENROLL_TOKEN` déclaré caché dans le MSI (jamais journalisé, test CI sur le journal `/l*v`), transmis à l'agent sur son entrée standard par l'action personnalisée, jamais écrit dans `agent.json`. Risque résiduel accepté (09c) : il figure sur la ligne de commande de `msiexec`, lisible par les seuls administrateurs ; usage unique, durée courte.
- Exécutables et MSI signés Authenticode avec le certificat de la marque quand il est fourni (09c).

### S15. Protection contre la suppression (F26)

- Le serveur refuse toute politique de rétention ou suppression qui supprimerait des snapshots plus récents qu'un **seuil minimal** (défaut 7 jours), sauf déverrouillage explicite.
- Suppression manuelle de snapshots : ré-authentification 2FA, délai de grâce configurable (suppression effective différée, annulable), audit.
- Limite assumée : Google Drive n'offre pas d'immuabilité ; un token volé permet toujours la suppression. Une destination à verrouillage objet (S3 Object Lock, F10/F11) sera la vraie réponse.
- Mise en oeuvre (07b) : le seuil est un réglage du tenant (`ProtectionSettings`, 1 à 365 jours) ; il part vers chaque agent dans `RetentionPolicy.keep_within_days`, si bien que toute rétention exécute `restic forget --keep-within=<N>d`. Une suppression manuelle est refusée par le serveur (liste des snapshots par l'agent) puis revérifiée par l'agent au moment d'agir (tag du job et âge sur son horloge). Tout changement du seuil ou du délai de grâce exige un code TOTP ; descendre sous un défaut est le déverrouillage explicite, audité (`unlock=true`) et journalisé en avertissement.

### S16. Clients mobiles

> Exigences cibles des phases 12 et 13 : rien n'est encore développé.

- Clé privée générée dans le **Keystore Android** (StrongBox/TEE si disponible) ou la **Keychain iOS** (`kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly`), non exportable quand la plateforme le permet.
- Mot de passe du dépôt et tokens stockés dans le même coffre, jamais dans les préférences ni en clair.
- Le QR code d'enrôlement contient URL, jeton à usage unique et empreinte CA ; il expire avec le jeton et s'affiche une seule fois.
- Le serveur ne peut pas modifier les préférences réseau/énergie du téléphone.
- APK signé par la clé de la marque ; mise à jour proposée uniquement si la signature correspond.

### S17. macOS

> Exigences cibles de la phase 11 : rien n'est encore développé.

- LaunchDaemon root ; socket IPC `0660` root:staff, identité de l'appelant vérifiée par `getpeereid`.
- L'« Accès complet au disque » est accordé par l'utilisateur ; l'agent ne tente aucun contournement de TCC.

### S18. Accès direct à l'interface (IP:port)

- HTTPS par défaut avec certificat auto-signé généré au premier démarrage (clé `0600` dans `data/tls`), empreinte affichée dans les logs pour vérification.
- Port HTTP : redirection vers HTTPS par défaut. Mode HTTP pur uniquement via `AllowInsecureHttp=true`, avec bandeau d'avertissement permanent dans l'UI et entrée d'audit au démarrage.
- `X-Forwarded-*` pris en compte **uniquement** depuis les adresses listées dans `TrustedProxies` ; liste vide par défaut.
- HSTS envoyé seulement en HTTPS et seulement si un certificat non auto-signé est configuré (éviter de bloquer un accès par IP).

### S19. Isolation entre tenants (ADR-0014)

- Chaque entité appartenant à un tenant porte `TenantId` et est couverte par un **filtre de requête global** EF Core. Aucune requête sans ce filtre, sauf dans un service de plateforme identifié, listé et couvert par un test.
- **Fermeture par défaut** : sans tenant résolu, tout accès aux données d'un tenant lève une exception.
- Le tenant est déduit de la session (claim posée à la connexion) ou du **certificat** de l'agent, jamais d'un paramètre de requête ou d'un champ de message.
- À l'enregistrement, `TenantId` est imposé par le serveur ; une entité d'un autre tenant ou un changement de `TenantId` est refusé.
- Les secrets sont chiffrés avec une sous-clé Data Protection propre au tenant (purpose incluant le `TenantId`).
- Un jeton d'enrôlement appartient à un tenant ; l'agent enrôlé en hérite et ne peut jamais en changer.
- Tests d'isolation obligatoires : un utilisateur ou un agent d'un tenant ne lit, ne modifie ni ne référence aucune donnée d'un autre tenant.
- **Services de plateforme autorisés à ignorer les filtres** (liste exhaustive, à tenir à jour, revue en 10c-3) : `PlatformUserDirectory` (`ResolveTenantByUserNameAsync`, `ResolveTenantByUserIdAsync`, `ResolveTenantByActivationTokenHashAsync`, `AnyUserAsync`) et `PlatformAgentDirectory` (`ResolveTenantByEnrollmentTokenHashAsync`, `ResolveActiveAgentByCertificateAsync`). Ils ne renvoient que des identifiants (tenant, agent) ou un booléen, jamais une entité. Usages : recherche du tenant du compte à la connexion (avant toute session), recherche du tenant du compte nommé par le cookie de l'étape mot de passe pour le second facteur, recherche du tenant d'un lien d'activation (10c-2) et d'un jeton d'enrôlement, identification de l'agent actif par l'empreinte de son certificat sur le canal mTLS, et test « un compte existe » du jeton de setup. Toute autre requête s'exécute dans un tenant résolu. Couvert par `TenantIsolationTests` et `LoginTests`.
- **Exception du callback OAuth** : `GET /api/v1/destinations/oauth/callback` n'a pas de session ; le tenant vient du `state`, un jeton signé par le serveur à partir de la session au démarrage du flux (ADR-0016). Le scope n'entre dans ce tenant qu'après validation du `state` ; un `state` forgé, expiré, rejoué ou visant la destination d'un autre tenant ne donne accès à rien (test d'intégration).
- **Sources du tenant en v1** : claim `tenant_id` du cookie de session, posée par `TenantClaimsPrincipalFactory` et conservée par la revalidation du security stamp ; compte trouvé à la connexion ; tenant par défaut pour l'assistant de premier démarrage. Une session sans claim est refusée. Le tenant d'un scope ne peut pas changer une fois posé.
### S20. Export et import de la configuration (F45, ADR-0017)

- Le fichier est chiffré en AES-256-GCM avec une clé dérivée de la phrase de passe par Argon2id (64 Mio, 3 itérations, 4 voies) ; l'en-tête entier est authentifié. Coût borné à la lecture, 16 Mio de fichier et 64 Mio décompressés au plus.
- Phrase de passe de 12 caractères au moins, jamais stockée, journalisée ni renvoyée ; une mauvaise phrase de passe et un fichier altéré donnent la même erreur.
- Exporter avec secrets et importer exigent un administrateur et son code TOTP du moment (un mauvais code compte pour le verrouillage) ; réponses `Cache-Control: no-store`.
- Exclus du fichier : CA et certificats, comptes utilisateurs, agents, historique, protection contre la suppression (S15). Sans secrets, aucun identifiant OAuth, token, mot de passe ni URL de canal.
- L'import valide chaque élément par les règles de son API (racines et hooks de l'agent, S4) et s'applique en une transaction, sans conflit et seulement si la configuration n'a pas changé depuis l'aperçu. Une règle dont un filtre ne se résout pas est ignorée plutôt qu'élargie. Tout se fait dans le tenant de la session (S19), avec de nouveaux identifiants.

## Checklist de revue sécurité (à appliquer à chaque phase)

- [ ] Aucun nouveau chemin d'exécution de commande déclenchable par le serveur.
- [ ] Tout nouvel endpoint REST a une politique d'autorisation explicite et un test qui vérifie le refus en anonyme et en `Viewer` si mutant (automatique depuis 10c-3 : `AuthorizationPolicyTests` couvre chaque endpoint ; une lecture réservée aux administrateurs s'ajoute à `AdminOnlyReads`).
- [ ] Toute nouvelle commande agent valide ses entrées et est couverte par un test de rejet.
- [ ] Aucun secret dans les logs, les exceptions, les réponses API ou le dépôt.
- [ ] Les actions sensibles ajoutées sont auditées.
- [ ] Tout sous-processus est lancé sans shell, avec `ArgumentList`, et un environnement construit explicitement.
- [ ] Aucun texte de marque ni texte visible en dur (règles marque blanche).
- [ ] Toute nouvelle entité d'un tenant porte `TenantId`, est filtrée globalement et couverte par un test d'isolation (S19).
