# Client Windows

Sous Windows 11, BackupHub s'installe via un **MSI** qui contient deux éléments :

| Élément | Rôle | Contexte d'exécution |
|---|---|---|
| **Service agent** | Identique à l'agent Linux : connexion au serveur, sauvegardes, navigation | Service Windows, `LocalSystem` |
| **Client de barre des tâches** | Affiche l'état, notifie, raccourcis | Session de l'utilisateur connecté, droits standards |

Le client de barre des tâches est développé en **Avalonia** (MIT) et partagé avec le client de barre de menus macOS (voir `MACOS-CLIENT.md`, ADR-0010).

Le client de barre des tâches **ne parle jamais au serveur central**. Il dialogue uniquement avec le service agent local. Ainsi, aucun secret ni certificat n'est accessible depuis la session utilisateur.

## Fonctionnalités du client

- Icône dans la zone de notification, couleur selon l'état (jetons fixes du design system : `--success`, `--label-blue`, `--warning`, `--danger`, `--label-gray`, jamais l'accent de marque) et un pictogramme distinct par état (coche, arcs, point d'exclamation, croix, tiret) :
  - vert : connecté, dernières sauvegardes réussies ;
  - bleu animé : sauvegarde en cours (animation figée si Windows désactive les animations) ;
  - orange : avertissement (serveur injoignable, sauvegarde en retard de plus de 15 min) ;
  - rouge : dernière sauvegarde en échec ;
  - gris : service arrêté.
  - Priorité quand plusieurs états s'appliquent : gris, bleu, rouge, orange, vert.
- Infobulle : état, dernière sauvegarde réussie, prochaine sauvegarde.
- Menu contextuel :
  - fenêtre d'état (jobs de cette machine, dernier résultat, progression en cours) ;
  - « Sauvegarder maintenant » et « Arrêter la sauvegarde en cours » (si autorisés, voir plus bas) ;
  - « Ouvrir la console » (URL de l'UI centrale dans le navigateur) ;
  - « Ouvrir les journaux » (administrateurs uniquement, si `tray.logPath` est déclaré ; l'installeur ne le déclare pas) ;
  - à propos (version, marque).
- Notifications (toasts) en cas d'échec ou de reprise après échec : fenêtre du client en bas à droite, sans focus, qui disparaît seule (09b-2).
- Thème clair/sombre suivant Windows, textes FR/EN (langue de Windows par défaut, réglage manuel dans la fenêtre d'état, enregistré par utilisateur), marque issue du fichier de marque de construction (W04).

## Communication locale (named pipe)

- Pipe nommé dont le nom dérive du `serviceName` de la marque (`<serviceName>.ipc`, lu dans les métadonnées de l'assembly de l'agent).
- Seul le **service Windows** ouvre le pipe. Un agent lancé en console, ou sous Linux, n'en ouvre pas (macOS : socket Unix, phase 11).
- **ACL du pipe** : `SYSTEM` et `Administrateurs` en contrôle total ; `Utilisateurs authentifiés` en lecture/écriture ; toute ouverture de session réseau (SMB) est **refusée**. La première instance est créée en exclusivité : un autre processus ne peut pas prendre le nom.
- Protocole JSON versionné (`v` = 1), **une ligne par message**, défini dans `BackupHub.Agent.Ipc`. Une requête : `{"v":1,"type":"RunJobNow","jobId":"<guid>"}` ; une réponse : `{"v":1,"ok":true,...}` ou `{"v":1,"ok":false,"error":"<code>"}`. Taille d'une requête bornée à 16 Kio, d'une réponse à 1 Mio, 16 connexions au plus, 60 s d'inactivité, 8 abonnés au plus.

**Jeu fermé de cinq requêtes.** Aucune requête ne permet d'arrêter, de mettre en pause ou de quitter l'agent, de désactiver un job, de modifier la configuration, de lire un secret ou de naviguer dans les fichiers. Une requête hors de cette liste reçoit `UNKNOWN_REQUEST`, quel que soit l'appelant, administrateur compris. Un test de contrat fige la liste : en ajouter une est une décision explicite.

| Requête | Effet | Qui peut l'appeler |
|---|---|---|
| `GetStatus` | État de la connexion au serveur, adresse de la console web (champ `serverUrl` : `consoleUrl` d'`agent.json` si présente, sinon `BackupHub:PublicUrl` reçue dans le dernier `Welcome` ; jamais l'adresse du canal des agents ; absente, l'entrée « Ouvrir la console » est grisée), jobs de cette machine (dernier succès, dernier résultat, prochaine échéance), sauvegarde en cours et sa progression | Tout utilisateur local |
| `SubscribeEvents` | Après un acquittement, flux d'événements `Started`, `Progress`, `Succeeded`, `Failed`, `Cancelled` des sauvegardes (jamais de nom de fichier ni de message d'erreur) | Tout utilisateur local |
| `RunJobNow(jobId)` | Lance une sauvegarde d'un job planifié ici et actif | Selon `tray.allowRunNow` dans `agent.json` : `none`, `admins` (défaut), `everyone` |
| `CancelRun` | Arrête la **sauvegarde en cours** (restic reçoit `SIGINT`, comme une annulation du serveur). Une restauration ou une opération de maintenance n'est pas touchée | Comme `RunJobNow` |
| `GetLogPath` | Chemin du dossier de journaux, `tray.logPath` dans `agent.json` ; `NOT_AVAILABLE` s'il n'est pas déclaré | Administrateurs |

Codes d'erreur : `UNSUPPORTED_VERSION`, `UNKNOWN_REQUEST`, `INVALID_REQUEST`, `FORBIDDEN`, `NOT_FOUND` (job inconnu ou désactivé), `BUSY` (une opération est déjà en cours), `NOT_RUNNING`, `NOT_AVAILABLE`, `TOO_MANY_SUBSCRIBERS`.

- Le service lit l'identité de l'appelant **dans son jeton** (impersonation du client après sa première lecture, exigée par Windows). « Administrateur » veut dire membre du groupe local Administrateurs, y compris avec un jeton filtré par l'UAC (le client de barre des tâches ne tourne jamais élevé), ou `SYSTEM`. Un appelant dont le jeton ne peut pas être lu est déconnecté sans réponse. Le PID du client n'est pas utilisé : il peut être réattribué entre la connexion et la lecture, seul le jeton fait foi.
- `RunJobNow` ne reçoit qu'un identifiant : la définition du job est celle que le serveur a synchronisée ; le client ne décrit jamais un job. Le run part avec le déclencheur `LOCAL_TRAY`, comme un run planifié, sans commande du serveur. Le serveur le crée à la réception de `STARTED` et écrit **une** entrée d'audit `LocalRunStarted` (job, run, déclencheur `local_tray`). Agent hors ligne : la sauvegarde part avec les secrets du cache local (05a-3) et l'audit suit à la reconnexion.
- `CancelRun` est journalisé par l'agent (compte local de l'appelant) ; l'événement `CANCELLED` remonte au serveur comme pour toute annulation. L'audit serveur d'une annulation locale n'est pas prévu en 09a.
- Le menu du client ne propose ni « Quitter » ni « Arrêter » qui touche au service : fermer l'icône ne change rien aux sauvegardes, et rien depuis le client ne peut désactiver l'agent.

## Installeur MSI

- Construit avec **WiX Toolset 5.0.2** (licence MS-RL, compatible avec la distribution). Version 5 retenue en 09c : à partir de la v6, les binaires de WiX relèvent en plus de l'*Open Source Maintenance Fee*, qu'un propriétaire de marque blanche ayant du revenu devrait accepter. Le MSI produit sort normalement du champ de la MS-RL ; l'hôte d'actions personnalisées embarqué (DTF) est sous MS-RL, distribuable.
- Projet hors de la solution (`installer/windows/`, construit sous Windows seulement) : `Package/` (WiX), `CustomActions/` (action personnalisée C#, .NET Framework 4.7.2), `build-msi.ps1` (construction et signature), `test-msi.ps1` (installation réelle en CI).
- Installe : agent, client tray (`<binaryName>-tray.exe`), `restic`, `rclone` (versions de `deploy/agent/tools.json`, SHA-256 vérifié à la construction) ; crée le service ; démarrage automatique du client pour tous les utilisateurs (clé `Run` machine, valeur `trayName`). Un MSI par langue d'interface (fr-FR, en-US), même produit.
- Propriétés pour installation silencieuse (détail : `DEPLOYMENT.md`, « MSI ») :

```bat
msiexec /i "<package>.msi" /qn SERVER_URL=https://<ip-ou-domaine>:9443 CA_FINGERPRINT=<empreinte-CA> ALLOWED_ROOTS="D:\Data|E:\Photos" ENROLL_TOKEN=<jeton> /l*v install.log
```

- `ENROLL_TOKEN` est déclaré **caché** (`Hidden`, et `HideTarget` sur les actions qui le portent) pour ne jamais apparaître dans les journaux MSI. L'action personnalisée différée (SYSTEM) le transmet à `agent enroll --token-stdin` sur l'entrée standard, jamais en argument, et masque toute ligne de sortie de l'agent qui le contiendrait. Il n'est jamais écrit dans `agent.json`. Écart assumé : il figure sur la ligne de commande de `msiexec` (lisible par les administrateurs seulement), voir `DEPLOYMENT.md`.
- Séquence de l'action `ConfigureAgent` (après l'installation des fichiers et du service) : démarrage différé et reprise du service (`sc.exe`, mêmes réglages que `install.ps1` : les tables `ServiceConfig` de Windows Installer sont documentées comme peu fiables) ; `agent init` écrit `agent.json` s'il n'existe pas ; `agent enroll` si l'agent n'a pas d'identité et qu'un jeton est donné ; démarrage du service si l'agent est enrôlé. Un échec annule toute l'installation et supprime le `agent.json` qu'elle venait d'écrire.
- Mise à niveau : `UpgradeCode` stable par marque (`msiUpgradeCode`, obligatoire pour construire le MSI), `MajorUpgrade` (même version acceptée, pour réparer avec un paquet reconstruit). La configuration et l'identité de l'agent (certificat) sont hors des composants du MSI : conservées, pas de ré-enrôlement.
- Désinstallation : arrêt et suppression du service, des programmes et de la clé `Run` ; conservation de `C:\ProgramData\<windowsCompany>` par défaut. `REMOVE_DATA=1` (silencieux) ou la case du dialogue de suppression (décochée par défaut) la supprime, jamais pendant une mise à niveau. L'action de suppression refuse tout dossier qui n'est pas directement sous `ProgramData`.
- Dossier de données : ACL posée par le MSI (`PermissionEx`, SDDL `D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)` : SYSTEM et Administrateurs, héritage coupé), comme `install.ps1`.
- `tray.logPath` n'est pas renseigné (décision 09c) : l'agent journalise dans le journal des événements Windows, pas dans un fichier ; « Ouvrir les journaux » reste donc masqué. Un fichier de journal de l'agent serait une fonctionnalité à part.
- **Signature Authenticode** dans le pipeline : agent, client, action personnalisée et MSI, avec le certificat de la marque (secrets `WINDOWS_SIGNING_PFX`, `WINDOWS_SIGNING_PASSWORD`, variable `WINDOWS_SIGNING_TIMESTAMP_URL`) ; sans lui, SmartScreen affichera un avertissement. La CI signe sinon avec un certificat autosigné éphémère pour vérifier l'étape.

## Critères de qualité

- Le client fonctionne avec un compte utilisateur standard, sans élévation.
- Tuer le client n'affecte pas les sauvegardes.
- Service arrêté : le client l'indique et retente la connexion au pipe toutes les 10 s.
- Test : un utilisateur standard ne peut pas appeler `RunJobNow` ni `CancelRun` quand `tray.allowRunNow = admins`.
