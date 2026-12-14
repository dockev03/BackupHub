# Phase 09 : Client Windows de barre des tâches et MSI

Référence détaillée : `docs/WINDOWS-CLIENT.md`.

## Objectif

Offrir sous Windows 11 une installation en un MSI et une icône de barre des tâches qui donne l'état des sauvegardes de la machine.

## Périmètre

- Projet `BackupHub.Agent.Ipc` : contrat JSON versionné du named pipe.
- Serveur de pipe dans le service agent : ACL, identification de l'appelant, requêtes `GetStatus`, `SubscribeEvents`, `RunJobNow`, `GetLogPath`.
- Projet `BackupHub.Tray` en **Avalonia** (réutilisé tel quel pour macOS en phase 11, transport IPC abstrait) : icône d'état, infobulle, menu, fenêtre d'état, toasts, thème clair/sombre, FR/EN, marque de construction.
- Déclencheur `LocalTray` remonté au serveur et audité.
- Installeur WiX : service + tray + `restic` + `rclone`, propriétés `SERVER_URL` et `ENROLL_TOKEN` (caché), mises à niveau majeures, désinstallation propre.
- Étape de signature Authenticode dans le pipeline (activée si un certificat est fourni).
- Mise à jour de l'assistant « Ajouter un agent » : commande `msiexec` prête à copier.

## Critères d'acceptation

- [ ] Installation silencieuse : agent enrôlé et en ligne, icône visible à l'ouverture de session.
- [ ] `ENROLL_TOKEN` absent des journaux MSI (`/l*v`).
- [ ] États de l'icône corrects pour : succès, en cours, échec, serveur injoignable, service arrêté.
- [x] Utilisateur standard : `GetStatus` autorisé ; `RunJobNow` refusé si `allowRunNow = admins` (`LocalIpcServerTests`, 09a).
- [x] Aucune requête locale ne peut arrêter, mettre en pause ou quitter l'agent, ni désactiver un job (`IpcContractTests`, 09a).
- [ ] Mise à niveau du MSI : identité de l'agent conservée, pas de ré-enrôlement.
- [ ] Désinstallation : service supprimé, données conservées ou supprimées selon le choix.
- [ ] Un build avec une marque de test produit un MSI, un service et un tray à cette marque.

## Découpage

09a (contrat IPC, serveur de pipe, `LocalTray`), 09b-1 (client Avalonia : projet, transport abstrait, icône, menu), 09b-2 (fenêtre d'état, toasts, thème, FR/EN, marque), 09c (WiX, signature, assistant, `v0.9.0`). La sous-étape 09b d'origine (L) est redécoupée pour respecter les trois fonctionnalités au plus.

## Notes 09a

- **Jeu fermé de cinq requêtes** : `GetStatus`, `SubscribeEvents`, `RunJobNow`, `CancelRun`, `GetLogPath` (ajout de `CancelRun`, demandé : on peut arrêter une sauvegarde en cours depuis l'icône, jamais l'agent ni le client). La pause d'une sauvegarde n'existe pas : restic ne sait pas se suspendre, seule l'annulation est offerte.
- `CancelRun` ne touche que les sauvegardes (`RunCoordinator.TryCancelBackup`) : une restauration ou une opération de maintenance occupe le même créneau mais n'est pas annulable depuis le client. Même règle d'autorisation que `RunJobNow` (`tray.allowRunNow`).
- Déclencheur `LOCAL_TRAY` (proto 8) : l'agent démarre le run lui-même et le serveur le crée à `STARTED`, comme un run planifié. Audit serveur `LocalRunStarted`, écrit une seule fois (événement idempotent). L'annulation locale n'est pas auditée côté serveur (journal de l'agent seulement) : à décider si besoin (champ de `JobEvent`).
- Identité de l'appelant : jeton du client lu après sa première lecture (exigence de `ImpersonateNamedPipeClient`), « administrateur » = membre du groupe Administrateurs, jeton UAC filtré compris. Le PID du client n'est pas utilisé (écart assumé avec `GetNamedPipeClientProcessId` de la spécification : le jeton fait foi, un PID peut être réattribué).
- Écart : `tray.logPath` (optionnel) est ajouté à `agent.json` pour `GetLogPath` : l'agent n'écrit aucun fichier de journal lui-même (JSON sur la console, journal des événements Windows en service). À trancher en 09c avec l'installeur.
- Le dernier résultat d'un job (`lastOutcome`) vit en mémoire : après un redémarrage de l'agent il est inconnu jusqu'au prochain run (le dernier succès, lui, vient de `job-state.json`).
- Le pipe n'est ouvert que par le service Windows ; les tests exercent un vrai pipe (socket Unix sous Linux) avec une identité simulée. Les règles ACL et la lecture du jeton sont testées par le job Windows de la CI (`WindowsPipeTests`), non exécutables sur Linux.
- Piège : le pipe ne doit jamais rester sans instance en écoute (le nom disparaît avec la dernière instance) : l'instance suivante est créée avant de servir le client connecté.
