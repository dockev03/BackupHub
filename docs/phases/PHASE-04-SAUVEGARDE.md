# Phase 04 : Destinations Google Drive et sauvegarde manuelle

## Objectif

Configurer une destination Google Drive, créer un job, le lancer manuellement depuis l'UI et voir le résultat. La sauvegarde doit être restaurable avec `restic` seul.

## Périmètre

### Destination Google Drive
- Prérequis utilisateur (documenté dans l'UI et ici) : créer un projet Google Cloud, activer l'API Drive, créer un **client OAuth « Application Web »** avec l'URI de redirection `https://<domaine-ui>/api/v1/destinations/oauth/callback`.
- Flux OAuth intégré : l'UI saisit `client_id`/`client_secret`, le serveur redirige vers le consentement Google (paramètre `state` signé, `access_type=offline`, `prompt=consent`), reçoit le code sur le callback, l'échange contre un token et le stocke **au format attendu par rclone** (`access_token`, `token_type`, `refresh_token`, `expiry`), chiffré.
- Repli : coller la sortie de `rclone authorize "drive" "<client_id>" "<client_secret>"` (exécuté sur le poste de l'administrateur). **Mode par défaut quand l'UI est accédée par une adresse IP ou en HTTP** : Google refuse ces URL de redirection. L'UI détecte le cas et guide pas à pas (client OAuth de type « Application de bureau » dans ce cas).
- **Portée** : viser `drive.file` (rclone ne voit que les fichiers qu'il a créés, ce qui suffit pour nos dépôts). Valider le fonctionnement avec Restic ; à défaut, `drive` et le documenter dans un ADR.
- Bouton « Tester » : demande à un agent en ligne choisi d'exécuter un `rclone lsd` sur le dossier racine (commande fermée `TestDestination` à ajouter au protocole), résultat affiché.

### Dépôts et secrets
- Création paresseuse d'un `Repository` (agent + destination) au premier job : mot de passe aléatoire fort (≥ 32 octets, encodé), chiffré.
- Affichage unique du mot de passe à la création + action « Révéler » (ré-saisie TOTP, auditée).
- `GetJobSecrets` : vérifie que le job appartient à l'agent du certificat, renvoie `RESTIC_PASSWORD` et les variables `RCLONE_CONFIG_BHGDRIVE_*` (`TYPE=drive`, `CLIENT_ID`, `CLIENT_SECRET`, `SCOPE`, `TOKEN`), et le dépôt `rclone:bhgdrive:<RootFolder>/<agentId>`.
- Vérifier et documenter le comportement de rafraîchissement du token par rclone quand la configuration vient de variables d'environnement (le refresh token suffit à chaque exécution ; rien ne doit être réécrit sur disque).

### Agent : exécuteur
- Sous-processus `restic` avec environnement minimal construit explicitement (pas d'héritage de l'environnement complet du service), secrets uniquement en variables d'environnement.
- Séquence : `restic snapshots` (détection dépôt) -> `restic init` si absent -> `restic backup --json --tag bh-job:<jobId> <sources> --exclude ...` (Windows : `--use-fs-snapshot`).
- Parsing des messages JSON `status` (progression, throttlé à 1 événement/seconde vers le serveur) et `summary`.
- Annulation (`CancelRun`) : arrêt propre du processus (signal puis kill après délai).
- File d'exécution : un run à la fois, `ERROR_BUSY` si un run manuel arrive pendant un autre.
- Vérification locale que chaque source est dans les racines autorisées avant exécution.
- **Limitation de bande passante** (F12) : limite par job (`--limit-upload`), avec plages horaires optionnelles (ex. 2 Mio/s de 8 h à 19 h, illimité la nuit) et masque de jours (jours ouvrés, week-end, jours choisis) ; la limite applicable est calculée au démarrage du run.

### Serveur et front
- CRUD jobs (`/api/v1/jobs`), validation : sources dans `AllowedRoots`, destination existante.
- `POST /api/v1/jobs/{id}/run` -> `RunJobNow` ; `POST /api/v1/runs/{id}/cancel`.
- Stockage des `JobRun` depuis les `JobEvent` (idempotent).
- Assistant de premier démarrage : ajout de l'étape « première destination » (W06).
- UI : pages Destinations (création guidée, test), Jobs (liste, éditeur sans planification, bouton « Exécuter maintenant »), Exécutions (liste + détail), progression temps réel.

## Découpage en sous-étapes

| Sous-étape | Contenu |
|---|---|
| 04a-1 | Entité `Destination` et CRUD, secrets chiffrés, OAuth Google intégré, repli `rclone authorize` |
| 04a-2 | `TestDestination` (contrat, RPC `GetDestinationSecrets`, lanceur de sous-processus de l'agent, endpoint de test) |
| 04a-3 | Front : page Destinations, étape « première destination » de l'assistant |
| 04b | `BackupJob` et CRUD (sans planification), `Repository` et mot de passe Restic, `GetJobSecrets` |
| 04c-1 | Exécuteur restic de l'agent : secrets, contrôle des sources, séquence restic, lecture de la sortie JSON |
| 04c-2 | Contrat `RunJobNow`/`CancelRun`/`JobEvent`, file à un run, progression limitée à 1/s, annulation |
| 04d-1 | `RunJobNow` et `CancelRun` côté serveur (API auditée), stockage idempotent des `JobRun`, état `Lost` |
| 04d-2 | Bande passante (F12), API de lecture des runs |
| 04e | Front : Jobs et Exécutions, `docs/RESTORE-MANUAL.md`, tag `v0.4.0` |

Décisions du découpage :

- Les secrets d'une destination ne transitent jamais par le flux serveur -> agent (SECURITY S5) : `TestDestination` ne porte que l'identifiant de la destination, l'agent appelle ensuite `GetDestinationSecrets` (04a-2).
- Le callback OAuth est anonyme et authentifié par le seul `state` (ADR-0016).
- `RunJobNow` embarque une `JobDefinition` complète ; `SyncSchedule` reste en phase 05.
- 04d est redécoupée en 04d-1 et 04d-2 (règle des 3 fonctionnalités : F12 touche le domaine, l'API, le contrat et l'agent) ; l'API de lecture des runs (`GET /api/v1/runs`, `GET /api/v1/runs/{id}`) va en 04d-2.
- 04c est redécoupée en 04c-1 et 04c-2 (règle des 3 fonctionnalités ; le serveur ferme aujourd'hui le flux sur un message inconnu, donc aucun `JobEvent` n'est envoyé avant 04c-2).
- Les critères qui exigent un vrai Google Drive (test réussi, sauvegarde Linux et Windows, déduplication, débit à plus ou moins 10 %) sont couverts en CI par de faux `rclone` et `restic`, puis **validés à la main** par le propriétaire de l'instance.

### Notes de la sous-étape 4a-1

- **Création en deux temps** : `POST /api/v1/destinations` crée la destination `Pending` avec ses identifiants OAuth ; elle devient `Connected` quand un token est enregistré, par le flux OAuth intégré ou par collage de la sortie de `rclone authorize`. Le même chemin sert à ré-autoriser une destination existante.
- **Secrets** : `{clientId, clientSecret, token}` sont chiffrés ensemble par `ITenantDataProtector` (purpose `destination-config`) ; aucune API ne renvoie le secret client ni le token.
- **Flux intégré disponible** si `PublicUrl` est en HTTPS avec un nom DNS (ou `localhost`) ; sinon `GET /api/v1/destinations/oauth/availability` donne la raison (`public_url_missing`, `not_https`, `host_is_ip`) et le repli devient le mode par défaut de l'UI.
- **Portée** : `drive.file` par défaut (`BackupHub:Destinations:Google:Scope`). Sa validité avec Restic se vérifie avec un vrai Drive (04b et suivantes) ; à défaut, `drive` et un ADR.
- **API** : `/api/v1/destinations` (liste et détail ouverts aux lecteurs, écritures réservées aux administrateurs, un autre tenant ne voit rien : 404), `GET /oauth/availability`, `POST /{id}/oauth/start`, `GET /oauth/callback` (anonyme, limité en débit, authentifié par le `state`, ADR-0016), `PUT /{id}/token` (repli). Codes d'erreur stables : `name_taken` (409), `oauth_unavailable` (409, avec `reason`), et pour le retour OAuth `ok`, `state_invalid`, `denied`, `exchange_failed`, `no_refresh_token`.
- **Hors périmètre de 04a-1** : le refus de supprimer une destination utilisée par un job (04b, quand les jobs existent), le bouton « Tester » (04a-2) et la page front (04a-3).
- **Reste à valider à la main** (Google réel, impossible en CI) : le critère « Destination Google Drive créée via le flux OAuth intégré » ; la CI couvre le flux avec un faux Google.

### Notes de la sous-étape 4a-2

- **Contrat** : `TestDestination { destination_id }` (champ 9 de `ServerMessage`), `Ack` (champ 5 du résultat), statut `ERROR_DESTINATION` (9), RPC unaire `GetDestinationSecrets { destination_id, correlation_id }`. Détail et codes HTTP : `PROTOCOL.md`, « Test d'une destination ».
- **Secrets** : accordés une fois, seulement pendant l'attente du test envoyé à cet agent pour cette destination (`IAgentSecretGrants`, porté par la requête en attente dans `ConnectedAgents`). Lecture côté serveur par `IDestinationSecrets` (configuration déchiffrée, jamais renvoyée par une API) ; correspondance destination -> rclone dans le seul adaptateur `RcloneRemotes`.
- **Commande** : `rclone lsd bhgdrive:` sur la **racine du Drive** (décision 04a-2) : valide le client, le token, l'API Drive et le réseau sans rien écrire. Le dossier racine n'existe pas avant la première sauvegarde (et `drive.file` ne montre que ce que rclone a créé) : il sera créé par `restic init` (04b/04c).
- **Portée** : rclone attend `drive.file` et ajoute lui-même `https://www.googleapis.com/auth/` ; l'adaptateur retire ce préfixe de la portée OAuth stockée.
- **Lanceur de sous-processus** (`src/BackupHub.Agent/Processes/ChildProcessRunner`) : sans shell, environnement vide au départ, sorties bornées, arbre tué au timeout ; premier usage pour rclone, réutilisé par restic en 04c. Proxys et certificats du service transmis à rclone (décision 04a-2).
- **Message d'échec** : dernière ligne de la sortie d'erreur de rclone, secrets masqués, 512 caractères au plus (décision 04a-2).
- **Timeouts** : rclone tué après 45 s par l'agent ; le serveur attend `DestinationTestTimeout` (60 s).
- **Tests** : faux rclone en script shell (Linux) dans les tests de l'agent et le test bout en bout avec le vrai agent (`AgentConnectionTests`) ; sous Windows, ces tests sont ignorés.
- **Reste à valider à la main** : test d'une destination Google Drive réelle depuis un agent Linux et un agent Windows (critère 1, avec l'OAuth réel de 4a-1).

### Notes de la sous-étape 4a-3

- **Page** `/destinations` (`src/web/src/destinations`) : une carte par destination (nom, statut `Connectée` ou `À autoriser`, dossier racine, ID client, ancienneté), actions réservées aux administrateurs : Tester (destination connectée seulement), Autoriser ou Ré-autoriser, Renommer (nom et dossier racine), Supprimer avec confirmation. Un lecteur voit la liste sans action.
- **Création guidée** (`CreateDestinationFlow`, partagé avec l'assistant) : étape 1, nom, dossier racine et client OAuth (la destination est créée `Pending`) ; étape 2, autorisation (`AuthorizeStep`). Le flux intégré (`POST /{id}/oauth/start` puis redirection du navigateur) est le mode par défaut quand `oauth/availability` répond `available` ; sinon la raison (`public_url_missing`, `not_https`, `host_is_ip`) est expliquée et le repli est le mode par défaut : commande `rclone authorize "drive" "<ID client>" "<client_secret>"` (le secret n'est jamais réaffiché, un marqueur le remplace), puis collage de la sortie vers `PUT /{id}/token`. Quand les deux modes sont possibles, un lien permet de passer de l'un à l'autre. « Autoriser plus tard » laisse la destination `Pending`.
- **Retour OAuth** : `/destinations?oauth=<code>&id=` affiche une bannière (`ok` ou un des codes d'erreur, tout code inconnu donnant un texte générique) puis nettoie l'adresse.
- **Test** : liste des agents `Online` (`GET /api/v1/agents?status=online`), premier agent présélectionné, résultat expliqué à partir du seul champ `code` de l'API (jamais du titre anglais du serveur) : `ok` (avec la durée), `destination_error` (dernière ligne de rclone, masquée par l'agent, affichée comme une donnée), `agent_offline`, `agent_busy`, `agent_timeout`, `agent_error` (avec le texte de l'agent, lu dans l'extension `message` du problème : `ApiError.detail`), `agent_not_found`, `destination_not_connected`, `destination_not_found`. Un code inconnu donne un texte générique.
- **Assistant W06** : étape `destination` après `brand` (facultative, « Passer cette étape »). Pas de test dans l'assistant (aucun agent enrôlé à ce stade). Le callback OAuth redirige toujours vers `/destinations` : la progression de l'assistant est effacée avant la redirection vers Google, la page Destinations prend le relais. Le bouton de l'étape marque devient « Enregistrer et continuer ».
- **Suppression** : le serveur ne refuse pas encore de supprimer une destination utilisée par un job (04b) ; l'interface ne fait que confirmer et avertit que les jobs concernés ne pourront plus s'exécuter.
- **Aucune dépendance ajoutée** (pas de react-hook-form ni de zod : formulaires à état local, comme le reste du front). Les erreurs de validation du serveur (en anglais) ne sont jamais affichées : l'interface valide les mêmes bornes (nom 64, dossier 128, identifiants 256 sans espace) et affiche ses propres textes.
- **Tests** : Vitest (page, création des deux modes, trois raisons d'indisponibilité, erreurs, ré-autorisation, renommage, suppression, test et chaque code, retour OAuth, étape de l'assistant) ; E2E : création par collage d'un token, renommage, test avec un vrai agent (sans rclone : `agent_error`), suppression, audit.
- **Reste à valider à la main** : OAuth intégré avec un vrai Google et test d'un vrai Drive depuis Linux et Windows (critère 1).

### Notes de la sous-étape 4b

- **Job** (`BackupJob`) : nom (1 à 64 caractères, unique par agent sans tenir compte de la casse), actif ou non, 1 à 64 sources, 0 à 128 exclusions (motifs restic de 1 à 1024 caractères), révision incrémentée à chaque modification. `Cron`, fuseau, rétention et hooks arrivent en phase 05 (décision 04b). **L'agent et la destination d'un job ne changent pas** après création : une autre cible est un autre job (décision 04b).
- **Sources** (`JobSourceRules`) : chemins canoniques (absolus, sans `.`, `..`, segment vide ni séparateur final sauf la racine d'un volume) ; sous Windows, lecteur local seulement (ni UNC, ni `\\?\`, ni `\\.\`, ni `:`, `*`, `?`, `"`, `<`, `>`, `|`, `/` dans un segment, ni segment terminé par un point ou une espace), comparaison sans casse. Chaque source doit être une racine déclarée par l'agent ou se trouver sous l'une d'elles, **segment par segment** (`/srv2` n'est pas sous `/srv`). Contrôle lexical côté serveur ; l'agent refera le contrôle avec les liens résolus avant d'exécuter (04c).
- **API** `/api/v1/jobs` : liste (filtre `agentId`) et détail ouverts aux lecteurs, `POST`, `PUT /{id}`, `DELETE /{id}` réservés aux administrateurs ; un autre tenant ne voit rien (404) et ne peut référencer ni l'agent ni la destination d'un autre tenant. Codes stables : `name_taken` (409), `agent_not_found` (404), `agent_revoked` (409), `destination_not_found` (404), `destination_not_connected` (409), `source_outside_roots` (400, avec la liste `sources` refusée). Suppression d'un job : le dépôt et les sauvegardes restent.
- **Dépôt** (`Repository`) : créé dans la même transaction que le premier job d'un couple (agent, destination), chemin `<RootFolder>/<agentId>` **figé** ; mot de passe de 32 octets aléatoires en base64url (43 caractères), chiffré par `ITenantDataProtector` (purpose `repository-password`). Création concurrente : l'index unique (agent, destination) départage, le perdant réutilise le dépôt du gagnant.
- **Affichage unique** : la réponse `201` de `POST /api/v1/jobs` porte `repository: { id, path, password }` seulement quand ce job a créé le dépôt (sinon `null`), avec `Cache-Control: no-store`.
- **Révélation** : `GET /api/v1/repositories` (lecteurs, jamais le mot de passe, `passwordRevealedAt` visible) ; `POST /api/v1/repositories/{id}/reveal { code }` (administrateurs, limité en débit) exige le code TOTP courant de l'utilisateur. Un code faux compte comme un échec de connexion (verrouillage Identity, S1) : `invalid_code` (400), compte verrouillé `locked_out` (403), clés perdues `password_unreadable` (409). Chaque tentative est auditée (`RepositoryPasswordRevealed`, succès ou échec avec `reason`), réponse en `no-store`.
- **Destination protégée** (reporté depuis 04a-1) : suppression refusée tant qu'un job l'utilise (`destination_in_use`, 409) ou qu'un dépôt y vit (`destination_has_repositories`, 409, décision 04b : rien n'est supprimé sans action explicite) ; changer le dossier racine d'une destination qui porte un dépôt est refusé de même (le renommage reste possible).
- **`GetJobSecrets`** : voir `PROTOCOL.md`, « Secrets ». Accordé pour un job de l'agent du certificat, **sans demande en attente** (les runs planifiés de la phase 05 partent de l'agent seul, décision 04b) ; le client côté agent arrive avec l'exécuteur (04c).
- **Tests** : domaine (`JobSourceRulesTests`, `BackupJobTests`, `RepositoryTests`) ; intégration (`JobTests`, `RepositoryRevealTests`, `JobSecretsTests`) : autorisations, validations, dépôt unique par couple, protection de la destination, verrouillage, isolation entre tenants, aucun secret dans les logs ni l'audit.
- **Reste à faire** : contrôle des sources côté agent (fait en 4c-1) ; désactiver les jobs d'un agent révoqué (règle de `DATA-MODEL.md`, avec la planification en phase 05) ; validité de `drive.file` avec Restic sur un vrai Drive (04c ou plus tard, à la main).

### Notes de la sous-étape 4c-1

- **Exécuteur** (`src/BackupHub.Agent/Jobs/BackupExecutor`) : reçoit une `BackupRequest` (job, run, sources, exclusions ; construite depuis `RunJobNow` en 04c-2) et rend un `BackupOutcome` (réussi ou non, cause, résumé restic, message sans secret). Ordre : requête bornée (1 à 64 sources, 0 à 128 exclusions de 1 à 1024 caractères sans caractère de contrôle), **sources contrôlées avant tout appel au serveur**, présence de restic et rclone, `GetJobSecrets`, puis restic.
- **Sources** (`PathGuard.ResolveSource`) : mêmes règles que le navigateur (chemin canonique, sous une racine écrit tel quel **et** une fois les liens et jonctions résolus, non exclu), fichier ou dossier, existant. Une source refusée arrête le run avant que le moindre secret soit demandé ; le message cite la source (donnée du serveur, pas un secret). Les exclusions de navigation ne sont **pas** ajoutées à l'intérieur d'une source (décision 04c : une sauvegarde de `/etc` ou `/home` doit permettre de tout restaurer) ; une source elle-même exclue est refusée, le dossier de données de l'agent compris.
- **Secrets** (`JobSecrets`) : la réponse de `GetJobSecrets` est utilisée entière ou pas du tout : mot de passe de 1 à 1024 caractères, variables `RCLONE_CONFIG_<NOM>_*` du seul remote du dépôt (mêmes règles que `GetDestinationSecrets`), dépôt `rclone:<nom>:<chemin>` dont le chemin ne commence pas par `-`.
- **Séquence** : `restic -r <dépôt> -o rclone.program=<rclone> --json` puis `snapshots --latest 1` ; code 10 (dépôt absent) -> `init` ; puis `backup --tag bh-job:<jobId> --exclude=<données de l'agent> --exclude=<motif>... [--use-fs-snapshot sous Windows] -- <sources>`. Chaque exclusion est passée sous la forme `--exclude=valeur` et les sources après `--` : aucune valeur du serveur ne peut devenir une option. `snapshots` et `init` sont limités à 10 min ; `backup` n'a pas de limite (décision 04c : seule l'annulation l'arrête).
- **Environnement de restic** (construit de zéro) : celui de rclone en 04a-2 (variables du remote, `TMPDIR`/`TEMP`/`TMP`, proxys et certificats, `SystemRoot`/`windir` sous Windows), plus `RESTIC_PASSWORD`, `RESTIC_CACHE_DIR=<données>/cache/restic`, `RESTIC_PROGRESS_FPS=1`, `RCLONE_CONFIG` vers le périphérique nul (rclone lancé par restic garde sa configuration en mémoire) et `RCLONE_CACHE_DIR`. Ni `PATH` ni `HOME` : le chemin de rclone est donné à restic par `-o rclone.program`.
- **Résultat** : code 0 avec `summary` -> réussi ; code 3 (fichiers illisibles) -> **réussi avec avertissement** et nombre de fichiers illisibles (décision 04c, `JobRun` n'a pas d'état partiel) ; code 12 -> « mot de passe du dépôt erroné », code 11 -> dépôt verrouillé ; sinon dernière ligne de la sortie d'erreur, mot de passe et secrets rclone masqués, 512 caractères au plus. Un code 0 sans `summary` est un échec.
- **Sortie JSON** (`ResticOutput`) : seules les lignes `status` (avancement, fichiers et octets, erreurs, temps écoulé et restant) et `summary` (snapshot, fichiers nouveaux, modifiés, inchangés, données ajoutées, totaux, durée) sont lues ; toute autre ligne est ignorée, les noms de fichiers (`current_files`) ne sont pas gardés. Le lanceur (`ChildProcessRunner`) transmet la sortie standard ligne par ligne (64 Kio au plus par ligne).
- **Tests** : faux restic en script shell (`BackupExecutorTests`, ignorés sous Windows sauf les refus) : premier run avec `init`, dépôt existant, secrets absents des arguments et des logs, environnement fermé, progression, code 3, mot de passe erroné, verrou, `init` en échec, erreurs masquées, exclusions commençant par `-`, sources hors racine, lien sortant, absente, `..`, relative, préfixe de racine, dossier de données, lien restant dans les racines accepté, outils absents, secrets refusés ou piégés, annulation. `JobSecretsTests`, `ResticOutputTests` (lignes de restic 0.20).
- **Reste à faire en 04c-2** : contrat du flux, file d'un run, `JobEvent` limités à 1/s, annulation par signal puis kill (fait en 4c-2). **À valider à la main** : une sauvegarde réelle vers Google Drive avec `drive.file` (Linux et Windows, VSS).

### Notes de la sous-étape 4c-2

- **Contrat** (`agent_gateway.proto`, voir `PROTOCOL.md`, « Runs ») : `RunJobNow { JobDefinition }` et `CancelRun { run_id }` côté serveur, `RunAccepted { run_id }` en réponse, `JobEvent` (avec `ProgressInfo`, `RunSummary`, `JobEventType`, `RunTrigger`) côté agent. `JobDefinition` ne porte que ce que 04c utilise (`job_id`, `name`, `enabled`, `sources`, `excludes`, `destination_id`) ; planning, rétention, hooks et tags arrivent en phase 05 avec leurs numéros de champ réservés. `BrowsingContractTests` vérifie le jeu fermé de commandes, l'absence de secret et de commande dans `RunJobNow` et l'absence de nom de fichier dans la progression.
- **Un run à la fois** (`src/BackupHub.Agent/Jobs/RunCoordinator`) : sans file d'attente (décision 04c), `ERROR_BUSY` pendant un run ; `run_id` en UUID v7 ; le run vit hors du flux (il continue pendant une reconnexion) et ne prend pas de place dans les 4 requêtes simultanées du `CommandDispatcher`. `Heartbeat.running_run_id` le signale. L'arrêt du service l'annule (service hébergé arrêté avant la connexion).
- **Événements** (`JobEvents`, `ProgressThrottle`, `JobEventOutbox`) : `STARTED`, `PROGRESS` limité à 1 par seconde (les autres sont abandonnés), puis `SUCCEEDED` (résumé, avertissement du code 3), `FAILED` (message déjà masqué par l'exécuteur ; une erreur inattendue donne « The run failed on the agent. ») ou `CANCELLED`. File en mémoire écrite par une tâche dédiée sur le flux courant ; hors connexion, `STARTED` et l'événement final attendent (64 au plus), la progression est abandonnée (décision 04c, persistance en phase 05).
- **Annulation** (`ChildProcessRunner`, option `GracefulStop`) : sous Linux et macOS, `SIGINT` à restic seul (appel direct à `kill()` de la libc, aucun paquet ; restic arrête rclone et libère son verrou), puis kill de l'arbre après 10 s (`BackupExecutor.StopGracePeriod`) ; sous Windows, kill immédiat. Un timeout (`snapshots`, `init`) tue toujours aussitôt.
- **Serveur** : `job_event` accepté sans fermer le flux et journalisé (run, job, type, jamais le message d'erreur) ; un événement illisible est ignoré en `Warning`. Aucun stockage avant 04d, et le serveur n'envoie pas encore `RunJobNow`.
- **Tests** : `RunCoordinatorTests` (faux restic : séquence STARTED -> PROGRESS -> SUCCEEDED, `ERROR_BUSY`, `CancelRun` par `SIGINT` puis CANCELLED, restic qui ignore `SIGINT` tué après le délai, arrêt de l'agent, secrets refusés, source hors racine sans appel de secrets, refus `ERROR_INVALID`/`ERROR_DISABLED`), `JobEventsTests` (file hors connexion, remplacement de la progression, écriture échouée, limite, limiteur 1/s sur une horloge manuelle, résumé), `ChildProcessRunnerTests` (signal puis sortie propre, kill après le délai, timeout immédiat), `AgentGatewayTests.Connect_JobEvents_AreLogged_AndNeverCloseTheStream`.
- **Reste à faire en 04d** : envoi de `RunJobNow` et `CancelRun` par le serveur (API et UI), stockage idempotent des `JobRun`, état `Lost` (à partir de `running_run_id`), bande passante (F12).

### Notes de la sous-étape 4d-1

- **Envoi** (`ConnectedAgents.RunJobNowAsync`/`CancelRunAsync`, `AgentCommandMapping`) : `RunJobNow` porte la `JobDefinition` construite depuis le job (champs 1 à 5 et 11, jamais un secret), `CancelRun` le `run_id`. Réponses attendues : `RunAccepted` (GUID non nul) ou `Ack` ; toute autre forme fait échouer la requête en 502, le flux reste ouvert. Timeout `CommandTimeout` (l'agent répond dès le démarrage).
- **API** (`src/BackupHub.Server/Jobs/RunEndpoints`) : `POST /api/v1/jobs/{id}/run` (202 et `runId`, 409 `job_disabled`/`run_in_progress`/`agent_offline`) et `POST /api/v1/runs/{id}/cancel` (202, 409 `run_not_running`), administrateurs, auditées (`RunStarted`, `RunCancelRequested`) dès que la requête atteint le flux. Le run est créé dès `RunAccepted`, avant son `STARTED`.
- **Stockage** (`Domain/Jobs/JobRun`, `Infrastructure/Jobs/EfJobRuns`, migration `AddJobRuns`) : transitions idempotentes du domaine (fin appliquée une fois, run créé terminé si son début manque, `Lost` repris par une nouvelle tardive) ; course `RunAccepted`/`STARTED` réglée par la clé primaire ; pas de clé étrangère vers le job (historique gardé) ; `PROGRESS` non stocké (relais temps réel en 04e). Le gateway vérifie que le job appartient à l'agent du certificat et qu'un run connu a le même job et le même agent.
- **`Lost`** (`LostRunSweeper`, `RunsOptions`) : `LastSeenAt` mis à jour par les événements et par `Heartbeat.running_run_id` ; balayage toutes les minutes, tenant par tenant (aucun contournement du filtre), en une instruction `UPDATE` qui ne touche que les runs encore `Running` ; `BackupHub:Runs:LostAfter` 10 min par défaut (2 min à 24 h, validé au démarrage).
- **Ajout** : `Repository.InitializedAt`, daté par le premier `SUCCEEDED` dont le résumé porte `repository_initialized` (annoncé pour 04d dans `DATA-MODEL.md`), exposé dans `RepositoryDto`.
- **Tests** : `JobRunTests` et `RepositoryTests` (domaine), `RunTests` (envoi de la définition sans secret, refus avant envoi, codes de l'agent, annulation, événements rejoués, run connu par sa fin, événements d'un autre agent, d'un autre tenant ou d'un autre job ignorés sans fermer le flux, `Lost` puis reprise par heartbeat et fin tardive, `RunAccepted` et `STARTED` concurrents), `StartupValidationTests.LostAfter_OutOfRange_PreventsStartup`.
- **Reste à faire en 04d-2** : F12 (limite par job, plages horaires, `--limit-upload` calculé au démarrage du run), `GET /api/v1/runs` et `GET /api/v1/runs/{id}`. **En 04e** : boutons « Exécuter maintenant » et « Annuler », progression en temps réel (relais des `PROGRESS`).

### Notes de la sous-étape 4d-2

- **Modèle** (`Domain/Jobs/BandwidthLimit`, `BackupJob.Bandwidth`, migration `AddJobBandwidthLimit`) : valeur sans table à part, colonne `jsonb` nullable du job (null = illimité), via `BandwidthLimitConverter`. Voir `DATA-MODEL.md` pour les règles (plages, minuit, jours, bornes). Un `PUT` sans `bandwidth` retire la limite (le `PUT` remplace tous les champs, comme `enabled`).
- **Décisions validées** : fuseau des plages = celui de la limite (`timeZone`, défaut `Europe/Paris`), évalué par l'agent ; masque de jours en plus des heures, avec les alias `weekdays` (lundi à vendredi), `weekend` et `everyday` en entrée, jours `mon` à `sun` en sortie (les libellés « jours ouvrés », « week-end »... sont ceux du front en 04e) ; lecture des runs ouverte à tout utilisateur connecté, `run`/`cancel` restent réservés aux administrateurs.
- **API** (`JobEndpoints`) : champ `bandwidth` à la création et à la modification, rendu dans `BackupJobDto` ; noms JSON `defaultKiBPerSecond`, `timeZone`, `windows[]` (`start`, `end`, `days`, `kiBPerSecond`). `RunJobNow` porte la limite (`JobDefinition.bandwidth`, champ 13 ; `AgentCommandMapping`). Les identifiants de champ 6 à 10 et 12 restent réservés à la phase 05.
- **Agent** (`Jobs/BandwidthPlan`, `RunCoordinator.TryStart`, `BackupExecutor.BackupArguments`) : limite calculée au démarrage du run avec l'horloge de l'agent, passée à `restic backup --limit-upload=<Kio/s>` seulement ; un run en cours n'est pas ajusté (limite figée à son démarrage, y compris s'il franchit la fin d'une plage). Journal : la limite appliquée (Information), un fuseau inconnu (Warning). Aucun paquet ajouté.
- **Lecture des runs** (`RunEndpoints`, `EfJobRuns.ListAsync`, `RunPageCursor`) : voir `PROTOCOL.md`. Curseur par clé (`StartedAt`, `Id`) encodé en base64url, un élément de plus lu que la page pour savoir s'il y en a une suivante ; tri et comparaison faits par PostgreSQL (ordre des `uuid` cohérent des deux côtés).
- **Tests** : `BandwidthLimitTests` et `BackupJobTests` (domaine : bornes, heures, jours, minuit, chevauchements, erreurs groupées), `BandwidthPlanTests` (agent : plage, jours, minuit samedi/dimanche/lundi, fuseau, changement d'heure, fuseau inconnu, valeurs absurdes), `BackupExecutorTests` et `RunCoordinatorTests` (l'option arrive à `backup` seulement), `BrowsingContractTests` (le contrat ne porte que des nombres et le fuseau), `BandwidthTests` (serveur : création, remplacement, retrait, refus, `RunJobNow` porte la limite), `RunReadTests` (serveur : filtres, tri, pagination sur des runs de même `StartedAt`, taille de page, curseur invalide, isolation entre tenants, accès).
- **Fuseaux IANA sous Windows** (découvert par la CI Windows de la PR) : le mode `InvariantGlobalization` du dépôt ne résout pas `Europe/Paris` sous Windows (les plages auraient été ignorées par un agent Windows). Il est désactivé **seulement** pour l'agent publié pour Windows (`BackupHub.Agent.csproj`, RID `win-*`) et pour les projets `BackupHub.Domain.Tests` et `BackupHub.Agent.Tests` quand ils tournent sous Windows ; le reste du dépôt (serveur, Linux, macOS) reste en mode invariant, sans `libicu` à installer (un réglage global avait fait apparaître sur le serveur les règles d'analyse CA1304 et CA1311, hors périmètre). L'agent Windows utilise l'ICU du système (fourni par Windows 11), sans paquet ajouté. Vérifié ici : `System.Globalization.Invariant` vaut `false` dans le `runtimeconfig` de `win-x64`, `true` pour `linux-*`, et les trois projets compilent avec ICU actif. **À valider à la main sur un poste Windows 11 réel** (un job avec une plage, démarrage d'un run, `--limit-upload` attendu dans les arguments de restic).
- **Critère « ±10 % »** : la CI vérifie que l'option arrive à restic (faux restic) ; la **mesure de débit réelle sur Drive** reste à valider à la main par le propriétaire (par exemple 1 Mio/s sur un envoi de 200 Mio, durée entre 180 s et 220 s).
- **Reste à faire en 04e** : éditeur de limite dans le front (plages, jours, libellés), pages Jobs et Exécutions (liste paginée de `GET /api/v1/runs`), boutons « Exécuter maintenant » et « Annuler », progression en temps réel.

## Critères d'acceptation

- [ ] Destination Google Drive créée via le flux OAuth intégré, test réussi.
- [ ] Sauvegarde manuelle d'un dossier réussie depuis un agent Linux et un agent Windows.
- [ ] Deuxième exécution sans changement : `DataAddedBytes` proche de zéro (déduplication).
- [ ] Le dépôt est restaurable **sans BackupHub** avec `restic` + `rclone` + le mot de passe révélé (procédure écrite dans `docs/RESTORE-MANUAL.md`).
- [ ] Aucun secret visible dans `ps`, dans les logs agent ou serveur, ni sur le disque de l'agent en dehors du cache prévu (phase 05).
- [ ] Annulation d'un run en cours fonctionnelle (agent : 04c-2, `RunCoordinatorTests` ; serveur : 04d-1, `RunTests.Cancel_SendsCancelRun_ForARunningRunOnly` ; reste le bouton de l'UI en 04e et une vérification de bout en bout).
- [x] Un job dont une source sort des racines autorisées est refusé côté serveur et côté agent (serveur : 04b, `JobTests` ; agent : 04c-1, `BackupExecutorTests`).
- [ ] Une limite de bande passante est respectée à ±10 % sur un envoi de test (option transmise à restic : 04d-2, `BackupExecutorTests`, `RunCoordinatorTests` ; reste la mesure de débit sur un vrai Drive, à la main).
- [ ] Aucune logique spécifique Google Drive en dehors de l'adaptateur de destination (prépare F10).
