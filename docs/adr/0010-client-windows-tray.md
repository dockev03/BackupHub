# ADR-0010 : Client de bureau (Windows, macOS) relié à l'agent local par IPC

- **Statut** : Accepté
- **Date** : 2026-12-07

## Contexte

Sous Windows, l'utilisateur veut voir l'état des sauvegardes de sa machine depuis la barre des tâches. L'agent tourne en service `LocalSystem` et détient certificat et secrets.

## Décision

- Deux processus : le **service agent** (inchangé) et un **client tray** dans la session utilisateur.
- Le client ne contacte **jamais** le serveur central : il interroge le service via un **named pipe** à ACL restreinte et protocole fermé.
- Interface en **Avalonia** (MIT), une seule base de code pour la barre des tâches Windows et la barre de menus macOS (révision du 2026-12-07, ajout de macOS).
- Transport IPC abstrait : named pipe sous Windows, socket Unix sous macOS.
- Distribution par **MSI** WiX (Windows) et **`.pkg`** (macOS) contenant agent, client, restic et rclone. État à la v1.0 : seule la partie Windows est livrée, macOS est prévu en phase 11.

## Conséquences

- Aucun secret accessible depuis la session utilisateur.
- Le client fonctionne même si le serveur central est injoignable (état local).
- Un protocole IPC supplémentaire à versionner (`BackupHub.Agent.Ipc`).

## Alternatives écartées

- **WinForms/WPF** : Windows uniquement, obligerait à réécrire le client pour macOS.
- **.NET MAUI pour le bureau** : peu adapté aux applications de zone de notification.

- **Client parlant directement au serveur** : exigerait des identifiants utilisateur sur chaque poste et dupliquerait l'authentification.
- **Service avec interface intégrée** : impossible proprement (session 0 isolée).
