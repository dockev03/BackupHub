# Phase 11 : Agent macOS et client de barre de menus

Référence détaillée : `docs/MACOS-CLIENT.md`.

## Objectif

Sauvegarder un Mac (Apple Silicon et Intel) comme les autres postes, avec une icône de barre de menus.

## Périmètre

- Publication de l'agent en `osx-arm64` et `osx-x64` ; binaires `restic` et `rclone` darwin épinglés.
- Intégration launchd : LaunchDaemon (agent, root), LaunchAgent (client de barre de menus).
- Transport IPC socket Unix derrière l'abstraction de `BackupHub.Agent.Ipc` ; vérification de l'appelant par `getpeereid`.
- `BackupHub.Tray` (Avalonia) compilé pour macOS : icône de barre de menus, fenêtre d'état, notifications macOS.
- Détection de l'« Accès complet au disque » : état remonté au serveur et affiché dans la barre de menus et l'UI centrale, ouverture directe du panneau de Réglages.
- Racines et exclusions par défaut adaptées à macOS.
- Paquet `.pkg` (pkgbuild/productbuild), commande d'enrôlement post-installation, script de désinstallation ; étapes de signature Developer ID et de notarisation activables dans le pipeline.
- Assistant « Ajouter un agent » : onglet macOS.

## Critères d'acceptation

- [ ] Agent enrôlé et en ligne sur Apple Silicon et sur Intel.
- [ ] Sans « Accès complet au disque » : avertissement clair, aucun échec silencieux.
- [ ] Avec autorisation : sauvegarde et restauration d'un dossier de `~/Documents` réussies.
- [ ] Le client de barre de menus reflète les mêmes états que le client Windows.
- [ ] Désinstallation propre (LaunchDaemon, LaunchAgent, binaires).
