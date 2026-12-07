# Client Windows

Sous Windows 11, BackupHub s'installe via un **MSI** qui contient deux éléments :

| Élément | Rôle | Contexte d'exécution |
|---|---|---|
| **Service agent** | Identique à l'agent Linux : connexion au serveur, sauvegardes, navigation | Service Windows, `LocalSystem` |
| **Client de barre des tâches** | Affiche l'état, notifie, raccourcis | Session de l'utilisateur connecté, droits standards |

Le client de barre des tâches est développé en **Avalonia** (MIT) et partagé avec le client de barre de menus macOS (voir `MACOS-CLIENT.md`, ADR-0010).

Le client de barre des tâches **ne parle jamais au serveur central**. Il dialogue uniquement avec le service agent local. Ainsi, aucun secret ni certificat n'est accessible depuis la session utilisateur.

## Fonctionnalités du client

- Icône dans la zone de notification, couleur selon l'état :
  - vert : connecté, dernières sauvegardes réussies ;
  - bleu animé : sauvegarde en cours ;
  - orange : avertissement (serveur injoignable, sauvegarde en retard) ;
  - rouge : dernière sauvegarde en échec ;
  - gris : service arrêté.
- Infobulle : état, dernière sauvegarde réussie, prochaine sauvegarde.
- Menu contextuel :
  - fenêtre d'état (jobs de cette machine, dernier résultat, progression en cours) ;
  - « Sauvegarder maintenant » (si autorisé, voir plus bas) ;
  - « Ouvrir la console » (URL de l'UI centrale dans le navigateur) ;
  - « Ouvrir les journaux » (administrateurs uniquement) ;
  - à propos (version, marque).
- Notifications Windows (toasts) en cas d'échec ou de reprise après échec.
- Thème clair/sombre suivant Windows, textes FR/EN, marque issue du fichier de marque de construction (W04).

## Communication locale (named pipe)

- Pipe nommé dont le nom dérive du `serviceName` de la marque.
- **ACL du pipe** : `SYSTEM` et `Administrateurs` en contrôle total ; `Utilisateurs authentifiés` en lecture/écriture limitée au protocole ci-dessous.
- Protocole JSON simple, versionné, défini dans `BackupHub.Agent.Ipc` :

| Requête | Qui peut l'appeler |
|---|---|
| `GetStatus` | Tout utilisateur local |
| `SubscribeEvents` | Tout utilisateur local |
| `RunJobNow(jobId)` | Selon `tray.allowRunNow` dans `agent.json` : `none`, `admins` (défaut), `everyone` |
| `GetLogPath` | Administrateurs |

- Le service vérifie l'identité de l'appelant (`GetNamedPipeClientProcessId` + jeton d'impersonation) pour les requêtes restreintes.
- Aucune requête ne permet de modifier la configuration, de lire des secrets ou de naviguer dans les fichiers.
- `RunJobNow` déclenché localement est remonté au serveur avec le déclencheur `LocalTray` et audité.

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
- Test : un utilisateur standard ne peut pas appeler `RunJobNow` quand `tray.allowRunNow = admins`.
