# Feuille de route

Chaque phase est livrable, testable et se termine par un build vert. Ne pas commencer une phase avant que la précédente ait tous ses critères cochés. Les identifiants de fonctionnalités renvoient à `FEATURES.md`.

| Phase | Objectif | Fonctionnalités | Spécification | Statut |
|---|---|---|---|---|
| 00 | Fondations : solution, CI, spike gRPC mTLS, socle marque et i18n | W01, W02, F46 | [PHASE-00](phases/PHASE-00-FONDATIONS.md) | Terminée (PR de test à ouvrir) |
| 01 | Authentification 2FA, accès direct IP:port, assistant de premier démarrage, squelette UI | W01, W06, NET1 | [PHASE-01](phases/PHASE-01-AUTH-UI.md) | En cours (sous-étape 1a) |
| 02 | Agents : enrôlement, mTLS, connexion, groupes, agent rebrandable multi-arch | W04, W05, F44 | [PHASE-02](phases/PHASE-02-AGENTS.md) | À faire |
| 03 | Navigateur de fichiers distant | | [PHASE-03](phases/PHASE-03-NAVIGATEUR.md) | À faire |
| 04 | Destination Google Drive, sauvegarde manuelle de fichiers, bande passante | F12 | [PHASE-04](phases/PHASE-04-SAUVEGARDE.md) | À faire |
| 05 | Planification, rétention, hooks, hors ligne, tableau de bord, quotas, alertes e-mail par tâche | F13, F36 | [PHASE-05](phases/PHASE-05-PLANIFICATION.md) | À faire |
| 06 | Bases de données et intégration Docker | F01, F02, F22, F03, F04, F05 | [PHASE-06](phases/PHASE-06-BASES-DE-DONNEES.md) | À faire |
| 07 | Restauration, snapshots, intégrité, protection | F20, F21, F24, F25, F26, F23 | [PHASE-07](phases/PHASE-07-RESTAURATION-INTEGRITE.md) | À faire |
| 08 | Notifications, rapports, anomalies | F30, F31, F33, F35, W03 | [PHASE-08](phases/PHASE-08-NOTIFICATIONS.md) | À faire |
| 09 | Client Windows de barre des tâches et MSI | WIN | [PHASE-09](phases/PHASE-09-CLIENT-WINDOWS.md) | À faire |
| 10 | Administration avancée, mises à jour signées, durcissement, release | F40, F41, F45 | [PHASE-10](phases/PHASE-10-ADMIN-RELEASE.md) | À faire |
| 11 | Agent macOS et client de barre de menus | MAC | [PHASE-11](phases/PHASE-11-MACOS.md) | À faire |
| 12 | Application Android | AND | [PHASE-12](phases/PHASE-12-ANDROID.md) | À faire |
| 13 | Application iOS | IOS | [PHASE-13](phases/PHASE-13-IOS.md) | À faire |

## Jalons

- **Utilisable pour soi** : fin de la phase 05 (fichiers sauvegardés automatiquement vers Google Drive, restaurables avec `restic`, alerte e-mail en cas d'échec).
- **Utilisable pour un homelab Docker complet** : fin de la phase 06.
- **Version 1.0 distribuable en marque blanche** (Linux, Windows) : fin de la phase 10.
- **Couverture tous postes** (macOS, Android, iOS) : phases 11 à 13. L'ordre reflète la difficulté croissante ; les phases 11 et 12 peuvent être menées en parallèle de la 10.

## Après la v1

Voir la section « Plus tard » de `FEATURES.md` : destinations supplémentaires (F10), seconde destination (F11), Home Assistant (F32), Prometheus (F34), API publique (F42), OIDC (F43), multi-tenant (F50 à F52).
