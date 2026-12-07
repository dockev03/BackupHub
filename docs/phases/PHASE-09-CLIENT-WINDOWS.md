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
- [ ] Utilisateur standard : `GetStatus` autorisé ; `RunJobNow` refusé si `allowRunNow = admins`.
- [ ] Mise à niveau du MSI : identité de l'agent conservée, pas de ré-enrôlement.
- [ ] Désinstallation : service supprimé, données conservées ou supprimées selon le choix.
- [ ] Un build avec une marque de test produit un MSI, un service et un tray à cette marque.
