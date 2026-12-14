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
  - « Ouvrir les journaux » (administrateurs uniquement) ;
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
| `GetStatus` | État de la connexion au serveur, adresse de la console web (`serverUrl`, schéma + hôte + port), jobs de cette machine (dernier succès, dernier résultat, prochaine échéance), sauvegarde en cours et sa progression | Tout utilisateur local |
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

- Construit avec **WiX Toolset** (licence MS-RL compatible avec la distribution).
- Installe : binaires agent, `restic`, `rclone`, client tray ; crée le service ; démarrage automatique du client pour tous les utilisateurs (clé `Run` machine).
- Propriétés pour installation silencieuse :

```powershell
msiexec /i BackupHub-Agent-x64.msi /qn SERVER_URL="https://<ip-ou-domaine>:9443" ENROLL_TOKEN="<jeton>" CA_FINGERPRINT="<empreinte-CA>"
```

- `ENROLL_TOKEN` est déclaré **`Hidden="yes"`** pour ne jamais apparaître dans les journaux MSI. Il est passé une seule fois au service pour l'enrôlement, jamais écrit dans `agent.json`.
- Mise à niveau : `UpgradeCode` stable par marque, `MajorUpgrade` ; la configuration et l'identité de l'agent (certificat) sont conservées.
- Désinstallation : arrêt et suppression du service, conservation optionnelle de `C:\ProgramData\<marque>` (case à cocher, défaut : conserver).
- **Signature Authenticode** des exécutables et du MSI prévue dans le pipeline (certificat fourni par la marque ; sans lui, SmartScreen affichera un avertissement).

## Critères de qualité

- Le client fonctionne avec un compte utilisateur standard, sans élévation.
- Tuer le client n'affecte pas les sauvegardes.
- Service arrêté : le client l'indique et retente la connexion au pipe toutes les 10 s.
- Test : un utilisateur standard ne peut pas appeler `RunJobNow` ni `CancelRun` quand `tray.allowRunNow = admins`.
